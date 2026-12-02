using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MarkdownPro.Models;
using MarkdownPro.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MarkdownPro
{
    public sealed partial class MainWindow
    {
        private readonly ObservableCollection<PullRequestInfo> _pullRequests = new();
        private readonly ObservableCollection<PullRequestFileChange> _prChangedFiles = new();
        private readonly ObservableCollection<GitCommitInfo> _prCommits = new();
        private readonly ObservableCollection<PullRequestCheck> _prChecks = new();

        private bool _isGitReviewWebViewReady;
        private Task? _gitReviewWebViewInitTask;
        private bool _isPostingReviewAction;
        private bool _isSuppressingPrBranchChange;
        private PullRequestInfo? _activePr;
        private List<PullRequestCommentThread> _activePrThreads = new();
        private string? _activeReviewFilePath;

        private IGitProviderService? GetActiveProvider() => _gitStatus.Remote.Provider switch
        {
            GitProviderType.GitHub => _gitHubProvider,
            GitProviderType.AzureDevOps => _azureDevOpsProvider,
            _ => null
        };

        private async Task<(string? Token, string Username)> ResolveProviderCredentialsAsync(bool allowGcmFallback = true)
        {
            var provider = _gitStatus.Remote.Provider;
            if (provider == GitProviderType.None) return (null, string.Empty);

            var scope = provider == GitProviderType.AzureDevOps ? _gitStatus.Remote.OwnerOrOrg : null;
            var stored = CredentialStoreService.GetToken(provider, scope);
            if (stored != null && !string.IsNullOrWhiteSpace(stored.Token))
            {
                return (stored.Token, stored.Username);
            }

            if (allowGcmFallback && !string.IsNullOrWhiteSpace(_gitStatus.Remote.Host))
            {
                var gcm = await CredentialStoreService.TryReadFromGitCredentialManagerAsync(_gitCli, _gitStatus.Remote.Host);
                if (gcm != null && !string.IsNullOrWhiteSpace(gcm.Token))
                {
                    return (gcm.Token, gcm.Username);
                }
            }

            return (null, string.Empty);
        }

        // === ACCOUNTS & AUTH DIALOG (OAuth Device Flow + PAT for GitHub & Azure DevOps) ===

        private async void GitManageAccounts_Click(object sender, RoutedEventArgs e)
        {
            var providerCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            providerCombo.Items.Add(new ComboBoxItem { Content = "GitHub (github.com)", Tag = GitProviderType.GitHub });
            providerCombo.Items.Add(new ComboBoxItem { Content = "Azure DevOps (dev.azure.com)", Tag = GitProviderType.AzureDevOps });
            providerCombo.SelectedIndex = _gitStatus.Remote.Provider == GitProviderType.AzureDevOps ? 1 : 0;

            var orgBox = new TextBox
            {
                PlaceholderText = "Azure DevOps Organization (optional scope, e.g. myorg)",
                Text = _gitStatus.Remote.Provider == GitProviderType.AzureDevOps ? _gitStatus.Remote.OwnerOrOrg : string.Empty
            };

            var patBox = new PasswordBox { PlaceholderText = "Paste Personal Access Token (PAT)..." };
            var statusText = new TextBlock { Text = "", TextWrapping = TextWrapping.Wrap, FontSize = 12 };

            var ghCred = CredentialStoreService.GetToken(GitProviderType.GitHub);
            var adoCred = CredentialStoreService.GetToken(GitProviderType.AzureDevOps, _gitStatus.Remote.OwnerOrOrg);
            statusText.Text =
                $"GitHub: {(ghCred != null ? $"Signed in ({ghCred.Username})" : "Not connected")}\n" +
                $"Azure DevOps: {(adoCred != null ? $"Signed in ({adoCred.Username})" : "Not connected")}";

            var deviceFlowBtn = new Button { Content = "Sign in with Browser (OAuth Device Flow)" };
            var importGcmBtn = new Button { Content = "Import from Git Credential Manager" };
            var signOutBtn = new Button { Content = "Sign Out Selected" };

            CancellationTokenSource? deviceCts = null;

            GitProviderType SelectedProvider() =>
                providerCombo.SelectedItem is ComboBoxItem ci && ci.Tag is GitProviderType p ? p : GitProviderType.GitHub;

            deviceFlowBtn.Click += async (_, _) =>
            {
                var prov = SelectedProvider();
                IGitProviderService svc = prov == GitProviderType.AzureDevOps ? _azureDevOpsProvider : _gitHubProvider;
                deviceFlowBtn.IsEnabled = false;
                statusText.Text = "Starting OAuth Device Flow...";
                deviceCts?.Cancel();
                deviceCts = new CancellationTokenSource();

                var start = await svc.StartDeviceFlowAsync(ct: deviceCts.Token);
                if (!start.Success)
                {
                    statusText.Text = $"Device flow failed: {start.ErrorMessage}\nYou can paste a PAT below instead.";
                    deviceFlowBtn.IsEnabled = true;
                    return;
                }

                statusText.Text = $"1. Enter code:  {start.UserCode}\n2. Opening {start.VerificationUri} in your browser...\nWaiting for authorization...";
                try { await Launcher.LaunchUriAsync(new Uri(start.VerificationUri)); } catch { }

                var (ok, token, err) = await svc.PollDeviceFlowAsync(start, ct: deviceCts.Token);
                deviceFlowBtn.IsEnabled = true;
                if (!ok)
                {
                    statusText.Text = $"Sign-in did not complete: {err}";
                    return;
                }

                var scope = prov == GitProviderType.AzureDevOps && !string.IsNullOrWhiteSpace(orgBox.Text) ? orgBox.Text.Trim() : null;
                var testRemote = new GitRemoteMetadata { Provider = prov, OwnerOrOrg = scope ?? _gitStatus.Remote.OwnerOrOrg };
                var (valid, username, _) = await svc.ValidateTokenAsync(token, testRemote);
                CredentialStoreService.SaveToken(prov, valid && !string.IsNullOrEmpty(username) ? username : "OAuthUser", token, scope);
                statusText.Text = $"✓ Connected to {prov} as {(string.IsNullOrEmpty(username) ? "OAuthUser" : username)} (stored in Windows Credential Manager).";
                _ = RefreshPullRequestsAsync();
            };

            importGcmBtn.Click += async (_, _) =>
            {
                var prov = SelectedProvider();
                var host = prov == GitProviderType.AzureDevOps ? "dev.azure.com" : "github.com";
                var gcm = await CredentialStoreService.TryReadFromGitCredentialManagerAsync(_gitCli, host);
                if (gcm == null)
                {
                    statusText.Text = $"No cached credential found in Git Credential Manager for {host}.";
                    return;
                }
                var scope = prov == GitProviderType.AzureDevOps && !string.IsNullOrWhiteSpace(orgBox.Text) ? orgBox.Text.Trim() : null;
                CredentialStoreService.SaveToken(prov, gcm.Username, gcm.Token, scope);
                statusText.Text = $"✓ Imported credential for {host} ({gcm.Username}).";
                _ = RefreshPullRequestsAsync();
            };

            signOutBtn.Click += (_, _) =>
            {
                var prov = SelectedProvider();
                var scope = prov == GitProviderType.AzureDevOps && !string.IsNullOrWhiteSpace(orgBox.Text) ? orgBox.Text.Trim() : null;
                CredentialStoreService.DeleteToken(prov, scope);
                statusText.Text = $"Removed stored {prov} credential.";
            };

            var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
            panel.Children.Add(new TextBlock { Text = "Provider:" });
            panel.Children.Add(providerCombo);
            panel.Children.Add(orgBox);
            panel.Children.Add(deviceFlowBtn);
            panel.Children.Add(new TextBlock { Text = "Or paste a Personal Access Token (PAT):", Margin = new Thickness(0, 6, 0, 0) });
            panel.Children.Add(patBox);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(importGcmBtn);
            row.Children.Add(signOutBtn);
            panel.Children.Add(row);
            panel.Children.Add(statusText);

            var dlg = new ContentDialog
            {
                Title = "GitHub & Azure DevOps Accounts",
                Content = panel,
                PrimaryButtonText = "Save PAT",
                CloseButtonText = "Done",
                XamlRoot = RootGrid.XamlRoot
            };

            var result = await dlg.ShowAsync();
            deviceCts?.Cancel();

            if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(patBox.Password))
            {
                var prov = SelectedProvider();
                var scope = prov == GitProviderType.AzureDevOps && !string.IsNullOrWhiteSpace(orgBox.Text) ? orgBox.Text.Trim() : null;
                IGitProviderService svc = prov == GitProviderType.AzureDevOps ? _azureDevOpsProvider : _gitHubProvider;
                var testRemote = new GitRemoteMetadata { Provider = prov, OwnerOrOrg = scope ?? _gitStatus.Remote.OwnerOrOrg };
                var (valid, username, err) = await svc.ValidateTokenAsync(patBox.Password.Trim(), testRemote);
                if (!valid && prov == GitProviderType.GitHub)
                {
                    TriggerNotification(err, InfoBarSeverity.Error);
                    return;
                }
                CredentialStoreService.SaveToken(prov, string.IsNullOrWhiteSpace(username) ? "PATUser" : username, patBox.Password.Trim(), scope);
                TriggerNotification($"Saved {prov} token securely in Windows Credential Manager.", InfoBarSeverity.Success);
                await RefreshPullRequestsAsync();
            }
        }

        // === PULL REQUESTS LIST & WORKSPACE ===

        private async void GitRefreshPrs_Click(object sender, RoutedEventArgs e) => await RefreshPullRequestsAsync();

        private async void GitPrFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_gitStatus.IsGitRepo) await RefreshPullRequestsAsync();
        }

        private async Task RefreshPullRequestsAsync()
        {
            var provider = GetActiveProvider();
            if (provider == null)
            {
                GitPrStatusMessage.Text = "Remote is not a recognized GitHub or Azure DevOps repository.";
                GitPrStatusMessage.Visibility = Visibility.Visible;
                GitPrListView.Visibility = Visibility.Collapsed;
                return;
            }

            var (token, _) = await ResolveProviderCredentialsAsync();
            if (string.IsNullOrWhiteSpace(token))
            {
                GitPrStatusMessage.Text = $"Sign in to {_gitStatus.Remote.ProviderDisplayName} ({_gitStatus.Remote.RepoSlug}) to view and review Pull Requests.";
                GitPrStatusMessage.Visibility = Visibility.Visible;
                GitPrListView.Visibility = Visibility.Collapsed;
                return;
            }

            var filterTag = (GitPrFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "open";
            GitPrStatusMessage.Text = $"Loading {_gitStatus.Remote.ProviderDisplayName} Pull Requests...";
            GitPrStatusMessage.Visibility = Visibility.Visible;

            var prs = await provider.ListPullRequestsAsync(_gitStatus.Remote, token, filterTag);
            _pullRequests.Clear();
            foreach (var pr in prs) _pullRequests.Add(pr);

            if (_pullRequests.Count == 0)
            {
                GitPrStatusMessage.Text = $"No {filterTag} Pull Requests found for {_gitStatus.Remote.RepoSlug}.";
                GitPrStatusMessage.Visibility = Visibility.Visible;
                GitPrListView.Visibility = Visibility.Collapsed;
            }
            else
            {
                GitPrStatusMessage.Visibility = Visibility.Collapsed;
                GitPrListView.Visibility = Visibility.Visible;
            }
        }

        private async void GitOpenNewPr_Click(object sender, RoutedEventArgs e)
        {
            if (!_gitStatus.IsGitRepo || string.IsNullOrEmpty(_gitStatus.RepoRoot))
            {
                TriggerNotification("Open a Git repository folder first.", InfoBarSeverity.Warning);
                return;
            }

            await EnsureGitReviewWebViewReadyAsync();
            _activePr = null;
            _activePrThreads.Clear();

            PrLeftMetaColumn.Width = new GridLength(280);
            PrBranchHeaderBar.Visibility = Visibility.Visible;
            PrCreatePanel.Visibility = Visibility.Visible;
            PrExistingPanel.Visibility = Visibility.Collapsed;
            PrChecksSection.Visibility = Visibility.Collapsed;
            PrStateBadgeBorder.Visibility = Visibility.Collapsed;
            PrOpenInBrowserBtn.Visibility = Visibility.Collapsed;
            PrCheckoutBranchBtn.Visibility = Visibility.Collapsed;
            PrWorkspaceTabTitle.Text = "New Pull Request";
            PrProviderBadgeText.Text = _gitStatus.Remote.Provider != GitProviderType.None
                ? $"{_gitStatus.Remote.ProviderDisplayName}: {_gitStatus.Remote.RepoSlug}"
                : "Local diff preview";

            // Ensure branch list is fresh
            await RefreshGitBranchesHistoryStashAsync(_gitStatus.RepoRoot);

            // Populate Visual Studio Merge into / From branch combos
            _isSuppressingPrBranchChange = true;
            PrSwapBranchesBtn.Visibility = Visibility.Visible;
            PrTargetBranchCombo.Items.Clear();
            PrSourceBranchCombo.Items.Clear();
            var branchNames = _gitBranches.Select(b => b.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var b in branchNames)
            {
                PrTargetBranchCombo.Items.Add(b);
                PrSourceBranchCombo.Items.Add(b);
            }

            var defaultSource = branchNames.FirstOrDefault(b => b.Equals(_gitStatus.CurrentBranch, StringComparison.OrdinalIgnoreCase))
                                ?? branchNames.FirstOrDefault();

            string[] preferredTargets = { "origin/main", "origin/master", "origin/wikiMaster", "origin/develop", "main", "master", "wikiMaster", "develop" };
            var defaultTarget = preferredTargets
                .Select(p => branchNames.FirstOrDefault(b => b.Equals(p, StringComparison.OrdinalIgnoreCase) && !b.Equals(defaultSource, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(b => b != null)
                ?? branchNames.FirstOrDefault(b => !b.Equals(defaultSource, StringComparison.OrdinalIgnoreCase))
                ?? defaultSource;

            if (defaultTarget != null) PrTargetBranchCombo.SelectedItem = defaultTarget;
            if (defaultSource != null) PrSourceBranchCombo.SelectedItem = defaultSource;
            _isSuppressingPrBranchChange = false;

            PrTitleTextBox.Text = string.Empty;
            PrDescriptionTextBox.Text = string.Empty;
            PrDraftCheckBox.IsChecked = false;

            SetActiveSection("git-review");
            await LoadNewPrComparisonAsync();
        }

        private async void PrSwapBranches_Click(object sender, RoutedEventArgs e)
        {
            if (_activePr != null) return;
            var target = PrTargetBranchCombo.SelectedItem;
            var source = PrSourceBranchCombo.SelectedItem;
            _isSuppressingPrBranchChange = true;
            PrTargetBranchCombo.SelectedItem = source;
            PrSourceBranchCombo.SelectedItem = target;
            _isSuppressingPrBranchChange = false;
            await LoadNewPrComparisonAsync();
        }

        private async void PrBranchSelection_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_isSuppressingPrBranchChange || _activePr != null) return;
            await LoadNewPrComparisonAsync();
        }

        private async Task LoadNewPrComparisonAsync()
        {
            if (_gitStatus.RepoRoot == null) return;
            var target = PrTargetBranchCombo.SelectedItem as string;
            var source = PrSourceBranchCombo.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(source)) return;

            var files = await _gitCli.GetRangeDiffFilesAsync(_gitStatus.RepoRoot, target, source);
            var commits = await _gitCli.GetLogAsync(_gitStatus.RepoRoot, 50, $"{target}..{source}");

            _prChangedFiles.Clear();
            foreach (var f in files) _prChangedFiles.Add(f);
            PrChangesHeaderText.Text = $"▾ Changes ({_prChangedFiles.Count})";

            _prCommits.Clear();
            foreach (var c in commits) _prCommits.Add(c);
            PrCommitsHeaderText.Text = $"▾ Commits ({_prCommits.Count})";

            if (_prChangedFiles.Count > 0)
            {
                PrChangedFilesListView.SelectedIndex = 0;
            }
            else
            {
                PostToGitReviewWebView(new { action = "clear" });
            }
        }

        private async void PrCreateSubmit_Click(object sender, RoutedEventArgs e)
        {
            var provider = GetActiveProvider();
            if (provider == null)
            {
                TriggerNotification("Configure a GitHub or Azure DevOps remote to create a Pull Request.", InfoBarSeverity.Warning);
                return;
            }

            var (token, _) = await ResolveProviderCredentialsAsync();
            if (string.IsNullOrWhiteSpace(token))
            {
                TriggerNotification($"Please sign in to {_gitStatus.Remote.ProviderDisplayName} first.", InfoBarSeverity.Warning);
                GitManageAccounts_Click(sender, e);
                return;
            }

            var title = PrTitleTextBox.Text.Trim();
            var target = PrTargetBranchCombo.SelectedItem as string ?? string.Empty;
            var source = PrSourceBranchCombo.SelectedItem as string ?? string.Empty;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(source))
            {
                TriggerNotification("Title, source branch, and target branch are required.", InfoBarSeverity.Warning);
                return;
            }

            PrCreateSubmitBtn.IsEnabled = false;
            var reviewers = PrReviewersTextBox.Text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var (ok, pr, err) = await provider.CreatePullRequestAsync(_gitStatus.Remote, token, new CreatePullRequestRequest
            {
                Title = title,
                Description = PrDescriptionTextBox.Text,
                SourceBranch = source,
                TargetBranch = target,
                IsDraft = PrDraftCheckBox.IsChecked.GetValueOrDefault(),
                ReviewerLogins = reviewers
            });
            PrCreateSubmitBtn.IsEnabled = true;

            if (!ok || pr == null)
            {
                TriggerNotification(err, InfoBarSeverity.Error);
                return;
            }

            TriggerNotification($"Pull Request #{pr.Number} created!", InfoBarSeverity.Success);
            await RefreshPullRequestsAsync();
            await OpenExistingPullRequestAsync(pr);
        }

        private async void GitPrListItem_Click(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is PullRequestInfo pr)
            {
                await OpenExistingPullRequestAsync(pr);
            }
        }

        private async Task OpenExistingPullRequestAsync(PullRequestInfo pr)
        {
            var provider = GetActiveProvider();
            if (provider == null) return;
            var (token, currentUser) = await ResolveProviderCredentialsAsync();
            if (string.IsNullOrWhiteSpace(token)) return;

            await EnsureGitReviewWebViewReadyAsync();
            _activePr = await provider.GetPullRequestAsync(_gitStatus.Remote, token, pr.Number) ?? pr;

            PrLeftMetaColumn.Width = new GridLength(280);
            PrBranchHeaderBar.Visibility = Visibility.Visible;
            PrCreatePanel.Visibility = Visibility.Collapsed;
            PrExistingPanel.Visibility = Visibility.Visible;
            PrChecksSection.Visibility = Visibility.Visible;
            PrStateBadgeBorder.Visibility = Visibility.Visible;
            PrOpenInBrowserBtn.Visibility = Visibility.Visible;
            PrCheckoutBranchBtn.Visibility = Visibility.Visible;

            PrWorkspaceTabTitle.Text = $"PR #{_activePr.Number} — {_activePr.Title}";
            PrStateBadgeText.Text = _activePr.StateBadge;
            PrDetailTitleText.Text = _activePr.Title;
            PrDetailMetaText.Text = $"By {_activePr.Author} · {_activePr.BranchSummary} · {_activePr.CreatedRelative}";
            PrDetailDescText.Text = string.IsNullOrWhiteSpace(_activePr.Description) ? "(No description)" : _activePr.Description;

            _isSuppressingPrBranchChange = true;
            PrSwapBranchesBtn.Visibility = Visibility.Collapsed;
            PrTargetBranchCombo.Items.Clear();
            PrSourceBranchCombo.Items.Clear();
            PrTargetBranchCombo.Items.Add(_activePr.TargetBranch);
            PrSourceBranchCombo.Items.Add(_activePr.SourceBranch);
            PrTargetBranchCombo.SelectedIndex = 0;
            PrSourceBranchCombo.SelectedIndex = 0;
            _isSuppressingPrBranchChange = false;
            PrProviderBadgeText.Text = $"{_gitStatus.Remote.ProviderDisplayName} · #{_activePr.Number}";

            SetActiveSection("git-review");

            // Load PR files, commits, checks, and inline comment threads in parallel
            var filesTask = provider.GetPullRequestFilesAsync(_gitStatus.Remote, token, _activePr.Number);
            var commitsTask = provider.GetPullRequestCommitsAsync(_gitStatus.Remote, token, _activePr.Number);
            var checksTask = provider.GetPullRequestChecksAsync(_gitStatus.Remote, token, _activePr);
            var threadsTask = provider.GetPullRequestThreadsAsync(_gitStatus.Remote, token, _activePr.Number, currentUser);

            await Task.WhenAll(filesTask, commitsTask, checksTask, threadsTask);

            var prFiles = filesTask.Result;
            var prCommits = commitsTask.Result;

            // Fallback to local git diff/log if remote API returned 0 files or commits
            if (!string.IsNullOrEmpty(_gitStatus.RepoRoot) && (prFiles.Count == 0 || prCommits.Count == 0))
            {
                var baseRef = await ResolveExistingGitRefAsync(_gitStatus.RepoRoot, _activePr.TargetCommit, $"origin/{_activePr.TargetBranch}", _activePr.TargetBranch);
                var headRef = await ResolveExistingGitRefAsync(_gitStatus.RepoRoot, _activePr.SourceCommit, $"origin/{_activePr.SourceBranch}", _activePr.SourceBranch);

                if (string.IsNullOrEmpty(baseRef) || string.IsNullOrEmpty(headRef))
                {
                    await _gitCli.FetchAsync(_gitStatus.RepoRoot);
                    baseRef = await ResolveExistingGitRefAsync(_gitStatus.RepoRoot, _activePr.TargetCommit, $"origin/{_activePr.TargetBranch}", _activePr.TargetBranch);
                    headRef = await ResolveExistingGitRefAsync(_gitStatus.RepoRoot, _activePr.SourceCommit, $"origin/{_activePr.SourceBranch}", _activePr.SourceBranch);
                }

                if (!string.IsNullOrEmpty(baseRef) && !string.IsNullOrEmpty(headRef))
                {
                    if (prFiles.Count == 0)
                        prFiles = await _gitCli.GetRangeDiffFilesAsync(_gitStatus.RepoRoot, baseRef, headRef);
                    if (prCommits.Count == 0)
                        prCommits = await _gitCli.GetLogAsync(_gitStatus.RepoRoot, 50, $"{baseRef}..{headRef}");
                }
            }

            _activePrThreads = threadsTask.Result;

            _prChecks.Clear();
            foreach (var ch in checksTask.Result) _prChecks.Add(ch);
            PrChecksHeaderText.Text = $"▾ Checks & Statuses ({_prChecks.Count})";

            _prChangedFiles.Clear();
            foreach (var f in prFiles) _prChangedFiles.Add(f);
            PrChangesHeaderText.Text = $"▾ Changes ({_prChangedFiles.Count})";

            _prCommits.Clear();
            foreach (var c in prCommits) _prCommits.Add(c);
            PrCommitsHeaderText.Text = $"▾ Commits ({_prCommits.Count})";

            if (_prChangedFiles.Count > 0)
            {
                PrChangedFilesListView.SelectedIndex = 0;
            }
            else
            {
                PostToGitReviewWebView(new { action = "clear" });
            }

            await UpdateActiveEditorPrCommentBadgeAsync();
        }

        private async Task<string?> ResolveExistingGitRefAsync(string repoRoot, params string?[] candidates)
        {
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                var check = await _gitCli.RunGitAsync(repoRoot, new[] { "rev-parse", "--verify", "--quiet", candidate }, timeoutMs: 5000);
                if (check.Success) return candidate;
            }
            return null;
        }

        private async void PrChangedFilesListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PrChangedFilesListView.SelectedItem is not PullRequestFileChange file || _gitStatus.RepoRoot == null) return;
            _activeReviewFilePath = file.Path;

            string baseRef, headRef, baseLabel, headLabel;
            if (_activePr != null)
            {
                baseRef = await ResolveExistingGitRefAsync(_gitStatus.RepoRoot, _activePr.TargetCommit, $"origin/{_activePr.TargetBranch}", _activePr.TargetBranch)
                          ?? $"origin/{_activePr.TargetBranch}";
                headRef = await ResolveExistingGitRefAsync(_gitStatus.RepoRoot, _activePr.SourceCommit, $"origin/{_activePr.SourceBranch}", _activePr.SourceBranch)
                          ?? $"origin/{_activePr.SourceBranch}";
                baseLabel = baseRef.Length > 8 && !baseRef.Contains('/') ? baseRef[..8] : _activePr.TargetBranch;
                headLabel = headRef.Length > 8 && !headRef.Contains('/') ? headRef[..8] : _activePr.SourceBranch;
            }
            else
            {
                baseRef = PrTargetBranchCombo.SelectedItem as string ?? "HEAD";
                headRef = PrSourceBranchCombo.SelectedItem as string ?? "HEAD";
                baseLabel = string.IsNullOrEmpty(file.BaseCommitShort) ? baseRef : file.BaseCommitShort;
                headLabel = string.IsNullOrEmpty(file.HeadCommitShort) ? headRef : file.HeadCommitShort;
            }

            var baseContent = file.Status == "A" ? string.Empty : await _gitCli.GetFileContentAtRefAsync(_gitStatus.RepoRoot, baseRef, file.Path);
            var headContent = file.Status == "D" ? string.Empty : await _gitCli.GetFileContentAtRefAsync(_gitStatus.RepoRoot, headRef, file.Path);

            // Fallback to working tree if head ref isn't fetched yet
            if (string.IsNullOrEmpty(headContent) && file.Status != "D")
            {
                var localPath = Path.Combine(_gitStatus.RepoRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(localPath)) headContent = await File.ReadAllTextAsync(localPath);
            }

            await EnsureGitReviewWebViewReadyAsync();
            PostToGitReviewWebView(new
            {
                action = "loadDiff",
                filePath = file.Path,
                baseLabel,
                headLabel,
                baseContent,
                headContent,
                isMarkdown = file.IsMarkdown,
                canComment = _activePr != null,
                threads = _activePrThreads
            });
        }

        private async Task OpenLocalDiffInReviewWorkspaceAsync(string filePath, string baseLabel, string headLabel, string baseContent, string headContent, bool isMarkdown)
        {
            await EnsureGitReviewWebViewReadyAsync();
            _activePr = null;
            _activeReviewFilePath = filePath;
            PrLeftMetaColumn.Width = new GridLength(0);
            PrBranchHeaderBar.Visibility = Visibility.Collapsed;
            PrStateBadgeBorder.Visibility = Visibility.Collapsed;
            PrOpenInBrowserBtn.Visibility = Visibility.Collapsed;
            PrCheckoutBranchBtn.Visibility = Visibility.Collapsed;
            PrWorkspaceTabTitle.Text = $"Diff — {Path.GetFileName(filePath)}";
            SetActiveSection("git-review");

            PostToGitReviewWebView(new
            {
                action = "loadDiff",
                filePath,
                baseLabel,
                headLabel,
                baseContent,
                headContent,
                isMarkdown,
                canComment = false,
                threads = Array.Empty<PullRequestCommentThread>()
            });
        }

        private async void PrSubmitVote_Click(object sender, RoutedEventArgs e)
        {
            var provider = GetActiveProvider();
            if (provider == null || _activePr == null) return;
            var (token, _) = await ResolveProviderCredentialsAsync();
            if (string.IsNullOrWhiteSpace(token)) return;

            var action = (PrVoteActionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "approve";
            var (ok, err) = await provider.SubmitReviewAsync(_gitStatus.Remote, token, _activePr.Number, action, string.Empty);
            TriggerNotification(ok ? $"Submitted review ({action}) on PR #{_activePr.Number}." : err,
                ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        }

        private async void PrMerge_Click(object sender, RoutedEventArgs e)
        {
            var provider = GetActiveProvider();
            if (provider == null || _activePr == null) return;
            var (token, _) = await ResolveProviderCredentialsAsync();
            if (string.IsNullOrWhiteSpace(token)) return;

            var strategy = (PrMergeStrategyCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "merge";
            var deleteBranch = PrDeleteSourceBranchCheck.IsChecked.GetValueOrDefault();

            var dlg = new ContentDialog
            {
                Title = $"Merge PR #{_activePr.Number}?",
                Content = $"Complete Pull Request '{_activePr.Title}' using '{strategy}' strategy?",
                PrimaryButtonText = "Complete Merge",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

            var (ok, err) = await provider.MergePullRequestAsync(_gitStatus.Remote, token, _activePr, strategy, deleteBranch, $"Merge PR #{_activePr.Number}: {_activePr.Title}");
            TriggerNotification(ok ? $"PR #{_activePr.Number} merged successfully!" : $"Merge failed: {err}",
                ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            if (ok)
            {
                await RefreshPullRequestsAsync();
                await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
            }
        }

        private async void PrCheckoutBranch_Click(object sender, RoutedEventArgs e)
        {
            if (_gitStatus.RepoRoot == null || _activePr == null) return;
            await _gitCli.FetchAsync(_gitStatus.RepoRoot);
            var res = await _gitCli.SwitchBranchAsync(_gitStatus.RepoRoot, $"origin/{_activePr.SourceBranch}", isRemote: true);
            TriggerNotification(res.Success ? $"Checked out PR branch '{_activePr.SourceBranch}'." : res.ErrorMessage,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            await RefreshGitStatusAsync(refreshBranchesAndHistory: true);
        }

        private async void PrOpenInBrowser_Click(object sender, RoutedEventArgs e)
        {
            if (_activePr != null && !string.IsNullOrWhiteSpace(_activePr.WebUrl))
            {
                try { await Launcher.LaunchUriAsync(new Uri(_activePr.WebUrl)); } catch { }
            }
        }

        private void CloseGitReviewWorkspace_Click(object sender, RoutedEventArgs e)
        {
            SetActiveSection("editor");
        }

        // === WEBVIEW2 BRIDGE FOR ANTIGRAVITY INLINE COMMENTS & CONFLICT RESOLUTION ===

        private Task EnsureGitReviewWebViewReadyAsync()
        {
            if (_isGitReviewWebViewReady) return Task.CompletedTask;
            if (_gitReviewWebViewInitTask != null) return _gitReviewWebViewInitTask;
            _gitReviewWebViewInitTask = InitializeGitReviewWebViewCoreAsync();
            return _gitReviewWebViewInitTask;
        }

        private async Task InitializeGitReviewWebViewCoreAsync()
        {
            await GitReviewWebView.EnsureCoreWebView2Async();
            GitReviewWebView.CoreWebView2.Settings.AreDevToolsEnabled = true;
            GitReviewWebView.CoreWebView2.WebMessageReceived -= GitReviewWebView_WebMessageReceived;
            GitReviewWebView.CoreWebView2.WebMessageReceived += GitReviewWebView_WebMessageReceived;

            var webDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Web");
            GitReviewWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "gitreview.markdownpro.local",
                webDir,
                CoreWebView2HostResourceAccessKind.Allow);

            var readyTcs = new TaskCompletionSource<bool>();
            void OnNav(CoreWebView2 s, CoreWebView2NavigationCompletedEventArgs args)
            {
                GitReviewWebView.CoreWebView2.NavigationCompleted -= OnNav;
                readyTcs.TrySetResult(true);
            }
            GitReviewWebView.CoreWebView2.NavigationCompleted += OnNav;
            GitReviewWebView.CoreWebView2.Navigate("https://gitreview.markdownpro.local/git-review.html");
            await readyTcs.Task;
            _isGitReviewWebViewReady = true;
        }

        private void PostToGitReviewWebView(object payload)
        {
            if (!_isGitReviewWebViewReady || GitReviewWebView.CoreWebView2 == null) return;
            var json = JsonSerializer.Serialize(payload);
            GitReviewWebView.CoreWebView2.PostWebMessageAsString(json);
        }

        private async void GitReviewWebView_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            try
            {
                var raw = args.TryGetWebMessageAsString();
                if (string.IsNullOrWhiteSpace(raw)) return;
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                var action = root.TryGetProperty("action", out var actEl) ? actEl.GetString() : null;
                if (string.IsNullOrEmpty(action) || action == "ready") return;

                if (action == "saveResolvedConflict")
                {
                    if (_gitStatus.RepoRoot == null) return;
                    var fp = root.GetProperty("filePath").GetString() ?? string.Empty;
                    var content = root.GetProperty("content").GetString() ?? string.Empty;
                    var fullPath = Path.Combine(_gitStatus.RepoRoot, fp.Replace('/', Path.DirectorySeparatorChar));
                    await File.WriteAllTextAsync(fullPath, content);
                    await _gitCli.StageFileAsync(_gitStatus.RepoRoot, fp);
                    TriggerNotification($"Saved and staged resolved file '{Path.GetFileName(fp)}'.", InfoBarSeverity.Success);
                    await RefreshGitStatusAsync();
                    SetActiveSection("editor");
                    return;
                }

                if (action == "applySuggestion")
                {
                    if (_gitStatus.RepoRoot == null) return;
                    var fp = root.GetProperty("filePath").GetString() ?? string.Empty;
                    var line = root.GetProperty("line").GetInt32();
                    var code = root.GetProperty("code").GetString() ?? string.Empty;
                    var fullPath = Path.Combine(_gitStatus.RepoRoot, fp.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(fullPath))
                    {
                        var lines = (await File.ReadAllLinesAsync(fullPath)).ToList();
                        if (line >= 1 && line <= lines.Count)
                        {
                            lines[line - 1] = code.TrimEnd('\r', '\n');
                            await File.WriteAllLinesAsync(fullPath, lines);
                            TriggerNotification($"Applied suggested change at line {line} in {Path.GetFileName(fp)}.", InfoBarSeverity.Success);
                            await RefreshGitStatusAsync();
                        }
                    }
                    return;
                }

                var provider = GetActiveProvider();
                if (provider == null || _activePr == null) return;
                if (_isPostingReviewAction) return;
                _isPostingReviewAction = true;
                try
                {
                var (token, currentUser) = await ResolveProviderCredentialsAsync();
                if (string.IsNullOrWhiteSpace(token)) return;

                if (action == "addLineComment")
                {
                    var fp = root.GetProperty("filePath").GetString() ?? string.Empty;
                    var line = root.GetProperty("line").GetInt32();
                    var side = root.TryGetProperty("side", out var s) ? s.GetString() ?? "right" : "right";
                    var body = root.GetProperty("body").GetString() ?? string.Empty;

                    var (ok, _, err) = await provider.AddLineCommentAsync(_gitStatus.Remote, token, _activePr, fp, line, side, body);
                    if (!ok) { TriggerNotification(err, InfoBarSeverity.Error); return; }
                    TriggerNotification("Inline comment posted.", InfoBarSeverity.Success);
                }
                else if (action == "replyThread")
                {
                    var tid = root.GetProperty("threadId").GetString() ?? string.Empty;
                    var body = root.GetProperty("body").GetString() ?? string.Empty;
                    var (ok, _, err) = await provider.ReplyToThreadAsync(_gitStatus.Remote, token, _activePr.Number, tid, body);
                    if (!ok) { TriggerNotification(err, InfoBarSeverity.Error); return; }
                }
                else if (action == "setThreadResolved")
                {
                    var tid = root.GetProperty("threadId").GetString() ?? string.Empty;
                    var resolved = root.GetProperty("resolved").GetBoolean();
                    var (ok, err) = await provider.SetThreadResolvedAsync(_gitStatus.Remote, token, _activePr.Number, tid, resolved);
                    if (!ok) { TriggerNotification(err, InfoBarSeverity.Error); return; }
                }
                else if (action == "editComment")
                {
                    var tid = root.GetProperty("threadId").GetString() ?? string.Empty;
                    var cid = root.GetProperty("commentId").GetString() ?? string.Empty;
                    var body = root.GetProperty("body").GetString() ?? string.Empty;
                    var (ok, err) = await provider.EditCommentAsync(_gitStatus.Remote, token, _activePr.Number, tid, cid, body);
                    if (!ok) { TriggerNotification(err, InfoBarSeverity.Error); return; }
                }
                else if (action == "deleteComment")
                {
                    var tid = root.GetProperty("threadId").GetString() ?? string.Empty;
                    var cid = root.GetProperty("commentId").GetString() ?? string.Empty;
                    var (ok, err) = await provider.DeleteCommentAsync(_gitStatus.Remote, token, _activePr.Number, tid, cid);
                    if (!ok) { TriggerNotification(err, InfoBarSeverity.Error); return; }
                }

                // Refresh threads and push to WebView
                _activePrThreads = await provider.GetPullRequestThreadsAsync(_gitStatus.Remote, token, _activePr.Number, currentUser);
                PostToGitReviewWebView(new { action = "updateThreads", threads = _activePrThreads });
                await UpdateActiveEditorPrCommentBadgeAsync();
                }
                finally
                {
                    _isPostingReviewAction = false;
                }
            }
            catch (Exception ex)
            {
                TriggerNotification($"Review comment error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        // === EDITOR PR COMMENT BADGE ===

        private Task UpdateActiveEditorPrCommentBadgeAsync()
        {
            if (_activePr == null || _activeDocument == null || string.IsNullOrWhiteSpace(_activeDocument.FilePath) || string.IsNullOrWhiteSpace(_gitStatus.RepoRoot))
            {
                EditorPrCommentsBtn.Visibility = Visibility.Collapsed;
                return Task.CompletedTask;
            }

            try
            {
                var rel = Path.GetRelativePath(_gitStatus.RepoRoot, _activeDocument.FilePath).Replace('\\', '/');
                var count = _activePrThreads.Count(t =>
                    !t.IsResolved &&
                    string.Equals(t.FilePath.TrimStart('/'), rel.TrimStart('/'), StringComparison.OrdinalIgnoreCase));

                if (count > 0)
                {
                    EditorPrCommentsText.Text = $"💬 {count} PR comment{(count == 1 ? "" : "s")}";
                    EditorPrCommentsBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    EditorPrCommentsBtn.Visibility = Visibility.Collapsed;
                }
            }
            catch
            {
                EditorPrCommentsBtn.Visibility = Visibility.Collapsed;
            }

            return Task.CompletedTask;
        }

        private void EditorPrCommentsBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_activePr == null || _activeDocument == null || string.IsNullOrWhiteSpace(_activeDocument.FilePath) || string.IsNullOrWhiteSpace(_gitStatus.RepoRoot))
                return;

            var rel = Path.GetRelativePath(_gitStatus.RepoRoot, _activeDocument.FilePath).Replace('\\', '/');
            var match = _prChangedFiles.FirstOrDefault(f => string.Equals(f.Path.TrimStart('/'), rel.TrimStart('/'), StringComparison.OrdinalIgnoreCase));
            SetActiveSection("git-review");
            if (match != null) PrChangedFilesListView.SelectedItem = match;
        }
    }
}
