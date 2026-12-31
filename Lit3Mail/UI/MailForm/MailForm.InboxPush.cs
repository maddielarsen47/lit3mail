namespace Lit3Mail;

public partial class MailForm
{
    private sealed class InboxWatch(ServerMailbox mailbox, CancellationTokenSource stop)
    {
        internal ServerMailbox Mailbox { get; } = mailbox;
        internal CancellationTokenSource Stop { get; } = stop;
        internal bool Connected;
        internal bool Pending;
    }

    private readonly Dictionary<MailAccount, InboxWatch> inboxWatches = [];

    private void StopInboxWatch(MailAccount account)
    {
        if (inboxWatches.Remove(account, out var watch))
        {
            watch.Stop.Cancel();
            watch.Stop.Dispose();
        }
    }

    private void StartInboxWatches()
    {
        if (composeOwner is not null || !IsHandleCreated || backgroundShutdown || recoveringFromSleep)
            return;
        foreach (var account in accounts)
        {
            if (account.Mailbox is not ServerMailbox mailbox || inboxWatches.ContainsKey(account)) continue;
            var watch = new InboxWatch(mailbox, CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token));
            inboxWatches.Add(account, watch);
            _ = WatchAsync(account, watch);
        }
    }

    private async Task WatchAsync(MailAccount account, InboxWatch watch)
    {
        var token = watch.Stop.Token;
        try
        {
            await Task.Run(() => watch.Mailbox.WatchInboxAsync(
                () => this.PostIfHandleAvailable(() => watch.Connected = true),
                () => this.PostIfHandleAvailable(() => _ = InboxChangedAsync(account, watch)), token), token);
            // An unsupported capability is remembered until the account reconnects.
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine($"IMAP IDLE paused ({error.GetType().Name}).");
                StopInboxWatch(account); // Retry on the next timer tick.
            }
        }
        finally
        {
            watch.Connected = false;
            if (token.IsCancellationRequested && inboxWatches.GetValueOrDefault(account) == watch)
                StopInboxWatch(account);
        }
    }

    private async Task InboxChangedAsync(MailAccount account, InboxWatch watch)
    {
        if (watch.Pending || inboxWatches.GetValueOrDefault(account) != watch) return;
        watch.Pending = true;
        var token = watch.Stop.Token;
        try
        {
            // Coalesce bursts and wait for any interactive load to settle.
            await Task.Delay(350, token);
            while (folderLoad is not null || refreshingManually || updatingMessageFolders ||
                exportCancellation is not null || checkingMailIndicators || choosingComposeFiles)
                await Task.Delay(250, token);
            token.ThrowIfCancellationRequested();
            if (backgroundShutdown || recoveringFromSleep || !ReferenceEquals(account.Mailbox, watch.Mailbox)) return;
            watch.Pending = false;
            if (SelectedFolder == new FolderEntry(account, "Inbox") && string.IsNullOrWhiteSpace(search.Text))
                await ShowFolder(SelectedMessage, backgroundRefresh: true, skipFolderCounts: true);
            else
                await RefreshInboxCountAsync(account, token);
            token.ThrowIfCancellationRequested();
            await CheckMailIndicatorsAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Inbox push refresh failed ({error.GetType().Name}).");
        }
    }
}
