namespace Lit3Mail;

public partial class MailForm
{
    private DateTimeOffset? unfocusedSince;
    private CancellationTokenSource? badgeCheck;
    private readonly HashSet<MailAccount> accountsWithNewUnread = [];
    private readonly UnreadNotificationTracker notifiedUnread = new();
    private bool unreadBadgeVisible;
    private bool checkingMailIndicators;
    private System.Windows.Forms.Timer mailIndicatorTimer = null!;

    private void InitializeUnreadBadge()
    {
        mailIndicatorTimer = new System.Windows.Forms.Timer(components!) { Interval = 60_000 };
        mailIndicatorTimer.Tick += async (_, _) => await CheckMailIndicatorsAsync();
        Activated += (_, _) => OnMailWindowActivated();
        Deactivate += (_, _) => CheckMailWindowFocus();
        Shown += (_, _) =>
        {
            if (ActiveForm != this)
                BeginUnfocused();
            else
                mailIndicatorTimer.Start();
        };
    }

    private void OnMailWindowActivated()
    {
        mailIndicatorTimer.Interval = 60_000;
        unfocusedSince = null;
        badgeCheck?.Cancel();
        accountsWithNewUnread.Clear();
        notifiedUnread.Clear();
        SetUnreadBadge(false);
    }

    private void CheckMailWindowFocus()
    {
        if (choosingComposeFiles)
            return;
        this.PostIfHandleAvailable(() =>
        {
            if (choosingComposeFiles)
                return;
            if (IsAppWindowActive())
                OnMailWindowActivated();
            else
                BeginUnfocused();
        });
    }

    private void BeginUnfocused()
    {
        unfocusedSince ??= DateTimeOffset.UtcNow;
        mailIndicatorTimer.Interval = 30_000;
        mailIndicatorTimer.Start();
    }

    private async Task CheckMailIndicatorsAsync()
    {
        if (choosingComposeFiles || checkingMailIndicators || recoveringFromSleep || IsDisposed || Disposing)
            return;

        checkingMailIndicators = true;
        try
        {
            var badge = CheckUnreadBadgeAsync();
            var reminders = CheckDesktopNotificationsAsync();
            await Task.WhenAll(badge, reminders);
            if (IsDisposed || Disposing)
                return;

            if (!backgroundShutdown)
            {
                foreach (var check in (await reminders).Where(check => check.Count > 0 && IsCurrent(check.Account, check.Cursor)))
                {
                    var previous = pendingMailReminders.GetValueOrDefault((check.Account, check.Folder));
                    pendingMailReminders[(check.Account, check.Folder)] = previous is not null && previous.Cursor == check.Cursor
                        ? check with { MessageIds = check.MessageIds.Concat(previous.MessageIds).ToHashSet() }
                        : check;
                }
                var ready = await PreparePendingMailRemindersAsync();
                if (!IsDisposed && !recoveringFromSleep && !backgroundShutdown)
                {
                    foreach (var shown in ShowMailReminders(ready))
                    {
                        if (notifiedUnread.Record(shown.Account.Id, shown.Account.ConnectionKey(), shown.Folder, shown.MessageIds))
                            accountsWithNewUnread.Add(shown.Account);
                        pendingMailReminders.Remove((shown.Account, shown.Folder));
                    }
                }
            }
            // Notification-enabled accounts enter this set only after the cached email and reminder are ready.
            SetUnreadBadge(unfocusedSince is not null && accountsWithNewUnread.Count > 0);
        }
        catch (OperationCanceledException)
        {
            // A canceled background check can be retried on the next tick.
        }
        finally
        {
            checkingMailIndicators = false;
        }
    }

