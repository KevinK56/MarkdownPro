using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MarkdownPro.Models;
using MarkdownPro.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace MarkdownPro
{
    public sealed partial class MainWindow
    {
        private readonly GitCliService _gitCli = new();
        private readonly GitHubProviderService _gitHubProvider = new();
        private readonly AzureDevOpsProviderService _azureDevOpsProvider = new();

        private readonly ObservableCollection<GitFileChange> _gitStagedChanges = new();
        private readonly ObservableCollection<GitFileChange> _gitUnstagedChanges = new();
        private readonly ObservableCollection<GitFileChange> _gitConflictedChanges = new();
        private readonly ObservableCollection<GitBranchInfo> _gitBranches = new();
        private readonly ObservableCollection<GitCommitInfo> _gitHistoryCommits = new();
        private readonly ObservableCollection<GitStashInfo> _gitStashes = new();

        private GitRepoStatus _gitStatus = new();
        private DispatcherQueueTimer? _gitAutoFetchTimer;
        private bool _isSuppressingGitBranchDropdown;
        private bool _isRefreshingGitStatus;
        private bool _isGitDrawerOpen;
        private string _activeGitDrawerTab = "changes";

        private void InitializeGitSubsystem()
        {
            GitStagedListView.ItemsSource = _gitStagedChanges;
            GitUnstagedListView.ItemsSource = _gitUnstagedChanges;
            GitConflictedListView.ItemsSource = _gitConflictedChanges;
            GitBranchesListView.ItemsSource = _gitBranches;
            GitHistoryListView.ItemsSource = _gitHistoryCommits;
            GitStashListView.ItemsSource = _gitStashes;

            PrChangedFilesListView.ItemsSource = _prChangedFiles;
            PrCommitsListView.ItemsSource = _prCommits;
            PrChecksListView.ItemsSource = _prChecks;
            GitPrListView.ItemsSource = _pullRequests;

            MenuGitAutoFetch.IsChecked = _session.GitAutoFetchEnabled;
            SetGitDrawerOpen(_session.IsGitDrawerOpen, saveSession: false);

            _gitAutoFetchTimer = DispatcherQueue.CreateTimer();
            _gitAutoFetchTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, _session.GitAutoFetchMinutes));
            _gitAutoFetchTimer.IsRepeating = true;
            _gitAutoFetchTimer.Tick += async (_, _) =>
            {
                if (_session.GitAutoFetchEnabled && _gitStatus.IsGitRepo && !string.IsNullOrEmpty(_gitStatus.RepoRoot))
                {
                    await _gitCli.FetchAsync(_gitStatus.RepoRoot);
                    await RefreshGitStatusAsync(refreshBranchesAndHistory: false);
                }
            };
            if (_session.GitAutoFetchEnabled) _gitAutoFetchTimer.Start();

            _ = RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private string? ResolveGitWorkingFolder()
        {
            if (!string.IsNullOrWhiteSpace(_rootOpenedFolderPath) && Directory.Exists(_rootOpenedFolderPath))
                return _rootOpenedFolderPath;
            if (!string.IsNullOrWhiteSpace(_currentFolderPath) && Directory.Exists(_currentFolderPath))
                return _currentFolderPath;
            if (_activeDocument != null && !string.IsNullOrWhiteSpace(_activeDocument.FilePath))
            {
                var dir = Path.GetDirectoryName(_activeDocument.FilePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return dir;
            }
            return null;
        }

        private void ToggleGitDrawer_Click(object sender, RoutedEventArgs e)
        {
            SetGitDrawerOpen(!_isGitDrawerOpen, saveSession: true);
            if (_isGitDrawerOpen)
            {
                _ = RefreshGitStatusAsync(refreshBranchesAndHistory: true);
            }
        }

        private void SetGitDrawerOpen(bool open, bool saveSession)
        {
            _isGitDrawerOpen = open;
            GitDrawerBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            GitDrawerColumn.Width = open ? new GridLength(330) : new GridLength(0);
            _session.IsGitDrawerOpen = open;
            if (saveSession) SaveSession();
        }

        private void ToggleGitAutoFetch_Click(object sender, RoutedEventArgs e)
        {
            _session.GitAutoFetchEnabled = MenuGitAutoFetch.IsChecked;
            if (_session.GitAutoFetchEnabled) _gitAutoFetchTimer?.Start();
            else _gitAutoFetchTimer?.Stop();
            SaveSession();
            TriggerNotification(_session.GitAutoFetchEnabled ? "Background Git auto-fetch enabled (every 5 min)." : "Background Git auto-fetch disabled.", InfoBarSeverity.Informational);
        }

        private async void GitRefreshStatus_Click(object sender, RoutedEventArgs e)
        {
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async Task RefreshGitStatusAsync(bool refreshBranchesAndHistory = false)
        {
            if (_isRefreshingGitStatus) return;
            _isRefreshingGitStatus = true;
            try
            {
            var folder = ResolveGitWorkingFolder();
            var (installed, version) = await _gitCli.CheckGitInstalledAsync();

            if (!installed)
            {
                _gitStatus = new GitRepoStatus { IsGitInstalled = false };
                TopBarGitBranchText.Text = "Git (Install)";
                TopBarGitSyncBadge.Visibility = Visibility.Collapsed;
                GitDrawerProviderText.Text = "";
                GitNotInstalledPanel.Visibility = Visibility.Visible;
                GitNoRepoPanel.Visibility = Visibility.Collapsed;
                GitBranchToolbar.Visibility = Visibility.Collapsed;
                HideAllGitTabPanels();
                return;
            }

            GitNotInstalledPanel.Visibility = Visibility.Collapsed;

            if (string.IsNullOrWhiteSpace(folder))
            {
                _gitStatus = new GitRepoStatus { IsGitInstalled = true, GitVersion = version, IsGitRepo = false };
                TopBarGitBranchText.Text = "Git";
                TopBarGitSyncBadge.Visibility = Visibility.Collapsed;
                GitDrawerProviderText.Text = "";
                GitNoRepoPanel.Visibility = Visibility.Visible;
                GitBranchToolbar.Visibility = Visibility.Collapsed;
                HideAllGitTabPanels();
                return;
            }

            var status = await _gitCli.GetStatusAsync(folder);
            _gitStatus = status;

            if (!status.IsGitRepo || string.IsNullOrEmpty(status.RepoRoot))
            {
                TopBarGitBranchText.Text = "Git";
                TopBarGitSyncBadge.Visibility = Visibility.Collapsed;
                GitDrawerProviderText.Text = "";
                GitNoRepoPanel.Visibility = Visibility.Visible;
                GitBranchToolbar.Visibility = Visibility.Collapsed;
                HideAllGitTabPanels();
                return;
            }

            GitNoRepoPanel.Visibility = Visibility.Collapsed;
            GitBranchToolbar.Visibility = Visibility.Visible;
            ShowActiveGitTabPanel();

            TopBarGitBranchText.Text = string.IsNullOrWhiteSpace(status.CurrentBranch) ? "HEAD" : status.CurrentBranch;
            var syncBadge = status.SyncBadgeText;
            if (!string.IsNullOrEmpty(syncBadge))
            {
                TopBarGitSyncBadge.Text = syncBadge;
                TopBarGitSyncBadge.Visibility = Visibility.Visible;
            }
            else
            {
                TopBarGitSyncBadge.Visibility = Visibility.Collapsed;
            }

            GitBehindCountText.Text = status.Behind.ToString();
            GitAheadCountText.Text = status.Ahead.ToString();
            GitDrawerProviderText.Text = status.Remote.Provider != GitProviderType.None
                ? $"· {status.Remote.ProviderDisplayName}"
                : string.Empty;

            GitMergeInProgressBanner.Visibility = status.IsMerging ? Visibility.Visible : Visibility.Collapsed;

            _gitConflictedChanges.Clear();
            foreach (var c in status.ConflictedFiles) _gitConflictedChanges.Add(c);
            GitConflictsSection.Visibility = _gitConflictedChanges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            GitConflictsHeader.Text = $"▾ Merge Conflicts ({_gitConflictedChanges.Count})";

            _gitStagedChanges.Clear();
            foreach (var s in status.StagedChanges) _gitStagedChanges.Add(s);
            GitStagedHeader.Text = $"▾ Staged Changes ({_gitStagedChanges.Count})";

            _gitUnstagedChanges.Clear();
            foreach (var u in status.UnstagedChanges) _gitUnstagedChanges.Add(u);
            foreach (var q in status.UntrackedFiles) _gitUnstagedChanges.Add(q);
            GitUnstagedHeader.Text = $"▾ Changes ({_gitUnstagedChanges.Count})";

            GitCommitBtn.Content = _gitStagedChanges.Count > 0 ? $"Commit Staged ({_gitStagedChanges.Count})" : "Commit All";

            if (refreshBranchesAndHistory)
            {
                await RefreshGitBranchesHistoryStashAsync(status.RepoRoot);
            }

            await UpdateActiveEditorPrCommentBadgeAsync();
            }
            finally
            {
                _isRefreshingGitStatus = false;
            }
        }

        private async Task RefreshGitBranchesHistoryStashAsync(string repoRoot)
        {
            var branches = await _gitCli.GetBranchesAsync(repoRoot);
            _gitBranches.Clear();
            foreach (var b in branches) _gitBranches.Add(b);

            _isSuppressingGitBranchDropdown = true;
            GitBranchDropdown.Items.Clear();
            int selectedIdx = -1;
            int idx = 0;
            foreach (var b in branches.Where(x => !x.IsRemote))
            {
                GitBranchDropdown.Items.Add(b.Name);
                if (b.IsCurrent) selectedIdx = idx;
                idx++;
            }
            if (selectedIdx >= 0) GitBranchDropdown.SelectedIndex = selectedIdx;
            _isSuppressingGitBranchDropdown = false;

            var log = await _gitCli.GetLogAsync(repoRoot, maxCount: 40);
            _gitHistoryCommits.Clear();
            foreach (var c in log) _gitHistoryCommits.Add(c);

            var stashes = await _gitCli.GetStashesAsync(repoRoot);
            _gitStashes.Clear();
            foreach (var st in stashes) _gitStashes.Add(st);
        }

        private void HideAllGitTabPanels()
        {
            GitChangesTabPanel.Visibility = Visibility.Collapsed;
            GitBranchesTabPanel.Visibility = Visibility.Collapsed;
            GitPrsTabPanel.Visibility = Visibility.Collapsed;
            GitHistoryTabPanel.Visibility = Visibility.Collapsed;
            GitStashTabPanel.Visibility = Visibility.Collapsed;
        }

        private void ShowActiveGitTabPanel()
        {
            GitChangesTabPanel.Visibility = _activeGitDrawerTab == "changes" ? Visibility.Visible : Visibility.Collapsed;
            GitBranchesTabPanel.Visibility = _activeGitDrawerTab == "branches" ? Visibility.Visible : Visibility.Collapsed;
            GitPrsTabPanel.Visibility = _activeGitDrawerTab == "prs" ? Visibility.Visible : Visibility.Collapsed;
            GitHistoryTabPanel.Visibility = _activeGitDrawerTab == "history" ? Visibility.Visible : Visibility.Collapsed;
            GitStashTabPanel.Visibility = _activeGitDrawerTab == "stash" ? Visibility.Visible : Visibility.Collapsed;

            HighlightGitDrawerTab(GitTabChangesBtn, _activeGitDrawerTab == "changes");
            HighlightGitDrawerTab(GitTabBranchesBtn, _activeGitDrawerTab == "branches");
            HighlightGitDrawerTab(GitTabPrsBtn, _activeGitDrawerTab == "prs");
            HighlightGitDrawerTab(GitTabHistoryBtn, _activeGitDrawerTab == "history");
            HighlightGitDrawerTab(GitTabStashBtn, _activeGitDrawerTab == "stash");
        }

        private static void HighlightGitDrawerTab(Button btn, bool active)
        {
            btn.Background = active
                ? new SolidColorBrush(ColorHelper.FromArgb(255, 0, 122, 204))
                : new SolidColorBrush(Colors.Transparent);
            btn.Foreground = active
                ? new SolidColorBrush(Colors.White)
                : new SolidColorBrush(ColorHelper.FromArgb(255, 204, 204, 204));
        }

        private async void GitDrawerTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tab)
            {
                _activeGitDrawerTab = tab;
                if (_gitStatus.IsGitRepo) ShowActiveGitTabPanel();
                if (tab == "prs") await RefreshPullRequestsAsync();
            }
        }

        // === GIT AUTO-INSTALL ===

        private async void GitCheckInstall_Click(object sender, RoutedEventArgs e)
        {
            var (installed, version) = await _gitCli.CheckGitInstalledAsync();
            if (installed)
            {
                TriggerNotification($"Git is installed: {version}", InfoBarSeverity.Success);
                return;
            }
            SetGitDrawerOpen(true, saveSession: true);
            await PromptAndInstallGitAsync();
        }

        private async void GitAutoInstall_Click(object sender, RoutedEventArgs e)
        {
            await PromptAndInstallGitAsync();
        }

        private async Task PromptAndInstallGitAsync()
        {
            GitAutoInstallBtn.IsEnabled = false;
            var progress = new Progress<string>(msg =>
            {
                DispatcherQueue.TryEnqueue(() => GitInstallStatusText.Text = msg);
            });

            var (success, message) = await _gitCli.InstallGitAsync(progress);
            GitAutoInstallBtn.IsEnabled = true;
            GitInstallStatusText.Text = message;
            TriggerNotification(message, success ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            if (success)
            {
                await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
            }
        }

        // === STAGING, COMMIT, UNDO, SYNC ===

        private async void GitStageFile_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitFileChange file) return;
            var res = await _gitCli.StageFileAsync(_gitStatus.RepoRoot, file.RelativePath);
            if (!res.Success) TriggerNotification(res.ErrorMessage, InfoBarSeverity.Error);
            await RefreshGitStatusAsync();
        }

        private async void GitStageAll_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var res = await _gitCli.StageAllAsync(_gitStatus.RepoRoot);
            if (!res.Success) TriggerNotification(res.ErrorMessage, InfoBarSeverity.Error);
            await RefreshGitStatusAsync();
        }

        private async void GitUnstageFile_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitFileChange file) return;
            var res = await _gitCli.UnstageFileAsync(_gitStatus.RepoRoot, file.RelativePath);
            if (!res.Success) TriggerNotification(res.ErrorMessage, InfoBarSeverity.Error);
            await RefreshGitStatusAsync();
        }

        private async void GitUnstageAll_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var res = await _gitCli.UnstageAllAsync(_gitStatus.RepoRoot);
            if (!res.Success) TriggerNotification(res.ErrorMessage, InfoBarSeverity.Error);
            await RefreshGitStatusAsync();
        }

        private async void GitDiscardFile_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitFileChange file) return;
            var dialog = new ContentDialog
            {
                Title = "Discard Changes",
                Content = $"Discard all local changes to '{file.RelativePath}'? This cannot be undone.",
                PrimaryButtonText = "Discard",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var res = await _gitCli.DiscardFileAsync(_gitStatus.RepoRoot, file);
            if (!res.Success) TriggerNotification(res.ErrorMessage, InfoBarSeverity.Error);
            else TriggerNotification($"Discarded changes in {file.FileName}.", InfoBarSeverity.Informational);
            await RefreshGitStatusAsync();
        }

        private async void GitCommit_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var msg = GitCommitMessageBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(msg))
            {
                TriggerNotification("Please enter a commit message.", InfoBarSeverity.Warning);
                return;
            }

            if (_gitStagedChanges.Count == 0 && !GitAmendCheckBox.IsChecked.GetValueOrDefault())
            {
                var stageRes = await _gitCli.StageAllAsync(_gitStatus.RepoRoot);
                if (!stageRes.Success)
                {
                    TriggerNotification(stageRes.ErrorMessage, InfoBarSeverity.Error);
                    return;
                }
            }

            var res = await _gitCli.CommitAsync(_gitStatus.RepoRoot, msg, amend: GitAmendCheckBox.IsChecked.GetValueOrDefault());
            if (!res.Success)
            {
                TriggerNotification($"Commit failed: {res.ErrorMessage}", InfoBarSeverity.Error);
                return;
            }

            GitCommitMessageBox.Text = string.Empty;
            GitAmendCheckBox.IsChecked = false;
            TriggerNotification("Commit created successfully.", InfoBarSeverity.Success);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitUndoLastCommit_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var res = await _gitCli.UndoLastCommitAsync(_gitStatus.RepoRoot);
            TriggerNotification(res.Success ? "Undid last commit (changes kept staged)." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitFetch_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            TriggerNotification("Fetching from remotes...", InfoBarSeverity.Informational);
            var res = await _gitCli.FetchAsync(_gitStatus.RepoRoot);
            TriggerNotification(res.Success ? "Fetch completed." : $"Fetch failed: {res.ErrorMessage}",
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitPull_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            TriggerNotification("Pulling latest changes...", InfoBarSeverity.Informational);
            var res = await _gitCli.PullAsync(_gitStatus.RepoRoot);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
            if (_gitConflictedChanges.Count > 0)
            {
                TriggerNotification($"Pull resulted in {_gitConflictedChanges.Count} merge conflict(s). Click a conflicted file to resolve.", InfoBarSeverity.Warning);
            }
            else
            {
                TriggerNotification(res.Success ? "Pull completed." : $"Pull failed: {res.ErrorMessage}",
                    res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            }
        }

        private async void GitPush_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            TriggerNotification("Pushing commits...", InfoBarSeverity.Informational);
            var res = await _gitCli.PushAsync(_gitStatus.RepoRoot, _gitStatus.CurrentBranch);
            TriggerNotification(res.Success ? "Push completed." : $"Push failed: {res.ErrorMessage}",
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        // === BRANCHES, MERGE, STASH, REMOTES, INIT, CLONE ===

        private async void GitBranchDropdown_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSuppressingGitBranchDropdown || _gitStatus.RepoRoot == null) return;
            if (GitBranchDropdown.SelectedItem is not string targetBranch) return;
            if (string.Equals(targetBranch, _gitStatus.CurrentBranch, StringComparison.Ordinal)) return;

            var res = await _gitCli.SwitchBranchAsync(_gitStatus.RepoRoot, targetBranch);
            TriggerNotification(res.Success ? $"Switched to branch '{targetBranch}'." : $"Switch failed: {res.ErrorMessage}",
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitNewBranch_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var box = new TextBox { PlaceholderText = "feature/my-new-branch" };
            var dlg = new ContentDialog
            {
                Title = "Create New Branch",
                Content = box,
                PrimaryButtonText = "Create & Switch",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            var name = box.Text.Trim();
            if (string.IsNullOrWhiteSpace(name)) return;

            var res = await _gitCli.CreateBranchAsync(_gitStatus.RepoRoot, name);
            TriggerNotification(res.Success ? $"Created and switched to '{name}'." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitCheckoutBranchItem_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitBranchInfo branch) return;
            var res = await _gitCli.SwitchBranchAsync(_gitStatus.RepoRoot, branch.Name, branch.IsRemote);
            TriggerNotification(res.Success ? $"Checked out '{branch.Name}'." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitMergeBranchItem_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitBranchInfo branch) return;
            await ExecuteBranchMergeAsync(branch.Name);
        }

        private async void GitMergeBranchDialog_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || _gitBranches.Count == 0) return;
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = _gitBranches.Where(b => !b.IsCurrent).Select(b => b.Name).ToList()
            };
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;

            var dlg = new ContentDialog
            {
                Title = $"Merge into '{_gitStatus.CurrentBranch}'",
                Content = combo,
                PrimaryButtonText = "Merge",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary || combo.SelectedItem is not string src) return;
            await ExecuteBranchMergeAsync(src);
        }

        private async Task ExecuteBranchMergeAsync(string sourceBranch)
        {
            if (_gitStatus.RepoRoot == null) return;
            var res = await _gitCli.MergeBranchAsync(_gitStatus.RepoRoot, sourceBranch);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
            if (_gitConflictedChanges.Count > 0)
            {
                _activeGitDrawerTab = "changes";
                ShowActiveGitTabPanel();
                TriggerNotification($"Merge had {_gitConflictedChanges.Count} conflict(s). Click a conflicted file to open the Conflict Resolver.", InfoBarSeverity.Warning);
            }
            else
            {
                TriggerNotification(res.Success ? $"Merged '{sourceBranch}' into '{_gitStatus.CurrentBranch}'." : res.ErrorMessage,
                    res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            }
        }

        private async void GitAbortMerge_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var res = await _gitCli.AbortMergeAsync(_gitStatus.RepoRoot);
            TriggerNotification(res.Success ? "Merge aborted." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Informational : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitDeleteBranchItem_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitBranchInfo branch) return;
            if (branch.IsCurrent || branch.IsRemote)
            {
                TriggerNotification("Only non-current local branches can be deleted here.", InfoBarSeverity.Warning);
                return;
            }
            var res = await _gitCli.DeleteBranchAsync(_gitStatus.RepoRoot, branch.Name);
            TriggerNotification(res.Success ? $"Deleted branch '{branch.Name}'." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitStashPush_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var res = await _gitCli.StashPushAsync(_gitStatus.RepoRoot, GitStashMessageBox.Text.Trim());
            if (res.Success) GitStashMessageBox.Text = string.Empty;
            TriggerNotification(res.Success ? "Changes stashed." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitStashPop_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitStashInfo stash) return;
            var res = await _gitCli.StashPopAsync(_gitStatus.RepoRoot, stash.RefName);
            TriggerNotification(res.Success ? $"Popped {stash.RefName}." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitStashApply_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitStashInfo stash) return;
            var res = await _gitCli.StashApplyAsync(_gitStatus.RepoRoot, stash.RefName);
            TriggerNotification(res.Success ? $"Applied {stash.RefName}." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitStashDrop_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || sender is not Button btn || btn.Tag is not GitStashInfo stash) return;
            var res = await _gitCli.StashDropAsync(_gitStatus.RepoRoot, stash.RefName);
            TriggerNotification(res.Success ? $"Dropped {stash.RefName}." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Informational : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitManageRemotes_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null) return;
            var remotes = await _gitCli.GetRemotesAsync(_gitStatus.RepoRoot);
            var summary = remotes.Count == 0
                ? "No remotes configured."
                : string.Join("\n", remotes.Select(r => $"{r.Name}: {r.FetchUrl}"));

            var nameBox = new TextBox { PlaceholderText = "Remote name (e.g. origin)", Text = remotes.Count == 0 ? "origin" : "" };
            var urlBox = new TextBox { PlaceholderText = "https://github.com/org/repo.git or https://dev.azure.com/org/proj/_git/repo" };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            panel.Children.Add(nameBox);
            panel.Children.Add(urlBox);

            var dlg = new ContentDialog
            {
                Title = "Git Remotes",
                Content = panel,
                PrimaryButtonText = "Add Remote",
                CloseButtonText = "Close",
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(urlBox.Text)) return;

            var res = await _gitCli.AddRemoteAsync(_gitStatus.RepoRoot, nameBox.Text.Trim(), urlBox.Text.Trim());
            TriggerNotification(res.Success ? "Remote added." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitInitRepo_Click(object sender, RoutedEventArgs e)
        {
            var folder = ResolveGitWorkingFolder();
            if (string.IsNullOrWhiteSpace(folder))
            {
                TriggerNotification("Please open a folder first before initializing a Git repository.", InfoBarSeverity.Warning);
                return;
            }
            var res = await _gitCli.InitRepoAsync(folder);
            TriggerNotification(res.Success ? $"Initialized Git repository in {folder}." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void GitCloneRepo_Click(object sender, RoutedEventArgs e)
        {
            var urlBox = new TextBox { PlaceholderText = "https://github.com/owner/repo.git or Azure DevOps URL" };
            var folderBox = new TextBox { PlaceholderText = "Destination folder path (e.g. C:\\Dev\\MyRepo)" };
            var pickBtn = new Button { Content = "Browse Folder..." };
            pickBtn.Click += async (_, _) =>
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add("*");
                InitializePickerWithWindow(picker);
                var folder = await picker.PickSingleFolderAsync();
                if (folder != null) folderBox.Text = folder.Path;
            };

            var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
            panel.Children.Add(new TextBlock { Text = "Repository URL:" });
            panel.Children.Add(urlBox);
            panel.Children.Add(new TextBlock { Text = "Clone into folder:" });
            panel.Children.Add(folderBox);
            panel.Children.Add(pickBtn);

            var dlg = new ContentDialog
            {
                Title = "Clone Git Repository",
                Content = panel,
                PrimaryButtonText = "Clone",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            var url = urlBox.Text.Trim();
            var target = folderBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(target)) return;

            TriggerNotification($"Cloning {url}...", InfoBarSeverity.Informational);
            var res = await _gitCli.CloneRepoAsync(url, target);
            if (!res.Success)
            {
                TriggerNotification($"Clone failed: {res.ErrorMessage}", InfoBarSeverity.Error);
                return;
            }

            LoadFolderIntoSidebar(target, setAsRoot: true);
            SetGitDrawerOpen(true, saveSession: true);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
            TriggerNotification("Repository cloned and opened!", InfoBarSeverity.Success);
        }

        // === CLICK FILE IN CHANGES / CONFLICTS / HISTORY ===

        private async void GitChangedFile_Click(object sender, ItemClickEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || e.ClickedItem is not GitFileChange file) return;

            var baseContent = file.StatusCode == "?"
                ? string.Empty
                : await _gitCli.GetFileContentAtRefAsync(_gitStatus.RepoRoot, "HEAD", file.RelativePath);
            var headContent = File.Exists(file.FullPath)
                ? await File.ReadAllTextAsync(file.FullPath)
                : string.Empty;

            await OpenLocalDiffInReviewWorkspaceAsync(file.RelativePath, "HEAD", file.IsStaged ? "Staged" : "Working Tree", baseContent, headContent, file.IsMarkdown);
        }

        private async void GitConflictedFile_Click(object sender, ItemClickEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || e.ClickedItem is not GitFileChange file) return;
            if (!File.Exists(file.FullPath)) return;

            var content = await File.ReadAllTextAsync(file.FullPath);
            await EnsureGitReviewWebViewReadyAsync();
            _activePr = null;
            PrLeftMetaColumn.Width = new GridLength(0);
            PrBranchHeaderBar.Visibility = Visibility.Collapsed;
            PrWorkspaceTabTitle.Text = $"Resolve Conflicts — {file.FileName}";
            PrStateBadgeBorder.Visibility = Visibility.Collapsed;
            PrOpenInBrowserBtn.Visibility = Visibility.Collapsed;
            PrCheckoutBranchBtn.Visibility = Visibility.Collapsed;
            SetActiveSection("git-review");

            PostToGitReviewWebView(new
            {
                action = "loadConflict",
                filePath = file.RelativePath,
                content,
                isMarkdown = file.IsMarkdown
            });
        }

        private async void GitHistoryCommit_Click(object sender, ItemClickEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || e.ClickedItem is not GitCommitInfo commit) return;
            var files = await _gitCli.GetCommitFilesAsync(_gitStatus.RepoRoot, commit.Hash);
            if (files.Count == 0) return;

            var first = files[0];
            var baseContent = await _gitCli.GetFileContentAtRefAsync(_gitStatus.RepoRoot, $"{commit.Hash}~1", first.Path);
            var headContent = await _gitCli.GetFileContentAtRefAsync(_gitStatus.RepoRoot, commit.Hash, first.Path);
            await OpenLocalDiffInReviewWorkspaceAsync(first.Path, $"{commit.ShortHash}~1", commit.ShortHash, baseContent, headContent, first.IsMarkdown);
        }
    }
}
