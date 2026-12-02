using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace MarkdownPro.Models
{
    public enum GitProviderType
    {
        None,
        GitHub,
        AzureDevOps
    }

    public class GitRemoteMetadata
    {
        public GitProviderType Provider { get; set; } = GitProviderType.None;
        public string RemoteName { get; set; } = "origin";
        public string RemoteUrl { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public string OwnerOrOrg { get; set; } = string.Empty;
        public string Project { get; set; } = string.Empty; // Azure DevOps project
        public string RepoName { get; set; } = string.Empty;

        public string ProviderDisplayName => Provider switch
        {
            GitProviderType.GitHub => "GitHub",
            GitProviderType.AzureDevOps => "Azure DevOps",
            _ => "Git"
        };

        public string RepoSlug => Provider switch
        {
            GitProviderType.GitHub => $"{OwnerOrOrg}/{RepoName}",
            GitProviderType.AzureDevOps => $"{OwnerOrOrg}/{Project}/{RepoName}",
            _ => RepoName
        };
    }

    public class GitRepoStatus
    {
        public bool IsGitInstalled { get; set; }
        public string? GitVersion { get; set; }
        public bool IsGitRepo { get; set; }
        public string? RepoRoot { get; set; }
        public string CurrentBranch { get; set; } = string.Empty;
        public string? UpstreamBranch { get; set; }
        public int Ahead { get; set; }
        public int Behind { get; set; }
        public bool IsMerging { get; set; }
        public bool IsRebasing { get; set; }
        public GitRemoteMetadata Remote { get; set; } = new();
        public List<GitFileChange> StagedChanges { get; set; } = new();
        public List<GitFileChange> UnstagedChanges { get; set; } = new();
        public List<GitFileChange> UntrackedFiles { get; set; } = new();
        public List<GitFileChange> ConflictedFiles { get; set; } = new();

        public int TotalChangesCount =>
            StagedChanges.Count + UnstagedChanges.Count + UntrackedFiles.Count + ConflictedFiles.Count;

        public string SyncBadgeText
        {
            get
            {
                if (!IsGitRepo) return string.Empty;
                var parts = new List<string>();
                if (Ahead > 0) parts.Add($"↑{Ahead}");
                if (Behind > 0) parts.Add($"↓{Behind}");
                return string.Join(" ", parts);
            }
        }
    }

    public class GitFileChange
    {
        public string RelativePath { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string StatusCode { get; set; } = "M"; // M, A, D, R, ?, U
        public string? OldPath { get; set; }
        public bool IsStaged { get; set; }
        public bool IsConflicted { get; set; }

        public string FileName => Path.GetFileName(RelativePath);

        public string DirectoryLabel
        {
            get
            {
                var dir = Path.GetDirectoryName(RelativePath)?.Replace('\\', '/');
                return string.IsNullOrEmpty(dir) ? string.Empty : dir;
            }
        }

        public string StatusBadge => StatusCode switch
        {
            "M" => "M",
            "A" => "A",
            "D" => "D",
            "R" => "R",
            "?" => "U",
            "U" => "!",
            _ => StatusCode
        };

        public bool IsMarkdown =>
            RelativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
            RelativePath.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase) ||
            RelativePath.EndsWith(".mdown", StringComparison.OrdinalIgnoreCase);
    }

    public class GitBranchInfo
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public bool IsCurrent { get; set; }
        public bool IsRemote { get; set; }
        public string? Upstream { get; set; }
        public string LastCommitHash { get; set; } = string.Empty;
        public string LastCommitSubject { get; set; } = string.Empty;
        public string LastCommitDate { get; set; } = string.Empty;

        public string DisplayLabel => IsCurrent ? $"● {Name}" : Name;
    }

    public class GitCommitInfo
    {
        public string Hash { get; set; } = string.Empty;
        public string ShortHash { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string AuthorEmail { get; set; } = string.Empty;
        public string DateRelative { get; set; } = string.Empty;
        public string DateIso { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
    }

    public class GitStashInfo
    {
        public int Index { get; set; }
        public string RefName { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string DateRelative { get; set; } = string.Empty;
    }

    public class GitRemoteInfo
    {
        public string Name { get; set; } = string.Empty;
        public string FetchUrl { get; set; } = string.Empty;
        public string PushUrl { get; set; } = string.Empty;
    }

    public class GitCommandResult
    {
        public bool Success { get; set; }
        public int ExitCode { get; set; }
        public string StdOut { get; set; } = string.Empty;
        public string StdErr { get; set; } = string.Empty;
        public string ErrorMessage => !string.IsNullOrWhiteSpace(StdErr) ? StdErr.Trim() : StdOut.Trim();
    }

    public class PullRequestInfo
    {
        public int Number { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string State { get; set; } = "open"; // open/active, closed/abandoned, merged/completed
        public bool IsDraft { get; set; }
        public string Author { get; set; } = string.Empty;
        public string AuthorAvatarUrl { get; set; } = string.Empty;
        public string SourceBranch { get; set; } = string.Empty;
        public string TargetBranch { get; set; } = string.Empty;
        public string SourceCommit { get; set; } = string.Empty;
        public string TargetCommit { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string WebUrl { get; set; } = string.Empty;
        public string MergeStatus { get; set; } = string.Empty;
        public GitProviderType Provider { get; set; }
        public List<PullRequestReviewer> Reviewers { get; set; } = new();
        public List<PullRequestCheck> Checks { get; set; } = new();

        public string DisplayNumber => $"#{Number}";
        public string BranchSummary => $"{SourceBranch} → {TargetBranch}";
        public string StateBadge => IsDraft ? "DRAFT" : State.ToUpperInvariant();
        public string CreatedRelative
        {
            get
            {
                var span = DateTimeOffset.UtcNow - CreatedAt;
                if (span.TotalMinutes < 1) return "just now";
                if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}m ago";
                if (span.TotalDays < 1) return $"{(int)span.TotalHours}h ago";
                if (span.TotalDays < 30) return $"{(int)span.TotalDays}d ago";
                return CreatedAt.ToString("yyyy-MM-dd");
            }
        }
    }

    public class PullRequestReviewer
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Login { get; set; } = string.Empty;
        public string VoteLabel { get; set; } = "Pending"; // Approved, Changes Requested, Waiting, Rejected, Pending
        public int VoteCode { get; set; } // Azure DevOps: 10, 5, 0, -5, -10
    }

    public class PullRequestCheck
    {
        public string Name { get; set; } = string.Empty;
        public string State { get; set; } = "pending"; // success, failure, pending
        public string Description { get; set; } = string.Empty;
        public string TargetUrl { get; set; } = string.Empty;
        public string StateIcon => State switch
        {
            "success" => "✓",
            "failure" => "✕",
            _ => "○"
        };
    }

    public class PullRequestFileChange
    {
        public string Path { get; set; } = string.Empty;
        public string? OldPath { get; set; }
        public string Status { get; set; } = "M"; // M, A, D, R
        public int Additions { get; set; }
        public int Deletions { get; set; }
        public string Patch { get; set; } = string.Empty;
        public string BaseContent { get; set; } = string.Empty;
        public string HeadContent { get; set; } = string.Empty;
        public string BaseCommitShort { get; set; } = string.Empty;
        public string HeadCommitShort { get; set; } = string.Empty;

        public string FileName => System.IO.Path.GetFileName(Path);
        public string FolderLabel
        {
            get
            {
                var dir = System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/');
                return string.IsNullOrEmpty(dir) ? "(root)" : dir;
            }
        }

        public bool IsMarkdown =>
            Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
            Path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    public class PullRequestCommentThread
    {
        [JsonPropertyName("threadId")]
        public string ThreadId { get; set; } = string.Empty;

        [JsonPropertyName("filePath")]
        public string FilePath { get; set; } = string.Empty;

        [JsonPropertyName("line")]
        public int Line { get; set; }

        [JsonPropertyName("endLine")]
        public int? EndLine { get; set; }

        [JsonPropertyName("side")]
        public string Side { get; set; } = "right"; // "left" or "right"

        [JsonPropertyName("isResolved")]
        public bool IsResolved { get; set; }

        [JsonPropertyName("comments")]
        public List<PullRequestComment> Comments { get; set; } = new();
    }

    public class PullRequestComment
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("author")]
        public string Author { get; set; } = string.Empty;

        [JsonPropertyName("authorAvatar")]
        public string AuthorAvatar { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;

        [JsonPropertyName("createdAt")]
        public string CreatedAt { get; set; } = string.Empty;

        [JsonPropertyName("isOwn")]
        public bool IsOwn { get; set; }
    }

    public class CreatePullRequestRequest
    {
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string SourceBranch { get; set; } = string.Empty;
        public string TargetBranch { get; set; } = string.Empty;
        public bool IsDraft { get; set; }
        public List<string> ReviewerLogins { get; set; } = new();
    }

    public class DeviceFlowStartResult
    {
        public bool Success { get; set; }
        public string UserCode { get; set; } = string.Empty;
        public string VerificationUri { get; set; } = string.Empty;
        public string DeviceCode { get; set; } = string.Empty;
        public int IntervalSeconds { get; set; } = 5;
        public int ExpiresInSeconds { get; set; } = 900;
        public string ErrorMessage { get; set; } = string.Empty;
    }
}