    private async Task CheckUnreadBadgeAsync()
    {
        if (unfocusedSince is not { } since || badgeCheck is not null || IsDisposed)
            return;
        using var check = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
        badgeCheck = check;
        try
        {
            await Task.WhenAll(accounts.ToArray().Select(account =>
                RunAccountCheckAsync(() => CheckAccountAsync(account), check.Token)));
            check.Token.ThrowIfCancellationRequested();
            accountsWithNewUnread.RemoveWhere(account => !accounts.Contains(account) || account.Mailbox is null);

            async Task CheckAccountAsync(MailAccount account)
            {
                check.Token.ThrowIfCancellationRequested();
                if (account.Mailbox is not { } mailbox)
                    return;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(check.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    string connection = account.ConnectionKey();
                    bool hasNewMail;
                    if (account.DesktopNotifications && notificationManager is not null)
                    {
                        var snapshot = notifiedUnread.Snapshot(account.Id, connection);
                        if (mailbox is not ServerMailbox server)
                            return;
                        var verified = await server.FindUnreadNotifiedMessagesAsync(snapshot, timeout.Token);
                        check.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(account.Mailbox, mailbox) || account.ConnectionKey() != connection || unfocusedSince != since)
                            return;
                        foreach (var (folder, ids) in snapshot)
                            if (verified.TryGetValue(folder, out var remaining))
                                notifiedUnread.Reconcile(account.Id, connection, folder, ids, remaining);
                        hasNewMail = notifiedUnread.HasUnread(account.Id, connection);
                    }
                    else if (mailbox is ServerMailbox inbox && database is { } store)
                    {
                        var arrival = await inbox.FindUnreadArrivalAsync(since, timeout.Token);
                        hasNewMail = arrival is { } id && await Task.Run(() =>
                            store.LoadFolderCache(account.Id, "Inbox", connection).Any(mail => mail.Id == id && !mail.Read) &&
                            store.LoadMessageBody(account.Id, "Inbox", connection, id) is not null, timeout.Token);
                        if (arrival is { } target && !hasNewMail && ReferenceEquals(account.Mailbox, mailbox))
                            QueueArrivalCache(account, "Inbox", new HashSet<Guid> { target });
                        if (hasNewMail && SelectedFolder == new FolderEntry(account, "Inbox") && string.IsNullOrWhiteSpace(search.Text))
                            hasNewMail = messages.Rows.Cast<DataGridViewRow>().Any(row => row.Tag is MailSummary mail &&
                                mail.Id == arrival && !mail.Read);
                    }
                    else
                        hasNewMail = await mailbox.HasUnreadArrivalsAsync(since, timeout.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (ReferenceEquals(account.Mailbox, mailbox) && account.ConnectionKey() == connection && unfocusedSince == since)
                    {
                        if (hasNewMail)
                            accountsWithNewUnread.Add(account);
                        else
                            accountsWithNewUnread.Remove(account);
                    }
                }
                catch (Exception) when (!check.IsCancellationRequested)
                {
                    // Keep the previous result while a server is unavailable.
                }
            }

        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { }
        finally
        {
            badgeCheck = null;
        }
    }

    private void MarkNotifiedMessageRead(MailAccount account, string connection, string folder, Guid id)
    {
        notifiedUnread.MarkRead(account.Id, connection, folder, id);
        if (account.DesktopNotifications && !notifiedUnread.HasUnread(account.Id, connection))
            accountsWithNewUnread.Remove(account);
        SetUnreadBadge(unfocusedSince is not null && accountsWithNewUnread.Count > 0);
    }

    private static bool IsAppWindowActive() => ActiveForm is { } active &&
        Application.OpenForms.Cast<Form>().Any(window => ReferenceEquals(window, active));

    private void SetUnreadBadge(bool visible)
    {
        visible &= !backgroundShutdown && unfocusedSince is not null && !IsAppWindowActive();
        if (unreadBadgeVisible == visible || IsDisposed)
            return;
        unreadBadgeVisible = visible;
        if (IsHandleCreated)
            TaskbarUnreadBadge.Apply(Handle, visible);
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (unreadBadgeVisible && message.Msg == TaskbarUnreadBadge.ButtonCreatedMessage)
            TaskbarUnreadBadge.Apply(message.HWnd, true);
    }
}
