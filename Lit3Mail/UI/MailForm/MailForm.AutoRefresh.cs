using Microsoft.Win32;

namespace Lit3Mail;

public partial class MailForm
{
    private const string CheckingForMailStatus = "Checking for mail...";
    private bool refreshingAutomatically;
    private bool refreshingManually;
    private bool recoveringFromSleep;
    private CancellationTokenSource? wakeRefresh;
    private readonly AccountCheckLimiter accountChecks = new(3);

    private async Task<T> RunAccountCheckAsync<T>(Func<Task<T>> action, CancellationToken token)
        => await accountChecks.RunAsync(action, token);

    private async Task RunAccountCheckAsync(Func<Task> action, CancellationToken token)
        => await accountChecks.RunAsync(action, token);

    private void InitializeAutoRefresh()
    {
        var timer = new System.Windows.Forms.Timer(components!) { Interval = 60_000 };
        const int FullRefreshMinutes = 5;
        int minutesUntilFullRefresh = FullRefreshMinutes;
        timer.Tick += async (_, _) =>
        {
            StartInboxWatches();
            bool fullRefresh = --minutesUntilFullRefresh <= 0;
            if (fullRefresh && refreshingAutomatically)
                return;
            if (fullRefresh)
                minutesUntilFullRefresh = FullRefreshMinutes;
            await RefreshMailAsync(fullRefresh);
        };
        Shown += (_, _) =>
        {
            timer.Start();
            StartInboxWatches();
        };
        PowerModeChangedEventHandler powerChanged = (_, args) => this.PostIfHandleAvailable(async () =>
        {
            if (args.Mode == PowerModes.Suspend)
            {
                wakeRefresh?.Cancel();
                wakeRefresh = null;
                recoveringFromSleep = true;
                foreach (var account in inboxWatches.Keys.ToArray())
                    StopInboxWatch(account);
                folderLoad?.Cancel();
                previewLoad?.Cancel();
                PauseBackgroundCacheForFolderLoad();
            }
            else if (args.Mode == PowerModes.Resume)
                await RefreshAfterSleepAsync();
        });
        SystemEvents.PowerModeChanged += powerChanged;
        Disposed += (_, _) =>
        {
            SystemEvents.PowerModeChanged -= powerChanged;
            wakeRefresh?.Cancel();
        };
    }

