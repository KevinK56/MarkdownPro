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
    public sealed class AzureDevOpsProviderService : IGitProviderService
    {
        // Microsoft Azure DevOps public client ID for Entra ID Device Code Flow (Azure DevOps resource 499b84ac-1321-427f-aa17-267ca6975798)
        private const string DefaultAdoClientId = "872cd9fa-d31f-45e0-9eab-6e460a02d1f1";
        private const string AdoScope = "499b84ac-1321-427f-aa17-267ca6975798/.default offline_access";
        private readonly HttpClient _http;

        public GitProviderType ProviderType => GitProviderType.AzureDevOps;

        public AzureDevOpsProviderService()
        {
            _http = new HttpClient();
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("MarkdownPro-Git/1.0");
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        private static string RepoApiBase(GitRemoteMetadata remote) =>
            $"https://dev.azure.com/{Uri.EscapeDataString(remote.OwnerOrOrg)}/{Uri.EscapeDataString(remote.Project)}/_apis/git/repositories/{Uri.EscapeDataString(remote.RepoName)}";

        private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string token, object? jsonBody = null)
        {
            var req = new HttpRequestMessage(method, url);
            if (!string.IsNullOrWhiteSpace(token))
            {
                // JWT Bearer token (from OAuth Device Flow) vs Personal Access Token (Basic :PAT)
                if (token.Count(c => c == '.') == 2 && token.StartsWith("eyJ", StringComparison.Ordinal))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
                else
                {
                    var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($":{token}"));
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                }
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
                var url = $"https://dev.azure.com/{Uri.EscapeDataString(remote.OwnerOrOrg)}/_apis/connectionData?api-version=7.1-preview";
                using var req = CreateRequest(HttpMethod.Get, url, token);
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, string.Empty, $"Azure DevOps auth failed ({(int)resp.StatusCode}). Check PAT/OAuth token and organization '{remote.OwnerOrOrg}'.");

                using var doc = JsonDocument.Parse(body);
                var name = "Azure DevOps User";
                if (doc.RootElement.TryGetProperty("authenticatedUser", out var u) && u.TryGetProperty("providerDisplayName", out var dn))
                    name = dn.GetString() ?? name;
                return (true, name, string.Empty);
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
                var clientId = string.IsNullOrWhiteSpace(customClientId) ? DefaultAdoClientId : customClientId.Trim();
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://login.microsoftonline.com/organizations/oauth2/v2.0/devicecode");
                req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["scope"] = AdoScope
                });

                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return new DeviceFlowStartResult { Success = false, ErrorMessage = $"Microsoft device sign-in failed: {body}" };

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                return new DeviceFlowStartResult
                {
                    Success = true,
                    DeviceCode = root.GetProperty("device_code").GetString() ?? string.Empty,
                    UserCode = root.GetProperty("user_code").GetString() ?? string.Empty,
                    VerificationUri = root.GetProperty("verification_uri").GetString() ?? "https://microsoft.com/devicelogin",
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
            var clientId = string.IsNullOrWhiteSpace(customClientId) ? DefaultAdoClientId : customClientId.Trim();
            var interval = Math.Max(5, start.IntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Min(start.ExpiresInSeconds, 600));

            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);

                using var req = new HttpRequestMessage(HttpMethod.Post, "https://login.microsoftonline.com/organizations/oauth2/v2.0/token");
                req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = clientId,
                    ["device_code"] = start.DeviceCode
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
                    return (false, string.Empty, $"Microsoft sign-in error: {code}");
                }
            }

            return (false, string.Empty, "Azure DevOps device sign-in timed out or was cancelled.");
        }

        public async Task<List<PullRequestInfo>> ListPullRequestsAsync(GitRemoteMetadata remote, string token, string stateFilter = "open", CancellationToken ct = default)
        {
            var result = new List<PullRequestInfo>();
            var adoStatus = stateFilter switch
            {
                "closed" => "completed",
                "all" => "all",
                _ => "active"
            };

            var url = $"{RepoApiBase(remote)}/pullrequests?searchCriteria.status={adoStatus}&$top=50&api-version=7.1";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return result;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    result.Add(ParsePullRequest(item, remote));
                }
            }
            return result;
        }

        public async Task<PullRequestInfo?> GetPullRequestAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default)
        {
            var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}?api-version=7.1";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return ParsePullRequest(doc.RootElement, remote);
        }

        public async Task<(bool Success, PullRequestInfo? PullRequest, string Error)> CreatePullRequestAsync(
            GitRemoteMetadata remote, string token, CreatePullRequestRequest request, CancellationToken ct = default)
        {
            try
            {
                var url = $"{RepoApiBase(remote)}/pullrequests?api-version=7.1";
                var payload = new Dictionary<string, object>
                {
                    ["sourceRefName"] = EnsureRefsHeads(request.SourceBranch),
                    ["targetRefName"] = EnsureRefsHeads(request.TargetBranch),
                    ["title"] = request.Title,
                    ["description"] = request.Description,
                    ["isDraft"] = request.IsDraft
                };

                using var req = CreateRequest(HttpMethod.Post, url, token, payload);
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, $"Failed to create Azure DevOps PR ({(int)resp.StatusCode}): {ExtractErrorMessage(body)}");

                using var doc = JsonDocument.Parse(body);
                return (true, ParsePullRequest(doc.RootElement, remote), string.Empty);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        public async Task<List<PullRequestFileChange>> GetPullRequestFilesAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default)
        {
            var files = new List<PullRequestFileChange>();
            var iterUrl = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/iterations?api-version=7.1";
            using var iterReq = CreateRequest(HttpMethod.Get, iterUrl, token);
            using var iterResp = await _http.SendAsync(iterReq, ct);
            if (!iterResp.IsSuccessStatusCode) return files;

            var iterBody = await iterResp.Content.ReadAsStringAsync(ct);
            using var iterDoc = JsonDocument.Parse(iterBody);
            int latestIterId = 1;
            if (iterDoc.RootElement.TryGetProperty("value", out var iters))
            {
                foreach (var it in iters.EnumerateArray())
                {
                    if (it.TryGetProperty("id", out var idEl))
                        latestIterId = Math.Max(latestIterId, idEl.GetInt32());
                }
            }

            var changesUrl = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/iterations/{latestIterId}/changes?$compareTo=0&$top=500&api-version=7.1";
            using var chReq = CreateRequest(HttpMethod.Get, changesUrl, token);
            using var chResp = await _http.SendAsync(chReq, ct);
            if (!chResp.IsSuccessStatusCode) return files;

            var chBody = await chResp.Content.ReadAsStringAsync(ct);
            using var chDoc = JsonDocument.Parse(chBody);
            if (chDoc.RootElement.TryGetProperty("changeEntries", out var entries))
            {
                foreach (var e in entries.EnumerateArray())
                {
                    if (!e.TryGetProperty("item", out var itemEl) || itemEl.ValueKind != JsonValueKind.Object) continue;
                    if (itemEl.TryGetProperty("isFolder", out var isFolder) && isFolder.ValueKind == JsonValueKind.True) continue;
                    if (itemEl.TryGetProperty("gitObjectType", out var got) && string.Equals(got.GetString(), "tree", StringComparison.OrdinalIgnoreCase)) continue;

                    var path = itemEl.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                        ? (p.GetString() ?? string.Empty).TrimStart('/')
                        : string.Empty;
                    if (string.IsNullOrEmpty(path) && e.TryGetProperty("originalPath", out var op) && op.ValueKind == JsonValueKind.String)
                    {
                        path = (op.GetString() ?? string.Empty).TrimStart('/');
                    }
                    if (string.IsNullOrEmpty(path)) continue;

                    var changeType = e.TryGetProperty("changeType", out var ctEl) ? (ctEl.GetString() ?? "edit").ToLowerInvariant() : "edit";
                    var statusCode = changeType.Contains("add") ? "A"
                        : changeType.Contains("delete") ? "D"
                        : changeType.Contains("rename") ? "R"
                        : "M";

                    files.Add(new PullRequestFileChange
                    {
                        Path = path,
                        Status = statusCode
                    });
                }
            }

            return files;
        }

        public async Task<List<GitCommitInfo>> GetPullRequestCommitsAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default)
        {
            var commits = new List<GitCommitInfo>();
            var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/commits?api-version=7.1";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return commits;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr))
            {
                foreach (var c in arr.EnumerateArray())
                {
                    var sha = c.TryGetProperty("commitId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    var msg = c.TryGetProperty("comment", out var mEl) ? mEl.GetString() ?? string.Empty : string.Empty;
                    var authorName = c.TryGetProperty("author", out var aEl) && aEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var dateIso = c.TryGetProperty("author", out var aEl2) && aEl2.TryGetProperty("date", out var dEl) ? dEl.GetString() ?? string.Empty : string.Empty;

                    commits.Add(new GitCommitInfo
                    {
                        Hash = sha,
                        ShortHash = sha.Length > 7 ? sha[..7] : sha,
                        Subject = msg.Split('\n')[0],
                        Author = authorName,
                        DateIso = dateIso
                    });
                }
            }
            return commits;
        }

        public async Task<List<PullRequestCheck>> GetPullRequestChecksAsync(GitRemoteMetadata remote, string token, PullRequestInfo pr, CancellationToken ct = default)
        {
            var checks = new List<PullRequestCheck>();
            var url = $"{RepoApiBase(remote)}/pullrequests/{pr.Number}/statuses?api-version=7.1";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return checks;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr))
            {
                foreach (var st in arr.EnumerateArray())
                {
                    var state = st.TryGetProperty("state", out var s) ? s.GetString() ?? "pending" : "pending";
                    var normalized = state.ToLowerInvariant() switch
                    {
                        "succeeded" => "success",
                        "failed" or "error" => "failure",
                        _ => "pending"
                    };
                    var ctxName = st.TryGetProperty("context", out var ctx) && ctx.TryGetProperty("name", out var n) ? n.GetString() ?? "Status" : "Status";
                    checks.Add(new PullRequestCheck
                    {
                        Name = ctxName,
                        State = normalized,
                        Description = st.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty,
                        TargetUrl = st.TryGetProperty("targetUrl", out var u) ? u.GetString() ?? string.Empty : string.Empty
                    });
                }
            }
            return checks;
        }

        public async Task<List<PullRequestCommentThread>> GetPullRequestThreadsAsync(
            GitRemoteMetadata remote, string token, int prNumber, string currentUser, CancellationToken ct = default)
        {
            var threads = new List<PullRequestCommentThread>();
            var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/threads?api-version=7.1";
            using var req = CreateRequest(HttpMethod.Get, url, token);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return threads;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("value", out var arr)) return threads;

            foreach (var t in arr.EnumerateArray())
            {
                if (t.TryGetProperty("isDeleted", out var del) && del.GetBoolean()) continue;

                string filePath = string.Empty;
                int line = 0;
                string side = "right";

                if (t.TryGetProperty("threadContext", out var ctx) && ctx.ValueKind == JsonValueKind.Object)
                {
                    if (ctx.TryGetProperty("filePath", out var fp) && fp.ValueKind == JsonValueKind.String)
                        filePath = (fp.GetString() ?? string.Empty).TrimStart('/');

                    if (ctx.TryGetProperty("rightFileStart", out var rfs) && rfs.ValueKind == JsonValueKind.Object && rfs.TryGetProperty("line", out var rl))
                    {
                        line = rl.GetInt32();
                        side = "right";
                    }
                    else if (ctx.TryGetProperty("leftFileStart", out var lfs) && lfs.ValueKind == JsonValueKind.Object && lfs.TryGetProperty("line", out var ll))
                    {
                        line = ll.GetInt32();
                        side = "left";
                    }
                }

                // Skip system-only threads with no user comments
                var comments = new List<PullRequestComment>();
                if (t.TryGetProperty("comments", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in cArr.EnumerateArray())
                    {
                        if (c.TryGetProperty("isDeleted", out var cd) && cd.GetBoolean()) continue;
                        var cType = c.TryGetProperty("commentType", out var ctProp) ? ctProp.GetString() : "text";
                        if (string.Equals(cType, "system", StringComparison.OrdinalIgnoreCase)) continue;

                        var author = c.TryGetProperty("author", out var a) && a.TryGetProperty("displayName", out var dn)
                            ? dn.GetString() ?? "User"
                            : "User";
                        comments.Add(new PullRequestComment
                        {
                            Id = c.GetProperty("id").GetInt32().ToString(),
                            Author = author,
                            Body = c.TryGetProperty("content", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty,
                            CreatedAt = c.TryGetProperty("publishedDate", out var pd) ? pd.GetString() ?? string.Empty : string.Empty,
                            IsOwn = !string.IsNullOrEmpty(currentUser) && string.Equals(author, currentUser, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                }

                if (comments.Count == 0) continue;

                var status = t.TryGetProperty("status", out var st) ? st.GetString() ?? "active" : "active";
                var isResolved = status.Equals("fixed", StringComparison.OrdinalIgnoreCase) ||
                                 status.Equals("closed", StringComparison.OrdinalIgnoreCase) ||
                                 status.Equals("wontFix", StringComparison.OrdinalIgnoreCase) ||
                                 status.Equals("byDesign", StringComparison.OrdinalIgnoreCase);

                threads.Add(new PullRequestCommentThread
                {
                    ThreadId = t.GetProperty("id").GetInt32().ToString(),
                    FilePath = filePath,
                    Line = line,
                    Side = side,
                    IsResolved = isResolved,
                    Comments = comments
                });
            }

            return threads;
        }

        public async Task<(bool Success, PullRequestCommentThread? Thread, string Error)> AddLineCommentAsync(
            GitRemoteMetadata remote, string token, PullRequestInfo pr, string filePath, int line, string side, string body, CancellationToken ct = default)
        {
            try
            {
                var url = $"{RepoApiBase(remote)}/pullrequests/{pr.Number}/threads?api-version=7.1";
                var normalizedPath = "/" + filePath.TrimStart('/');
                var posKeyStart = string.Equals(side, "left", StringComparison.OrdinalIgnoreCase) ? "leftFileStart" : "rightFileStart";
                var posKeyEnd = string.Equals(side, "left", StringComparison.OrdinalIgnoreCase) ? "leftFileEnd" : "rightFileEnd";
                int safeLine = Math.Max(1, line);

                var threadContext = new Dictionary<string, object>
                {
                    ["filePath"] = normalizedPath,
                    [posKeyStart] = new { line = safeLine, offset = 1 },
                    [posKeyEnd] = new { line = safeLine, offset = 1 }
                };

                var payload = new
                {
                    comments = new[] { new { parentCommentId = 0, content = body, commentType = 1 } },
                    status = 1, // active
                    threadContext
                };

                using var req = CreateRequest(HttpMethod.Post, url, token, payload);
                using var resp = await _http.SendAsync(req, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, $"Failed to create Azure DevOps thread ({(int)resp.StatusCode}): {ExtractErrorMessage(respBody)}");

                using var doc = JsonDocument.Parse(respBody);
                var threadId = doc.RootElement.GetProperty("id").GetInt32().ToString();
                var commentId = "1";
                if (doc.RootElement.TryGetProperty("comments", out var cs) && cs.GetArrayLength() > 0)
                    commentId = cs[0].GetProperty("id").GetInt32().ToString();

                return (true, new PullRequestCommentThread
                {
                    ThreadId = threadId,
                    FilePath = filePath.TrimStart('/'),
                    Line = safeLine,
                    Side = side,
                    IsResolved = false,
                    Comments = new List<PullRequestComment>
                    {
                        new PullRequestComment
                        {
                            Id = commentId,
                            Author = "You",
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
                var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/threads?api-version=7.1";
                var payload = new
                {
                    comments = new[] { new { parentCommentId = 0, content = body, commentType = 1 } },
                    status = 1
                };
                using var req = CreateRequest(HttpMethod.Post, url, token, payload);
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
                var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/threads/{threadId}/comments?api-version=7.1";
                using var req = CreateRequest(HttpMethod.Post, url, token, new { content = body, parentCommentId = 1, commentType = 1 });
                using var resp = await _http.SendAsync(req, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, ExtractErrorMessage(respBody));

                using var doc = JsonDocument.Parse(respBody);
                var cid = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetInt32().ToString() : Guid.NewGuid().ToString("N");
                return (true, new PullRequestComment
                {
                    Id = cid,
                    Author = "You",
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
                var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/threads/{threadId}?api-version=7.1";
                var status = resolved ? 2 : 1; // 2 = fixed, 1 = active
                using var req = CreateRequest(HttpMethod.Patch, url, token, new { status });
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
                var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/threads/{threadId}/comments/{commentId}?api-version=7.1";
                using var req = CreateRequest(HttpMethod.Patch, url, token, new { content = newBody });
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
                var url = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/threads/{threadId}/comments/{commentId}?api-version=7.1";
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
                // Resolve current authenticated user ID for voting
                var connUrl = $"https://dev.azure.com/{Uri.EscapeDataString(remote.OwnerOrOrg)}/_apis/connectionData?api-version=7.1-preview";
                using var connReq = CreateRequest(HttpMethod.Get, connUrl, token);
                using var connResp = await _http.SendAsync(connReq, ct);
                if (!connResp.IsSuccessStatusCode)
                    return (false, "Could not resolve current Azure DevOps user identity for voting.");

                using var connDoc = JsonDocument.Parse(await connResp.Content.ReadAsStringAsync(ct));
                var userId = connDoc.RootElement.GetProperty("authenticatedUser").GetProperty("id").GetString();

                int vote = action.ToLowerInvariant() switch
                {
                    "approve" => 10,
                    "approve_suggestions" => 5,
                    "wait_for_author" => -5,
                    "request_changes" or "reject" => -10,
                    _ => 0
                };

                var voteUrl = $"{RepoApiBase(remote)}/pullrequests/{prNumber}/reviewers/{userId}?api-version=7.1";
                using var voteReq = CreateRequest(HttpMethod.Put, voteUrl, token, new { vote });
                using var voteResp = await _http.SendAsync(voteReq, ct);
                if (!voteResp.IsSuccessStatusCode)
                    return (false, ExtractErrorMessage(await voteResp.Content.ReadAsStringAsync(ct)));

                if (!string.IsNullOrWhiteSpace(body))
                {
                    await AddGeneralCommentAsync(remote, token, prNumber, body, ct);
                }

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
                var mergeStrategy = strategy.ToLowerInvariant() switch
                {
                    "squash" => "squash",
                    "rebase" => "rebase",
                    _ => "noFastForward"
                };

                var url = $"{RepoApiBase(remote)}/pullrequests/{pr.Number}?api-version=7.1";
                var payload = new
                {
                    status = "completed",
                    lastMergeSourceCommit = new { commitId = pr.SourceCommit },
                    completionOptions = new
                    {
                        mergeStrategy,
                        deleteSourceBranch,
                        mergeCommitMessage = string.IsNullOrWhiteSpace(commitMessage) ? $"Merged PR {pr.Number}: {pr.Title}" : commitMessage
                    }
                };

                using var req = CreateRequest(HttpMethod.Patch, url, token, payload);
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

        private static PullRequestInfo ParsePullRequest(JsonElement item, GitRemoteMetadata remote)
        {
            var prId = item.GetProperty("pullRequestId").GetInt32();
            var status = item.TryGetProperty("status", out var st) ? st.GetString() ?? "active" : "active";
            var normalizedState = status.Equals("completed", StringComparison.OrdinalIgnoreCase)
                ? "merged"
                : (status.Equals("abandoned", StringComparison.OrdinalIgnoreCase) ? "closed" : "open");

            var pr = new PullRequestInfo
            {
                Provider = GitProviderType.AzureDevOps,
                Number = prId,
                Title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                Description = item.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty,
                State = normalizedState,
                IsDraft = item.TryGetProperty("isDraft", out var dr) && dr.GetBoolean(),
                SourceBranch = StripRefsHeads(item.TryGetProperty("sourceRefName", out var sr) ? sr.GetString() ?? string.Empty : string.Empty),
                TargetBranch = StripRefsHeads(item.TryGetProperty("targetRefName", out var tr) ? tr.GetString() ?? string.Empty : string.Empty),
                MergeStatus = item.TryGetProperty("mergeStatus", out var ms) ? ms.GetString() ?? string.Empty : string.Empty,
                WebUrl = $"https://dev.azure.com/{Uri.EscapeDataString(remote.OwnerOrOrg)}/{Uri.EscapeDataString(remote.Project)}/_git/{Uri.EscapeDataString(remote.RepoName)}/pullrequest/{prId}"
            };

            if (item.TryGetProperty("createdBy", out var cb) && cb.TryGetProperty("displayName", out var dn))
                pr.Author = dn.GetString() ?? string.Empty;

            if (item.TryGetProperty("lastMergeSourceCommit", out var sc) && sc.TryGetProperty("commitId", out var scid))
                pr.SourceCommit = scid.GetString() ?? string.Empty;

            if (item.TryGetProperty("lastMergeTargetCommit", out var tc) && tc.TryGetProperty("commitId", out var tcid))
                pr.TargetCommit = tcid.GetString() ?? string.Empty;

            if (item.TryGetProperty("creationDate", out var cd) && DateTimeOffset.TryParse(cd.GetString(), out var created))
                pr.CreatedAt = created;

            if (item.TryGetProperty("reviewers", out var revs) && revs.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in revs.EnumerateArray())
                {
                    int vote = r.TryGetProperty("vote", out var v) ? v.GetInt32() : 0;
                    pr.Reviewers.Add(new PullRequestReviewer
                    {
                        Id = r.TryGetProperty("id", out var rid) ? rid.GetString() ?? string.Empty : string.Empty,
                        DisplayName = r.TryGetProperty("displayName", out var rdn) ? rdn.GetString() ?? string.Empty : string.Empty,
                        VoteCode = vote,
                        VoteLabel = vote switch
                        {
                            10 => "Approved",
                            5 => "Approved with suggestions",
                            -5 => "Waiting for author",
                            -10 => "Rejected",
                            _ => "Pending"
                        }
                    });
                }
            }

            return pr;
        }

        private static string EnsureRefsHeads(string branch)
        {
            var clean = branch.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
                ? branch.Substring("origin/".Length)
                : branch;
            return clean.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase) ? clean : $"refs/heads/{clean}";
        }

        private static string StripRefsHeads(string refName) =>
            refName.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase)
                ? refName.Substring("refs/heads/".Length)
                : refName;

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
