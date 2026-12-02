using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MarkdownPro.Models;

namespace MarkdownPro.Services
{
    public sealed class GitCliService
    {
        private string? _cachedGitPath;

        public string? FindGitExecutable()
        {
            if (!string.IsNullOrEmpty(_cachedGitPath) && File.Exists(_cachedGitPath))
                return _cachedGitPath;

            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe")
            };

            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var p = Path.Combine(dir.Trim(), "git.exe");
                    if (File.Exists(p))
                    {
                        _cachedGitPath = p;
                        return p;
                    }
                }
                catch { }
            }

            foreach (var c in candidates)
            {
                if (File.Exists(c))
                {
                    _cachedGitPath = c;
                    return c;
                }
            }

            return null;
        }

        public void InvalidateGitPathCache() => _cachedGitPath = null;

        public async Task<(bool Installed, string? Version)> CheckGitInstalledAsync()
        {
            var git = FindGitExecutable();
            if (git == null) return (false, null);

            var res = await RunGitAsync(null, new[] { "--version" }, timeoutMs: 8000);
            if (!res.Success) return (false, null);
            return (true, res.StdOut.Trim());
        }

        /// <summary>
        /// Installs Git for Windows via winget, with fallback to downloading the official installer from GitHub releases.
        /// </summary>
        public async Task<(bool Success, string Message)> InstallGitAsync(IProgress<string>? progress = null, CancellationToken ct = default)
        {
            progress?.Report("Checking for winget...");

            try
            {
                var wingetPsi = new ProcessStartInfo
                {
                    FileName = "winget",
                    Arguments = "install --id Git.Git -e --source winget --accept-source-agreements --accept-package-agreements --silent",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(wingetPsi);
                if (proc != null)
                {
                    progress?.Report("Installing Git for Windows via winget...");
                    await proc.WaitForExitAsync(ct);
                    InvalidateGitPathCache();
                    if (FindGitExecutable() != null)
                    {
                        return (true, "Git for Windows was installed successfully via winget.");
                    }
                }
            }
            catch
            {
                // Fall back to direct installer download
            }

            try
            {
                progress?.Report("Downloading official Git for Windows installer...");
                using var http = new HttpClient();
                http.DefaultRequestHeaders.UserAgent.ParseAdd("MarkdownPro-GitInstaller/1.0");
                var releaseJson = await http.GetStringAsync("https://api.github.com/repos/git-for-windows/git/releases/latest", ct);

                var archToken = Environment.Is64BitOperatingSystem ? "64-bit.exe" : "32-bit.exe";
                var match = Regex.Match(releaseJson, $"\"browser_download_url\"\\s*:\\s*\"([^\"]+Git-[^\"]+{Regex.Escape(archToken)})\"");
                if (!match.Success)
                {
                    return (false, "Could not locate the official Git for Windows installer URL. Please install Git manually from https://git-scm.com.");
                }

                var downloadUrl = match.Groups[1].Value;
                var installerPath = Path.Combine(Path.GetTempPath(), "Git-Installer-MarkdownPro.exe");

                using (var stream = await http.GetStreamAsync(downloadUrl, ct))
                using (var fs = File.Create(installerPath))
                {
                    await stream.CopyToAsync(fs, ct);
                }

                progress?.Report("Running Git for Windows installer...");
                var installPsi = new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = "/VERYSILENT /NORESTART /NOCANCEL /SP-",
                    UseShellExecute = true
                };

                using var installProc = Process.Start(installPsi);
                if (installProc != null)
                {
                    await installProc.WaitForExitAsync(ct);
                }

                InvalidateGitPathCache();
                if (FindGitExecutable() != null)
                {
                    return (true, "Git for Windows was downloaded and installed successfully.");
                }

                return (false, "Git installer finished, but git.exe was not found yet. You may need to restart Markdown Pro.");
            }
            catch (Exception ex)
            {
                return (false, $"Automatic Git installation failed: {ex.Message}");
            }
        }

        public async Task<GitCommandResult> RunGitAsync(
            string? workingDirectory,
            IEnumerable<string> args,
            int timeoutMs = 60000,
            CancellationToken ct = default)
        {
            var gitExe = FindGitExecutable();
            if (gitExe == null)
            {
                return new GitCommandResult
                {
                    Success = false,
                    ExitCode = -1,
                    StdErr = "git.exe is not installed."
                };
            }

            var psi = new ProcessStartInfo
            {
                FileName = gitExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            {
                psi.WorkingDirectory = workingDirectory;
            }

            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["LC_ALL"] = "C.UTF-8";

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                using var proc = new Process { StartInfo = psi };
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                proc.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);

                await proc.WaitForExitAsync(timeoutCts.Token);

                return new GitCommandResult
                {
                    Success = proc.ExitCode == 0,
                    ExitCode = proc.ExitCode,
                    StdOut = stdout.ToString(),
                    StdErr = stderr.ToString()
                };
            }
            catch (OperationCanceledException)
            {
                return new GitCommandResult { Success = false, ExitCode = -2, StdErr = "Git operation timed out or was cancelled." };
            }
            catch (Exception ex)
            {
                return new GitCommandResult { Success = false, ExitCode = -1, StdErr = ex.Message };
            }
        }

        public async Task<string?> GetRepoRootAsync(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return null;

            var res = await RunGitAsync(folderPath, new[] { "rev-parse", "--show-toplevel" }, timeoutMs: 8000);
            if (!res.Success) return null;
            var root = res.StdOut.Trim();
            return string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root);
        }

        public async Task<GitRepoStatus> GetStatusAsync(string folderPath)
        {
            var status = new GitRepoStatus();
            var (installed, version) = await CheckGitInstalledAsync();
            status.IsGitInstalled = installed;
            status.GitVersion = version;
            if (!installed) return status;

            var repoRoot = await GetRepoRootAsync(folderPath);
            if (string.IsNullOrEmpty(repoRoot)) return status;

            status.IsGitRepo = true;
            status.RepoRoot = repoRoot;

            var gitDir = Path.Combine(repoRoot, ".git");
            status.IsMerging = File.Exists(Path.Combine(gitDir, "MERGE_HEAD"));
            status.IsRebasing = Directory.Exists(Path.Combine(gitDir, "rebase-merge")) ||
                                Directory.Exists(Path.Combine(gitDir, "rebase-apply"));

            var statusRes = await RunGitAsync(repoRoot, new[] { "--no-optional-locks", "status", "--porcelain=v2", "--branch", "-uall" });
            if (statusRes.Success)
            {
                ParsePorcelainV2Status(status, statusRes.StdOut, repoRoot);
            }

            var remoteUrlRes = await RunGitAsync(repoRoot, new[] { "remote", "get-url", "origin" });
            if (remoteUrlRes.Success && !string.IsNullOrWhiteSpace(remoteUrlRes.StdOut))
            {
                status.Remote = ParseRemoteProvider("origin", remoteUrlRes.StdOut.Trim());
            }
            else
            {
                var remotes = await GetRemotesAsync(repoRoot);
                if (remotes.Count > 0)
                {
                    status.Remote = ParseRemoteProvider(remotes[0].Name, remotes[0].FetchUrl);
                }
            }

            return status;
        }

        private static void ParsePorcelainV2Status(GitRepoStatus status, string output, string repoRoot)
        {
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (line.StartsWith("# branch.head "))
                {
                    status.CurrentBranch = line.Substring("# branch.head ".Length).Trim();
                }
                else if (line.StartsWith("# branch.upstream "))
                {
                    status.UpstreamBranch = line.Substring("# branch.upstream ".Length).Trim();
                }
                else if (line.StartsWith("# branch.ab "))
                {
                    var parts = line.Substring("# branch.ab ".Length).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var p in parts)
                    {
                        if (p.StartsWith("+") && int.TryParse(p.Substring(1), out int ahead))
                            status.Ahead = ahead;
                        else if (p.StartsWith("-") && int.TryParse(p.Substring(1), out int behind))
                            status.Behind = behind;
                    }
                }
                else if (line.StartsWith("1 "))
                {
                    // 1 XY sub mH mI mW hH hI path
                    var parts = line.Split(' ', 9);
                    if (parts.Length >= 9)
                    {
                        var xy = parts[1];
                        var path = UnquoteGitPath(parts[8]);
                        AddChangeEntries(status, repoRoot, xy, path, null);
                    }
                }
                else if (line.StartsWith("2 "))
                {
                    // 2 XY sub mH mI mW hH hI Xscore path\torigPath
                    var parts = line.Split(' ', 10);
                    if (parts.Length >= 10)
                    {
                        var xy = parts[1];
                        var pathParts = parts[9].Split('\t');
                        var newPath = UnquoteGitPath(pathParts[0]);
                        var oldPath = pathParts.Length > 1 ? UnquoteGitPath(pathParts[1]) : null;
                        AddChangeEntries(status, repoRoot, xy, newPath, oldPath);
                    }
                }
                else if (line.StartsWith("u "))
                {
                    // u XY sub m1 m2 m3 mW h1 h2 h3 path
                    var parts = line.Split(' ', 11);
                    if (parts.Length >= 11)
                    {
                        var path = UnquoteGitPath(parts[10]);
                        status.ConflictedFiles.Add(new GitFileChange
                        {
                            RelativePath = path,
                            FullPath = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar)),
                            StatusCode = "U",
                            IsConflicted = true
                        });
                    }
                }
                else if (line.StartsWith("? "))
                {
                    var path = UnquoteGitPath(line.Substring(2));
                    status.UntrackedFiles.Add(new GitFileChange
                    {
                        RelativePath = path,
                        FullPath = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar)),
                        StatusCode = "?"
                    });
                }
            }
        }

        private static void AddChangeEntries(GitRepoStatus status, string repoRoot, string xy, string path, string? oldPath)
        {
            if (xy.Length < 2) return;
            char x = xy[0];
            char y = xy[1];
            var fullPath = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar));

            if (x != '.')
            {
                status.StagedChanges.Add(new GitFileChange
                {
                    RelativePath = path,
                    FullPath = fullPath,
                    OldPath = oldPath,
                    StatusCode = x.ToString(),
                    IsStaged = true
                });
            }

            if (y != '.')
            {
                status.UnstagedChanges.Add(new GitFileChange
                {
                    RelativePath = path,
                    FullPath = fullPath,
                    OldPath = oldPath,
                    StatusCode = y.ToString(),
                    IsStaged = false
                });
            }
        }

        private static string UnquoteGitPath(string path)
        {
            var trimmed = path.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            {
                trimmed = trimmed.Substring(1, trimmed.Length - 2)
                    .Replace("\\\"", "\"")
                    .Replace("\\\\", "\\");
            }
            return trimmed;
        }

        public static GitRemoteMetadata ParseRemoteProvider(string remoteName, string url)
        {
            var meta = new GitRemoteMetadata
            {
                RemoteName = remoteName,
                RemoteUrl = url
            };

            if (string.IsNullOrWhiteSpace(url)) return meta;

            // GitHub HTTPS: https://github.com/owner/repo(.git)
            var ghHttps = Regex.Match(url, @"https?://(?:[^@]+@)?github\.com/([^/]+)/([^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
            if (ghHttps.Success)
            {
                meta.Provider = GitProviderType.GitHub;
                meta.Host = "github.com";
                meta.OwnerOrOrg = ghHttps.Groups[1].Value;
                meta.RepoName = ghHttps.Groups[2].Value;
                return meta;
            }

            // GitHub SSH: git@github.com:owner/repo(.git)
            var ghSsh = Regex.Match(url, @"git@github\.com:([^/]+)/([^/\s]+?)(?:\.git)?$", RegexOptions.IgnoreCase);
            if (ghSsh.Success)
            {
                meta.Provider = GitProviderType.GitHub;
                meta.Host = "github.com";
                meta.OwnerOrOrg = ghSsh.Groups[1].Value;
                meta.RepoName = ghSsh.Groups[2].Value;
                return meta;
            }

            // Azure DevOps HTTPS: https://dev.azure.com/{org}/{project}/_git/{repo}
            var adoHttps = Regex.Match(url, @"https?://(?:[^@]+@)?dev\.azure\.com/([^/]+)/([^/]+)/_git/([^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
            if (adoHttps.Success)
            {
                meta.Provider = GitProviderType.AzureDevOps;
                meta.Host = "dev.azure.com";
                meta.OwnerOrOrg = Uri.UnescapeDataString(adoHttps.Groups[1].Value);
                meta.Project = Uri.UnescapeDataString(adoHttps.Groups[2].Value);
                meta.RepoName = Uri.UnescapeDataString(adoHttps.Groups[3].Value);
                return meta;
            }

            // Azure DevOps legacy HTTPS: https://{org}.visualstudio.com/{project}/_git/{repo} or DefaultCollection/{project}/_git/{repo}
            var adoLegacy = Regex.Match(url, @"https?://(?:[^@]+@)?([^.]+)\.visualstudio\.com/(?:DefaultCollection/)?([^/]+)/_git/([^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
            if (adoLegacy.Success)
            {
                meta.Provider = GitProviderType.AzureDevOps;
                meta.Host = "dev.azure.com";
                meta.OwnerOrOrg = Uri.UnescapeDataString(adoLegacy.Groups[1].Value);
                meta.Project = Uri.UnescapeDataString(adoLegacy.Groups[2].Value);
                meta.RepoName = Uri.UnescapeDataString(adoLegacy.Groups[3].Value);
                return meta;
            }

            // Azure DevOps SSH: git@ssh.dev.azure.com:v3/{org}/{project}/{repo}
            var adoSsh = Regex.Match(url, @"git@ssh\.dev\.azure\.com:v3/([^/]+)/([^/]+)/([^/\s]+?)(?:\.git)?$", RegexOptions.IgnoreCase);
            if (adoSsh.Success)
            {
                meta.Provider = GitProviderType.AzureDevOps;
                meta.Host = "dev.azure.com";
                meta.OwnerOrOrg = Uri.UnescapeDataString(adoSsh.Groups[1].Value);
                meta.Project = Uri.UnescapeDataString(adoSsh.Groups[2].Value);
                meta.RepoName = Uri.UnescapeDataString(adoSsh.Groups[3].Value);
                return meta;
            }

            return meta;
        }

        // === STAGING & COMMITTING ===

        public Task<GitCommandResult> StageFileAsync(string repoRoot, string relativePath) =>
            RunGitAsync(repoRoot, new[] { "add", "--", relativePath });

        public Task<GitCommandResult> StageAllAsync(string repoRoot) =>
            RunGitAsync(repoRoot, new[] { "add", "-A" });

        public Task<GitCommandResult> UnstageFileAsync(string repoRoot, string relativePath) =>
            RunGitAsync(repoRoot, new[] { "reset", "HEAD", "--", relativePath });

        public Task<GitCommandResult> UnstageAllAsync(string repoRoot) =>
            RunGitAsync(repoRoot, new[] { "reset", "HEAD" });

        public async Task<GitCommandResult> DiscardFileAsync(string repoRoot, GitFileChange file)
        {
            if (file.StatusCode == "?")
            {
                try
                {
                    if (File.Exists(file.FullPath)) File.Delete(file.FullPath);
                    return new GitCommandResult { Success = true };
                }
                catch (Exception ex)
                {
                    return new GitCommandResult { Success = false, StdErr = ex.Message };
                }
            }
            return await RunGitAsync(repoRoot, new[] { "checkout", "--", file.RelativePath });
        }

        public Task<GitCommandResult> CommitAsync(string repoRoot, string message, bool amend = false)
        {
            var args = new List<string> { "commit", "-m", message };
            if (amend) args.Add("--amend");
            return RunGitAsync(repoRoot, args);
        }

        public Task<GitCommandResult> UndoLastCommitAsync(string repoRoot) =>
            RunGitAsync(repoRoot, new[] { "reset", "--soft", "HEAD~1" });

        // === SYNC (FETCH / PULL / PUSH) ===

        public Task<GitCommandResult> FetchAsync(string repoRoot) =>
            RunGitAsync(repoRoot, new[] { "fetch", "--all", "--prune" }, timeoutMs: 120000);

        public Task<GitCommandResult> PullAsync(string repoRoot) =>
            RunGitAsync(repoRoot, new[] { "pull" }, timeoutMs: 120000);

        public async Task<GitCommandResult> PushAsync(string repoRoot, string? currentBranch = null, bool setUpstreamIfNeeded = true)
        {
            var res = await RunGitAsync(repoRoot, new[] { "push" }, timeoutMs: 120000);
            if (!res.Success && setUpstreamIfNeeded && !string.IsNullOrWhiteSpace(currentBranch) &&
                res.StdErr.Contains("has no upstream branch", StringComparison.OrdinalIgnoreCase))
            {
                return await RunGitAsync(repoRoot, new[] { "push", "--set-upstream", "origin", currentBranch }, timeoutMs: 120000);
            }
            return res;
        }

        // === BRANCHES & MERGE ===

        public async Task<List<GitBranchInfo>> GetBranchesAsync(string repoRoot)
        {
            var branches = new List<GitBranchInfo>();
            var res = await RunGitAsync(repoRoot, new[]
            {
                "for-each-ref",
                "--sort=-committerdate",
                "--format=%(HEAD)|%(refname:short)|%(refname)|%(upstream:short)|%(objectname:short)|%(committerdate:relative)|%(subject)",
                "refs/heads",
                "refs/remotes"
            });

            if (!res.Success) return branches;

            foreach (var line in res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|', 7);
                if (parts.Length < 7) continue;
                var shortName = parts[1];
                if (shortName.EndsWith("/HEAD", StringComparison.OrdinalIgnoreCase)) continue;

                branches.Add(new GitBranchInfo
                {
                    IsCurrent = parts[0].Trim() == "*",
                    Name = shortName,
                    FullName = parts[2],
                    IsRemote = parts[2].StartsWith("refs/remotes/", StringComparison.OrdinalIgnoreCase),
                    Upstream = string.IsNullOrWhiteSpace(parts[3]) ? null : parts[3],
                    LastCommitHash = parts[4],
                    LastCommitDate = parts[5],
                    LastCommitSubject = parts[6]
                });
            }

            return branches;
        }

        public Task<GitCommandResult> CreateBranchAsync(string repoRoot, string branchName, string? startPoint = null)
        {
            var args = new List<string> { "checkout", "-b", branchName };
            if (!string.IsNullOrWhiteSpace(startPoint)) args.Add(startPoint);
            return RunGitAsync(repoRoot, args);
        }

        public async Task<GitCommandResult> SwitchBranchAsync(string repoRoot, string branchName, bool isRemote = false)
        {
            if (isRemote && branchName.Contains('/'))
            {
                var localName = branchName.Substring(branchName.IndexOf('/') + 1);
                var res = await RunGitAsync(repoRoot, new[] { "checkout", localName });
                if (res.Success) return res;
                return await RunGitAsync(repoRoot, new[] { "checkout", "-b", localName, "--track", branchName });
            }
            return await RunGitAsync(repoRoot, new[] { "checkout", branchName });
        }

        public Task<GitCommandResult> DeleteBranchAsync(string repoRoot, string branchName, bool force = false) =>
            RunGitAsync(repoRoot, new[] { "branch", force ? "-D" : "-d", branchName });

        public Task<GitCommandResult> RenameBranchAsync(string repoRoot, string oldName, string newName) =>
            RunGitAsync(repoRoot, new[] { "branch", "-m", oldName, newName });

        public Task<GitCommandResult> MergeBranchAsync(string repoRoot, string sourceBranch) =>
            RunGitAsync(repoRoot, new[] { "merge", sourceBranch });

        public Task<GitCommandResult> AbortMergeAsync(string repoRoot) =>
            RunGitAsync(repoRoot, new[] { "merge", "--abort" });

        public Task<GitCommandResult> RebaseBranchAsync(string repoRoot, string ontoBranch) =>
            RunGitAsync(repoRoot, new[] { "rebase", ontoBranch });

        // === DIFFS, FILE CONTENT & HISTORY ===

        public async Task<string> GetFileDiffAsync(string repoRoot, string relativePath, bool staged)
        {
            var args = staged
                ? new[] { "diff", "--cached", "--", relativePath }
                : new[] { "diff", "--", relativePath };
            var res = await RunGitAsync(repoRoot, args);
            return res.StdOut;
        }

        public async Task<string> GetFileContentAtRefAsync(string repoRoot, string gitRef, string relativePath)
        {
            var normalized = relativePath.Replace('\\', '/');
            var res = await RunGitAsync(repoRoot, new[] { "show", $"{gitRef}:{normalized}" });
            return res.Success ? res.StdOut : string.Empty;
        }

        public async Task<string> GetShortCommitHashAsync(string repoRoot, string gitRef)
        {
            var res = await RunGitAsync(repoRoot, new[] { "rev-parse", "--short=8", gitRef });
            return res.Success ? res.StdOut.Trim() : gitRef;
        }

        public async Task<List<GitCommitInfo>> GetLogAsync(string repoRoot, int maxCount = 50, string? range = null)
        {
            var commits = new List<GitCommitInfo>();
            var args = new List<string>
            {
                "log",
                $"-n{maxCount}",
                "--format=%H|%h|%an|%ae|%ar|%aI|%s"
            };
            if (!string.IsNullOrWhiteSpace(range)) args.Add(range);

            var res = await RunGitAsync(repoRoot, args);
            if (!res.Success) return commits;

            foreach (var line in res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|', 7);
                if (parts.Length < 7) continue;
                commits.Add(new GitCommitInfo
                {
                    Hash = parts[0],
                    ShortHash = parts[1],
                    Author = parts[2],
                    AuthorEmail = parts[3],
                    DateRelative = parts[4],
                    DateIso = parts[5],
                    Subject = parts[6]
                });
            }
            return commits;
        }

        public async Task<List<PullRequestFileChange>> GetRangeDiffFilesAsync(string repoRoot, string baseRef, string headRef)
        {
            var files = new List<PullRequestFileChange>();
            var numstatRes = await RunGitAsync(repoRoot, new[] { "diff", "--numstat", $"{baseRef}...{headRef}" });
            var nameStatusRes = await RunGitAsync(repoRoot, new[] { "diff", "--name-status", $"{baseRef}...{headRef}" });

            var statusMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (nameStatusRes.Success)
            {
                foreach (var line in nameStatusRes.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 2)
                    {
                        var st = parts[0].Length > 0 ? parts[0][0].ToString() : "M";
                        var path = parts[^1];
                        statusMap[path] = st;
                    }
                }
            }

            if (numstatRes.Success)
            {
                var baseShort = await GetShortCommitHashAsync(repoRoot, baseRef);
                var headShort = await GetShortCommitHashAsync(repoRoot, headRef);

                foreach (var line in numstatRes.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('\t');
                    if (parts.Length < 3) continue;
                    int.TryParse(parts[0], out int adds);
                    int.TryParse(parts[1], out int dels);
                    var path = parts[2];

                    files.Add(new PullRequestFileChange
                    {
                        Path = path,
                        Status = statusMap.TryGetValue(path, out var st) ? st : "M",
                        Additions = adds,
                        Deletions = dels,
                        BaseCommitShort = baseShort,
                        HeadCommitShort = headShort
                    });
                }
            }

            return files;
        }

        public async Task<List<PullRequestFileChange>> GetCommitFilesAsync(string repoRoot, string commitHash)
        {
            var files = new List<PullRequestFileChange>();
            var res = await RunGitAsync(repoRoot, new[] { "show", "--numstat", "--format=", commitHash });
            if (!res.Success) return files;

            var shortHash = commitHash.Length > 8 ? commitHash[..8] : commitHash;
            foreach (var line in res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                int.TryParse(parts[0], out int adds);
                int.TryParse(parts[1], out int dels);
                files.Add(new PullRequestFileChange
                {
                    Path = parts[2],
                    Status = "M",
                    Additions = adds,
                    Deletions = dels,
                    BaseCommitShort = $"{shortHash}~1",
                    HeadCommitShort = shortHash
                });
            }
            return files;
        }

        // === STASHES ===

        public async Task<List<GitStashInfo>> GetStashesAsync(string repoRoot)
        {
            var stashes = new List<GitStashInfo>();
            var res = await RunGitAsync(repoRoot, new[] { "stash", "list", "--format=%gd|%ar|%gs" });
            if (!res.Success) return stashes;

            int idx = 0;
            foreach (var line in res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|', 3);
                if (parts.Length < 3) continue;
                stashes.Add(new GitStashInfo
                {
                    Index = idx++,
                    RefName = parts[0],
                    DateRelative = parts[1],
                    Message = parts[2]
                });
            }
            return stashes;
        }

        public Task<GitCommandResult> StashPushAsync(string repoRoot, string? message = null, bool includeUntracked = true)
        {
            var args = new List<string> { "stash", "push" };
            if (includeUntracked) args.Add("-u");
            if (!string.IsNullOrWhiteSpace(message))
            {
                args.Add("-m");
                args.Add(message);
            }
            return RunGitAsync(repoRoot, args);
        }

        public Task<GitCommandResult> StashPopAsync(string repoRoot, string stashRef) =>
            RunGitAsync(repoRoot, new[] { "stash", "pop", stashRef });

        public Task<GitCommandResult> StashApplyAsync(string repoRoot, string stashRef) =>
            RunGitAsync(repoRoot, new[] { "stash", "apply", stashRef });

        public Task<GitCommandResult> StashDropAsync(string repoRoot, string stashRef) =>
            RunGitAsync(repoRoot, new[] { "stash", "drop", stashRef });

        // === REMOTES, INIT & CLONE ===

        public async Task<List<GitRemoteInfo>> GetRemotesAsync(string repoRoot)
        {
            var remotes = new Dictionary<string, GitRemoteInfo>(StringComparer.OrdinalIgnoreCase);
            var res = await RunGitAsync(repoRoot, new[] { "remote", "-v" });
            if (!res.Success) return new List<GitRemoteInfo>();

            foreach (var line in res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                var name = parts[0];
                var url = parts[1];
                var kind = parts[2];

                if (!remotes.TryGetValue(name, out var info))
                {
                    info = new GitRemoteInfo { Name = name };
                    remotes[name] = info;
                }
                if (kind.Contains("fetch", StringComparison.OrdinalIgnoreCase)) info.FetchUrl = url;
                if (kind.Contains("push", StringComparison.OrdinalIgnoreCase)) info.PushUrl = url;
            }
            return remotes.Values.ToList();
        }

        public Task<GitCommandResult> AddRemoteAsync(string repoRoot, string name, string url) =>
            RunGitAsync(repoRoot, new[] { "remote", "add", name, url });

        public Task<GitCommandResult> RemoveRemoteAsync(string repoRoot, string name) =>
            RunGitAsync(repoRoot, new[] { "remote", "remove", name });

        public Task<GitCommandResult> InitRepoAsync(string folderPath) =>
            RunGitAsync(folderPath, new[] { "init" });

        public Task<GitCommandResult> CloneRepoAsync(string repoUrl, string targetFolder) =>
            RunGitAsync(null, new[] { "clone", repoUrl, targetFolder }, timeoutMs: 300000);
    }
}