    private async Task RefreshAfterSleepAsync()
    {
        if (backgroundShutdown)
            return;
        wakeRefresh?.Cancel();
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
        wakeRefresh = recovery;
        recoveringFromSleep = true;
        folderLoad?.Cancel();
        previewLoad?.Cancel();
        PauseBackgroundCacheForFolderLoad();
        try
        {
            // Wi-Fi and VPN connections often need a few seconds after Windows resumes.
            for (int attempt = 0; attempt < 6; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 3 : 5), recovery.Token);
                if (NetworkUnavailable() || refreshingAutomatically || updatingMessageFolders ||
                    exportCancellation is not null || choosingComposeFiles)
                    continue;
                await RefreshMailAsync(fullRefresh: true, resuming: true);
                recovery.Token.ThrowIfCancellationRequested();
                if (!accounts.Any(account => account.Mailbox is not null && account.ConnectionFailed))
                    break;
            }
        }
        catch (OperationCanceledException) when (recovery.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Mail refresh after sleep failed ({error.GetType().Name}).");
        }
        finally
        {
            if (ReferenceEquals(wakeRefresh, recovery))
            {
                wakeRefresh = null;
                recoveringFromSleep = false;
                if (!IsDisposed && !Disposing)
                {
                    UpdateOfflineIndicator();
                    StartInboxWatches();
                    ResumeBackgroundCache();
                    await CheckMailIndicatorsAsync();
                }
            }
        }
    }

    private Task manualCheckQueue = Task.CompletedTask;
    private Task manualRemainingStage = Task.CompletedTask;

    private Task RequestMailCheckAsync()
    {
        if (backgroundShutdown || IsDisposed || Disposing) return Task.CompletedTask;
        var previous = manualCheckQueue;
        if (!previous.IsCompleted || refreshingManually || updatingMessageFolders || exportCancellation is not null)
        {
            if (exportCancellation is null && !updatingMessageFolders)
                ShowBatchStatus("Mail check queued...", inProgress: true);
            // Stop the current summary download so another explicit check need not wait
            // for every historical message in a large folder.
            if (refreshingManually) folderLoad?.Cancel();
        }
        return manualCheckQueue = RunQueuedMailCheckAsync(previous);
    }

    private async Task RunQueuedMailCheckAsync(Task previous)
    {
        try
        {
            await previous;
            var token = mailboxLifetime.Token;
            while (refreshingManually || updatingMessageFolders || exportCancellation is not null || choosingComposeFiles)
                await Task.Delay(50, token);
            await manualRemainingStage;
            if (backgroundShutdown || IsDisposed || Disposing) return;
            await RefreshMailAsync(fullRefresh: true, manual: true);
            await manualRemainingStage;
        }
        catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed && !Disposing && !backgroundShutdown && exportCancellation is null)
                ShowBatchStatus(MailOperationError(error, "Could not check for mail. Try again."));
        }
    }

    // Startup and the button share the same staged, deadline-bounded refresh.
    private Task RefreshStartupMailAsync() => RefreshMailAsync(fullRefresh: true, manual: true);

    private async Task RefreshMailAsync(bool fullRefresh, bool manual = false, bool resuming = false)
    {
        if (backgroundShutdown || refreshingManually || (!manual && (recoveringFromSleep && !resuming || refreshingAutomatically || updatingMessageFolders || exportCancellation is not null)) ||
            choosingComposeFiles || IsDisposed || Disposing)
            return;

        if (!accounts.Any(account => account.Mailbox is not null))
        {
            if (manual) ShowBatchStatus("Connect an email account in Settings before checking for mail.");
            return;
        }

        if (!manual)
            refreshingAutomatically = true;
        else
            refreshingManually = true;
        var activity = fullRefresh || manual
            ? BeginBatchActivity(manual ? "Checking inboxes..." : CheckingForMailStatus, replaceExisting: manual) : null;
        var token = mailboxLifetime.Token;
        try
        {
            var current = SelectedFolder;
            bool refreshList = current?.Account.Mailbox is not null && (manual || folderLoad is null) &&
                mailLayout.Visible && !settingsPage.Visible;
            var activeInbox = refreshList && current?.Folder == "Inbox" && string.IsNullOrWhiteSpace(search.Text)
                ? current.Account : null;
            bool reloadCurrent = refreshList && (manual || string.IsNullOrWhiteSpace(search.Text)) &&
                (fullRefresh || activeInbox is not null && inboxWatches.GetValueOrDefault(activeInbox)?.Connected != true);
            var inboxChecks = manual
                ? Task.WhenAll(accounts.Where(account => account != activeInbox).ToArray()
                    .Select(account => RefreshInboxCountAsync(account, token)))
                : Task.CompletedTask;
            bool loadingOlderSummaries = false;
            Task? remainingStage = null;
            Task StartRemainingStageAsync()
            {
                // Transfer ownership before yielding so the outer finally cannot hide a pending check.
                var remainingActivity = activity;
                activity = null;
                return RefreshRemainingFoldersAsync(remainingActivity, inboxChecks, token);
            }
            if (reloadCurrent)
                await ShowFolder(SelectedMessage, refreshCounts: fullRefresh && !manual,
                    backgroundRefresh: !manual, prioritizeCurrentFolder: true,
                    skipFolderCounts: manual, refreshTimeout: manual ? TimeSpan.FromSeconds(30) : null,
                    summaryLoadingChanged: manual ? loading => UpdateBatchActivity(activity,
                        loadingOlderSummaries ? null : loading ? SummaryLoadingStatus(0) : "Checking inboxes...") : null,
                    summaryProgress: manual ? count =>
                    {
                        loadingOlderSummaries = count >= 300;
                        UpdateBatchActivity(activity, SummaryLoadingStatus(count));
                        if (loadingOlderSummaries && remainingStage is null)
                            remainingStage = manualRemainingStage = StartRemainingStageAsync();
                    } : null);

            if (token.IsCancellationRequested || IsDisposed)
                return;
            if (manual || fullRefresh)
                _ = CheckMailIndicatorsAsync();
            if (fullRefresh)
                QueueInboxRefresh(activeInbox);

            if (manual)
            {
                // Summary downloads beyond the first 300 do not delay completion of mail checks.
                remainingStage ??= manualRemainingStage = StartRemainingStageAsync();
                return;
            }

            if (!fullRefresh)
            {
                await Task.WhenAll(accounts.Where(account => account != activeInbox &&
                        inboxWatches.GetValueOrDefault(account)?.Connected != true)
                    .Select(account => RefreshInboxCountAsync(account, token)).ToArray());
                return;
            }

            await Task.WhenAll(accounts.ToArray()
                .Where(account => !reloadCurrent || account != current?.Account)
                .Select(account => RefreshFolderCounts(account, account.Mailbox, true, token)));
        }
        finally
        {
            if (!manual)
                refreshingAutomatically = false;
            else
                refreshingManually = false;
            if (activity is not null)
                EndBatchActivity(activity);
        }
    }

    internal static string? SummaryLoadingStatus(int loaded) => loaded < 300
        ? "Loading message summaries..." : null;

    private async Task RefreshRemainingFoldersAsync(object? activity, Task inboxChecks, CancellationToken token)
    {
        try
        {
            await inboxChecks;
            token.ThrowIfCancellationRequested();
            UpdateBatchActivity(activity, "Inboxes refreshed. Checking remaining folders...");
            await Task.WhenAll(accounts.ToArray().Select(account =>
                RefreshFolderCounts(account, account.Mailbox, true, token)));
            if (!token.IsCancellationRequested && !IsDisposed && !Disposing &&
                activity is not null && ReferenceEquals(batchActivity, activity))
                ShowBatchStatus(accounts.Any(account => account.Mailbox is not null && account.ConnectionFailed)
                    ? "Some accounts could not be checked. Check your connection and account settings, then try again."
                    : "Mail updated.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Remaining folder checks failed ({error.GetType().Name}).");
            if (!IsDisposed && !Disposing && activity is not null && ReferenceEquals(batchActivity, activity))
                ShowBatchStatus(MailOperationError(error, "Could not check for mail. Try again."));
        }
        finally { EndBatchActivity(activity); }
    }

    private async Task RefreshInboxCountAsync(MailAccount account, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try { await RunAccountCheckAsync(() => RefreshInboxCountCoreAsync(account, deadline.Token), deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        if (deadline.IsCancellationRequested && !token.IsCancellationRequested && !IsDisposed)
        {
            account.ConnectionFailed = true;
            UpdateOfflineIndicator();
        }
    }

    private async Task RefreshInboxCountCoreAsync(MailAccount account, CancellationToken token)
    {
        if (account.Mailbox is not ServerMailbox mailbox)
            return;

        var previous = account.Counts.GetValueOrDefault("Inbox");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var count = await mailbox.GetInboxCountAsync(timeout.Token);
            if (!IsDisposed && !timeout.IsCancellationRequested && !updatingMessageFolders &&
                accounts.Contains(account) && ReferenceEquals(account.Mailbox, mailbox) &&
                ReferenceEquals(previous, account.Counts.GetValueOrDefault("Inbox")))
            {
                account.ConnectionFailed = false;
                UpdateOfflineIndicator();
                var updated = count with { Unread = Math.Clamp(count.Unread + PendingUnreadDelta(account, "Inbox"), 0, count.Total) };
                StageFolderCount(account, "Inbox", updated);
                if (updated != previous || NeedsFolderListRetry(account, "Inbox"))
                    QueueFolderListRefresh(account, "Inbox");
            }
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && !IsDisposed && ReferenceEquals(account.Mailbox, mailbox))
            {
                account.ConnectionFailed = true;
                UpdateOfflineIndicator();
            }
            // Keep the last count until the server responds.
        }
    }
}
