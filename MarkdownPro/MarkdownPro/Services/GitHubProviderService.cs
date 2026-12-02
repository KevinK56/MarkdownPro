using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MarkdownPro.Models;

namespace MarkdownPro.Services
{
    public sealed class GitHubProviderService : IGitProviderService
    {
        // GitHub CLI public OAuth Device Flow client ID (fallback if user does not supply a custom OAuth App Client ID)
        private const string DefaultGitHubClientId = "178c6fc778ccc68e1d6a";
        private readonly HttpClient _http;

        public GitProviderType ProviderType => GitProviderType.GitHub;

        public GitHubProviderService()
        {
            _http = new HttpClient();
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("MarkdownPro-Git/1.0");
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        }

        private HttpRequestMessage CreateRequest(HttpMethod method, string url, string token, object? jsonBody = null)
        {
            var req = new HttpRequestMessage(method, url);
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (jsonBody != null)
            {
                req.Content = new StringContent(JsonSerializer.Serialize(jsonBody), Encoding.UTF8, "application/json");
            }
            return req;
        }

        public async Task<(bool Success, string Username, string Error)> ValidateTokenAsync(string token, GitRemoteMetadata remote, CancellationToken ct = default)
        {
            try
            {
                using var req = CreateRequest(HttpMethod.Get, "https://api.github.com/user", token);
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, string.Empty, $"GitHub auth failed ({(int)resp.StatusCode}): {ExtractErrorMessage(body)}");

                using var doc = JsonDocument.Parse(body);
                var login = doc.RootElement.TryGetProperty("login", out var l) ? l.GetString() ?? string.Empty : string.Empty;
                return (true, login, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, ex.Message);
            }
        }

