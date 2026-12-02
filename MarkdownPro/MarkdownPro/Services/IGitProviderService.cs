using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MarkdownPro.Models;

namespace MarkdownPro.Services
{
    public interface IGitProviderService
    {
        GitProviderType ProviderType { get; }

        Task<(bool Success, string Username, string Error)> ValidateTokenAsync(string token, GitRemoteMetadata remote, CancellationToken ct = default);

        Task<DeviceFlowStartResult> StartDeviceFlowAsync(string? customClientId = null, CancellationToken ct = default);

        Task<(bool Success, string Token, string Error)> PollDeviceFlowAsync(DeviceFlowStartResult start, string? customClientId = null, CancellationToken ct = default);

        Task<List<PullRequestInfo>> ListPullRequestsAsync(GitRemoteMetadata remote, string token, string stateFilter = "open", CancellationToken ct = default);

        Task<PullRequestInfo?> GetPullRequestAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default);

        Task<(bool Success, PullRequestInfo? PullRequest, string Error)> CreatePullRequestAsync(GitRemoteMetadata remote, string token, CreatePullRequestRequest request, CancellationToken ct = default);

        Task<List<PullRequestFileChange>> GetPullRequestFilesAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default);

        Task<List<GitCommitInfo>> GetPullRequestCommitsAsync(GitRemoteMetadata remote, string token, int prNumber, CancellationToken ct = default);

        Task<List<PullRequestCheck>> GetPullRequestChecksAsync(GitRemoteMetadata remote, string token, PullRequestInfo pr, CancellationToken ct = default);

        Task<List<PullRequestCommentThread>> GetPullRequestThreadsAsync(GitRemoteMetadata remote, string token, int prNumber, string currentUser, CancellationToken ct = default);

        Task<(bool Success, PullRequestCommentThread? Thread, string Error)> AddLineCommentAsync(
            GitRemoteMetadata remote, string token, PullRequestInfo pr, string filePath, int line, string side, string body, CancellationToken ct = default);

        Task<(bool Success, string Error)> AddGeneralCommentAsync(
            GitRemoteMetadata remote, string token, int prNumber, string body, CancellationToken ct = default);

        Task<(bool Success, PullRequestComment? Comment, string Error)> ReplyToThreadAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, string body, CancellationToken ct = default);

        Task<(bool Success, string Error)> SetThreadResolvedAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, bool resolved, CancellationToken ct = default);

        Task<(bool Success, string Error)> EditCommentAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, string commentId, string newBody, CancellationToken ct = default);

        Task<(bool Success, string Error)> DeleteCommentAsync(
            GitRemoteMetadata remote, string token, int prNumber, string threadId, string commentId, CancellationToken ct = default);

        Task<(bool Success, string Error)> SubmitReviewAsync(
            GitRemoteMetadata remote, string token, int prNumber, string action, string body, CancellationToken ct = default);

        Task<(bool Success, string Error)> MergePullRequestAsync(
            GitRemoteMetadata remote, string token, PullRequestInfo pr, string strategy, bool deleteSourceBranch, string commitMessage, CancellationToken ct = default);
    }
}