        public async Task<DeviceFlowStartResult> StartDeviceFlowAsync(string? customClientId = null, CancellationToken ct = default)
        {
            try
            {
                var clientId = string.IsNullOrWhiteSpace(customClientId) ? DefaultGitHubClientId : customClientId.Trim();
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/device/code");
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["scope"] = "repo read:user"
                });

                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return new DeviceFlowStartResult { Success = false, ErrorMessage = $"GitHub device flow start failed: {body}" };

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                return new DeviceFlowStartResult
                {
                    Success = true,
                    DeviceCode = root.GetProperty("device_code").GetString() ?? string.Empty,
                    UserCode = root.GetProperty("user_code").GetString() ?? string.Empty,
                    VerificationUri = root.GetProperty("verification_uri").GetString() ?? "https://github.com/login/device",
                    IntervalSeconds = root.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5,
                    ExpiresInSeconds = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 900
                };
            }
            catch (Exception ex)
            {
                return new DeviceFlowStartResult { Success = false, ErrorMessage = ex.Message };
            }
        }

        public async Task<(bool Success, string Token, string Error)> PollDeviceFlowAsync(DeviceFlowStartResult start, string? customClientId = null, CancellationToken ct = default)
        {
            var clientId = string.IsNullOrWhiteSpace(customClientId) ? DefaultGitHubClientId : customClientId.Trim();
            var interval = Math.Max(5, start.IntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Min(start.ExpiresInSeconds, 600));

            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);

                using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token");
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["device_code"] = start.DeviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
                });

                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                if (root.TryGetProperty("access_token", out var tok) && !string.IsNullOrWhiteSpace(tok.GetString()))
                {
                    return (true, tok.GetString()!, string.Empty);
                }

                if (root.TryGetProperty("error", out var err))
                {
                    var code = err.GetString();
                    if (code == "authorization_pending") continue;
                    if (code == "slow_down") { interval += 5; continue; }
                    return (false, string.Empty, $"GitHub sign-in error: {code}");
                }
            }

            return (false, string.Empty, "GitHub device sign-in timed out or was cancelled.");
        }

        public async Task<List<PullRequestInfo>> ListPullRequestsAsync(GitRemoteMetadata remote, string token, string stateFilter = "open", CancellationToken ct = default)
        {
            var result = new List<PullRequestInfo>();
            var ghState = stateFilter switch
            {
                "closed" => "closed",
                "all" => "all",
                _ => "open"
            };

            var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls?state={ghState}&per_page=50&sort=updated&direction=desc";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return result;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                result.Add(ParsePullRequest(item));
            }
            return result;
        }

        public async Task<PullRequestInfo?> GetPullRequestAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default)
        {
            var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{prNumber}";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return ParsePullRequest(doc.RootElement);
        }

        public async Task<(bool Success, PullRequestInfo? PullRequest, string Error)> CreatePullRequestAsync(
            GitRemoteMetadata remote, string token, CreatePullRequestRequest request, CancellationToken ct = default)
        {
            try
            {
                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls";
                var payload = new Dictionary<string, object>
                {
                    ["title"] = request.Title,
                    ["body"] = request.Description,
                    ["head"] = StripOriginPrefix(request.SourceBranch),
                    ["base"] = StripOriginPrefix(request.TargetBranch),
                    ["draft"] = request.IsDraft
                };

                using var req = CreateRequest(HttpMethod.Post, url, token, payload);
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, $"Failed to create PR ({(int)resp.StatusCode}): {ExtractErrorMessage(body)}");

                using var doc = JsonDocument.Parse(body);
                var pr = ParsePullRequest(doc.RootElement);

                if (request.ReviewerLogins.Count > 0)
                {
                    var revUrl = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{pr.Number}/requested_reviewers";
                    using var revReq = CreateRequest(HttpMethod.Post, revUrl, token, new { reviewers = request.ReviewerLogins });
                    await _http.SendAsync(revReq, ct);
                }

                return (true, pr, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        public async Task<List<PullRequestFileChange>> GetPullRequestFilesAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default)
        {
            var files = new List<PullRequestFileChange>();
            var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{prNumber}/files?per_page=100";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return files;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            foreach (var f in doc.RootElement.EnumerateArray())
            {
                var statusStr = f.TryGetProperty("status", out var s) ? s.GetString() ?? "modified" : "modified";
                var code = statusStr switch
                {
                    "added" => "A",
                    "removed" => "D",
                    "renamed" => "R",
                    _ => "M"
                };

                files.Add(new PullRequestFileChange
                {
                    Path = f.GetProperty("filename").GetString() ?? string.Empty,
                    OldPath = f.TryGetProperty("previous_filename", out var prev) ? prev.GetString() : null,
                    Status = code,
                    Additions = f.TryGetProperty("additions", out var a) ? a.GetInt32() : 0,
                    Deletions = f.TryGetProperty("deletions", out var d) ? d.GetInt32() : 0,
                    Patch = f.TryGetProperty("patch", out var p) ? p.GetString() ?? string.Empty : string.Empty
                });
            }
            return files;
        }

        public async Task<List<GitCommitInfo>> GetPullRequestCommitsAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default)
        {
            var commits = new List<GitCommitInfo>();
            var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{prNumber}/commits?per_page=100";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return commits;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                var sha = c.GetProperty("sha").GetString() ?? string.Empty;
                var commitObj = c.GetProperty("commit");
                var msg = commitObj.GetProperty("message").GetString() ?? string.Empty;
                var subject = msg.Split('\n')[0];
                var authorObj = commitObj.GetProperty("author");
                commits.Add(new GitCommitInfo
                {
                    Hash = sha,
                    ShortHash = sha.Length > 7 ? sha[..7] : sha,
                    Subject = subject,
                    Author = authorObj.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    DateIso = authorObj.TryGetProperty("date", out var dt) ? dt.GetString() ?? string.Empty : string.Empty
                });
            }
            return commits;
        }

        public async Task<List<PullRequestCheck>> GetPullRequestChecksAsync(GitRemoteMetadata remote, string token, PullRequestInfo pr, CancellationToken ct = default)
        {
            var checks = new List<PullRequestCheck>();
            if (string.IsNullOrWhiteSpace(pr.SourceCommit)) return checks;

            var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/commits/{pr.SourceCommit}/check-runs";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return checks;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("check_runs", out var runs))
            {
                foreach (var r in runs.EnumerateArray())
                {
                    var status = r.TryGetProperty("status", out var st) ? st.GetString() : "queued";
                    var conclusion = r.TryGetProperty("conclusion", out var conc) ? conc.GetString() : null;
                    var normalized = status != "completed"
                        ? "pending"
                        : (conclusion is "success" or "neutral" or "skipped" ? "success" : "failure");

                    checks.Add(new PullRequestCheck
                    {
                        Name = r.TryGetProperty("name", out var n) ? n.GetString() ?? "Check" : "Check",
                        State = normalized,
                        Description = conclusion ?? status ?? string.Empty,
                        TargetUrl = r.TryGetProperty("html_url", out var u) ? u.GetString() ?? string.Empty : string.Empty
                    });
                }
            }
            return checks;
        }

        public async Task<List<PullRequestCommentThread>> GetPullRequestThreadsAsync(
            GitRemoteMetadata remote, string token, int prNumber, string currentUser, CancellationToken ct = default)
        {
            // Use GraphQL to get full thread resolution status + line numbers + node IDs
            var query = @"
query($owner: String!, $name: String!, $number: Int!) {
  repository(owner: $owner, name: $name) {
    pullRequest(number: $number) {
      reviewThreads(first: 100) {
        nodes {
          id
          isResolved
          path
          line
          originalLine
          diffSide
          comments(first: 50) {
            nodes {
              id
              databaseId
              body
              createdAt
              author { login avatarUrl }
            }
          }
        }
      }
    }
  }
}";
            var threads = new List<PullRequestCommentThread>();
            try
            {
                using var req = CreateRequest(HttpMethod.Post, "https://api.github.com/graphql", token, new
                {
                    query,
                    variables = new { owner = remote.OwnerOrOrg, name = remote.RepoName, number = prNumber }
                });
                using var resp = await _http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("data", out var data) &&
                        data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object &&
                        repo.TryGetProperty("pullRequest", out var prEl) && prEl.ValueKind == JsonValueKind.Object &&
                        prEl.TryGetProperty("reviewThreads", out var rt) &&
                        rt.TryGetProperty("nodes", out var nodes))
                    {
                        foreach (var node in nodes.EnumerateArray())
                        {
                            var lineVal = node.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number
                                ? l.GetInt32()
                                : (node.TryGetProperty("originalLine", out var ol) && ol.ValueKind == JsonValueKind.Number ? ol.GetInt32() : 1);
                            var diffSide = node.TryGetProperty("diffSide", out var ds) ? ds.GetString() : "RIGHT";
                            var thread = new PullRequestCommentThread
                            {
                                ThreadId = node.GetProperty("id").GetString() ?? string.Empty,
                                FilePath = node.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty,
                                Line = lineVal,
                                Side = string.Equals(diffSide, "LEFT", StringComparison.OrdinalIgnoreCase) ? "left" : "right",
                                IsResolved = node.TryGetProperty("isResolved", out var ir) && ir.GetBoolean()
                            };

                            if (node.TryGetProperty("comments", out var cmts) && cmts.TryGetProperty("nodes", out var cNodes))
                            {
                                foreach (var c in cNodes.EnumerateArray())
                                {
                                    var author = c.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var lg)
                                        ? lg.GetString() ?? "unknown"
                                        : "ghost";
                                    var avatar = c.TryGetProperty("author", out var a2) && a2.ValueKind == JsonValueKind.Object && a2.TryGetProperty("avatarUrl", out var av)
                                        ? av.GetString() ?? string.Empty
                                        : string.Empty;
                                    var dbId = c.TryGetProperty("databaseId", out var did) && did.ValueKind == JsonValueKind.Number
                                        ? did.GetInt64().ToString()
                                        : (c.GetProperty("id").GetString() ?? string.Empty);

                                    thread.Comments.Add(new PullRequestComment
                                    {
                                        Id = dbId,
                                        Author = author,
                                        AuthorAvatar = avatar,
                                        Body = c.TryGetProperty("body", out var b) ? b.GetString() ?? string.Empty : string.Empty,
                                        CreatedAt = c.TryGetProperty("createdAt", out var ca) ? ca.GetString() ?? string.Empty : string.Empty,
                                        IsOwn = !string.IsNullOrEmpty(currentUser) && string.Equals(author, currentUser, StringComparison.OrdinalIgnoreCase)
                                    });
                                }
                            }
                            threads.Add(thread);
                        }
                        return threads;
                    }
                }
            }
            catch { }

            return threads;
        }

        public async Task<(bool Success, PullRequestCommentThread? Thread, string Error)> AddLineCommentAsync(
            GitRemoteMetadata remote, string token, PullRequestInfo pr, string filePath, int line, string side, string body, CancellationToken ct = default)
        {
            try
            {
                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{pr.Number}/comments";
                var payload = new Dictionary<string, object>
                {
                    ["body"] = body,
                    ["commit_id"] = pr.SourceCommit,
                    ["path"] = filePath.TrimStart('/'),
                    ["line"] = Math.Max(1, line),
                    ["side"] = string.Equals(side, "left", StringComparison.OrdinalIgnoreCase) ? "LEFT" : "RIGHT"
                };

                using var req = CreateRequest(HttpMethod.Post, url, token, payload);
                using var resp = await _http.SendAsync(req, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, $"Failed to post comment ({(int)resp.StatusCode}): {ExtractErrorMessage(respBody)}");

                using var doc = JsonDocument.Parse(respBody);
                var id = doc.RootElement.GetProperty("id").GetInt64().ToString();
                var author = doc.RootElement.TryGetProperty("user", out var u) && u.TryGetProperty("login", out var lg) ? lg.GetString() ?? "you" : "you";

                return (true, new PullRequestCommentThread
                {
                    ThreadId = id,
                    FilePath = filePath,
                    Line = line,
                    Side = side,
                    IsResolved = false,
                    Comments = new List<PullRequestComment>
                    {
                        new PullRequestComment
                        {
                            Id = id,
                            Author = author,
                            Body = body,
                            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                            IsOwn = true
                        }
                    }
                }, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        public async Task<(bool Success, string Error)> AddGeneralCommentAsync(
            GitRemoteMetadata remote, string token, int prNumber, string body, CancellationToken ct = default)
        {
            try
            {
                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/issues/{prNumber}/comments";
                using var req = CreateRequest(HttpMethod.Post, url, token, new { body });
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await resp.Content.ReadAsStringAsync(ct)));
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, PullRequestComment? Comment, string Error)> ReplyToThreadAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, string body, CancellationToken ct = default)
        {
            try
            {
                // GraphQL addPullRequestReviewThreadReply works cleanly with GraphQL thread node IDs
                if (!long.TryParse(threadId, out _))
                {
                    var mutation = @"
mutation($threadId: ID!, $body: String!) {
  addPullRequestReviewThreadReply(input: { pullRequestReviewThreadId: $threadId, body: $body }) {
    comment { databaseId body createdAt author { login } }
  }
}";
                    using var gqlReq = CreateRequest(HttpMethod.Post, "https://api.github.com/graphql", token, new
                    {
                        query = mutation,
                        variables = new { threadId, body }
                    });
                    using var gqlResp = await _http.SendAsync(gqlReq, ct);
                    var gqlBody = await gqlResp.Content.ReadAsStringAsync(ct);
                    if (!gqlResp.IsSuccessStatusCode)
                        return (false, null, ExtractErrorMessage(gqlBody));

                    return (true, new PullRequestComment
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Author = "you",
                        Body = body,
                        CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                        IsOwn = true
                    }, string.Empty);
                }

                // Fallback REST reply using numeric comment ID
                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{prNumber}/comments/{threadId}/replies";
                using var req = CreateRequest(HttpMethod.Post, url, token, new { body });
                using var resp = await _http.SendAsync(req, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, ExtractErrorMessage(respBody));

                return (true, new PullRequestComment
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Author = "you",
                    Body = body,
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                    IsOwn = true
                }, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        public async Task<(bool Success, string Error)> SetThreadResolvedAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, bool resolved, CancellationToken ct = default)
        {
            try
            {
                var mutation = resolved
                    ? "mutation($threadId: ID!) { resolveReviewThread(input: { threadId: $threadId }) { thread { isResolved } } }"
                    : "mutation($threadId: ID!) { unresolveReviewThread(input: { threadId: $threadId }) { thread { isResolved } } }";

                using var req = CreateRequest(HttpMethod.Post, "https://api.github.com/graphql", token, new
                {
                    query = mutation,
                    variables = new { threadId }
                });
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await resp.Content.ReadAsStringAsync(ct)));
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string Error)> EditCommentAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, string commentId, string newBody, CancellationToken ct = default)
        {
            try
            {
                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/comments/{commentId}";
                using var req = CreateRequest(HttpMethod.Patch, url, token, new { body = newBody });
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await resp.Content.ReadAsStringAsync(ct)));
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string Error)> DeleteCommentAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, string commentId, CancellationToken ct = default)
        {
            try
            {
                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/comments/{commentId}";
                using var req = CreateRequest(HttpMethod.Delete, url, token);
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await resp.Content.ReadAsStringAsync(ct)));
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string Error)> SubmitReviewAsync(
            GitRemoteMetadata remote, string token, int prNumber, string action, string body, CancellationToken ct = default)
        {
            try
            {
                var ghEvent = action.ToLowerInvariant() switch
                {
                    "approve" => "APPROVE",
                    "request_changes" or "reject" => "REQUEST_CHANGES",
                    _ => "COMMENT"
                };

                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{prNumber}/reviews";
                using var req = CreateRequest(HttpMethod.Post, url, token, new { @event = ghEvent, body = body ?? string.Empty });
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await resp.Content.ReadAsStringAsync(ct)));
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string Error)> MergePullRequestAsync(
            GitRemoteMetadata remote, string token, PullRequestInfo pr, string strategy, bool deleteSourceBranch, string commitMessage, CancellationToken ct = default)
        {
            try
            {
                var method = strategy.ToLowerInvariant() switch
                {
                    "squash" => "squash",
                    "rebase" => "rebase",
                    _ => "merge"
                };

                var url = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/pulls/{pr.Number}/merge";
                var payload = new Dictionary<string, object> { ["merge_method"] = method };
                if (!string.IsNullOrWhiteSpace(commitMessage))
                    payload["commit_title"] = commitMessage;

                using var req = CreateRequest(HttpMethod.Put, url, token, payload);
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await resp.Content.ReadAsStringAsync(ct)));

                if (deleteSourceBranch && !string.IsNullOrWhiteSpace(pr.SourceBranch))
                {
                    var refUrl = $"https://api.github.com/repos/{remote.OwnerOrOrg}/{remote.RepoName}/git/refs/heads/{Uri.EscapeDataString(pr.SourceBranch)}";
                    using var delReq = CreateRequest(HttpMethod.Delete, refUrl, token);
                    await _http.SendAsync(delReq, ct);
                }

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private static PullRequestInfo ParsePullRequest(JsonElement item)
        {
            var pr = new PullRequestInfo
            {
                Provider = GitProviderType.GitHub,
                Number = item.GetProperty("number").GetInt32(),
                Title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                Description = item.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? string.Empty : string.Empty,
                State = item.TryGetProperty("state", out var st) ? st.GetString() ?? "open" : "open",
                IsDraft = item.TryGetProperty("draft", out var dr) && dr.GetBoolean(),
                WebUrl = item.TryGetProperty("html_url", out var u) ? u.GetString() ?? string.Empty : string.Empty,
                MergeStatus = item.TryGetProperty("mergeable_state", out var ms) ? ms.GetString() ?? string.Empty : string.Empty
            };

            if (item.TryGetProperty("merged_at", out var ma) && ma.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(ma.GetString()))
                pr.State = "merged";

            if (item.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            {
                pr.Author = user.TryGetProperty("login", out var lg) ? lg.GetString() ?? string.Empty : string.Empty;
                pr.AuthorAvatarUrl = user.TryGetProperty("avatar_url", out var av) ? av.GetString() ?? string.Empty : string.Empty;
            }

            if (item.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object)
            {
                pr.SourceBranch = head.TryGetProperty("ref", out var r) ? r.GetString() ?? string.Empty : string.Empty;
                pr.SourceCommit = head.TryGetProperty("sha", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            }

            if (item.TryGetProperty("base", out var bObj) && bObj.ValueKind == JsonValueKind.Object)
            {
                pr.TargetBranch = bObj.TryGetProperty("ref", out var r) ? r.GetString() ?? string.Empty : string.Empty;
                pr.TargetCommit = bObj.TryGetProperty("sha", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            }

            if (item.TryGetProperty("created_at", out var ca) && DateTimeOffset.TryParse(ca.GetString(), out var created))
                pr.CreatedAt = created;
            if (item.TryGetProperty("updated_at", out var ua) && DateTimeOffset.TryParse(ua.GetString(), out var updated))
                pr.UpdatedAt = updated;

            return pr;
        }

        private static string StripOriginPrefix(string branch)
        {
            if (branch.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
                return branch.Substring("origin/".Length);
            return branch;
        }

        private static string ExtractErrorMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("message", out var m))
                    return m.GetString() ?? json;
            }
            catch { }
            return json.Length > 300 ? json[..300] : json;
        }
    }
}
