using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace Lit3Mail;

public partial class MailForm
{
    private sealed class MailNotificationCursor(ServerMailbox mailbox)
    {
        public ServerMailbox Mailbox { get; } = mailbox;
        public Dictionary<string, ServerMailbox.FolderPosition> Positions { get; set; } = new();
    }
    private sealed record NotificationCheck(MailAccount Account, MailNotificationCursor Cursor, string Folder, int Count,
        ServerMailbox.ArrivalPreview? Preview = null, bool HasUnread = false, IReadOnlySet<Guid>? MessageIds = null);
    private sealed record PreparedMailReminder(NotificationCheck Check, IReadOnlyList<MailSummary> Summaries);

    private readonly Dictionary<MailAccount, MailNotificationCursor> notificationCursors = new();
    private readonly Dictionary<(MailAccount Account, string Folder), NotificationCheck> pendingMailReminders = new();
    private bool preparingMailReminders;
    private readonly DateTimeOffset notificationsStartedAt = DateTimeOffset.UtcNow;
    private AppNotificationManager? notificationManager;
    private (FolderEntry Folder, Guid MessageId)? pendingReminderMessage;

    private void InitializeDesktopNotifications()
    {
        Activated += async (_, _) => await DismissMailRemindersAsync();
        Shown += async (_, _) =>
        {
            try
            {
                if (!AppNotificationManager.IsSupported())
                    return;
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;
                try
                {
                    manager.Register();
                    notificationManager = manager;
                }
                catch
                {
                    manager.NotificationInvoked -= OnNotificationInvoked;
                    throw;
                }

                if (AppInstance.GetCurrent().GetActivatedEventArgs().Data is AppNotificationActivatedEventArgs activation)
                    OnNotificationInvoked(manager, activation);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not start Windows notifications ({error.GetType().Name}).");
            }
            if (ActiveForm == this)
                await DismissMailRemindersAsync();
            await CheckMailIndicatorsAsync();
        };
        FormClosed += (_, _) =>
        {
            if (notificationManager is not { } manager)
                return;
            notificationManager = null;
            manager.NotificationInvoked -= OnNotificationInvoked;
            try { manager.Unregister(); }
            catch (COMException) { }
        };
    }

    private async Task DismissMailRemindersAsync()
    {
        if (notificationManager is not { } manager)
            return;
        try
        {
            await manager.RemoveAllAsync();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not dismiss Windows notifications ({error.GetType().Name}).");
        }
    }

    private async Task<NotificationCheck[]> PreparePendingMailRemindersAsync()
    {
        if (pendingMailReminders.Count == 0 || updatingMessageFolders || exportCancellation is not null)
            return [];
        preparingMailReminders = true;
        PauseBackgroundCacheForFolderLoad();
        try
        {
            var ready = new List<NotificationCheck>();
            foreach (var check in pendingMailReminders.Values.ToArray())
            {
                if (!IsCurrent(check.Account, check.Cursor))
                {
                    pendingMailReminders.Remove((check.Account, check.Folder));
                    continue;
                }
                if (backgroundShutdown || recoveringFromSleep || IsDisposed)
                    break;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    string key = check.Account.ConnectionKey();
                    var prepared = await Task.Run(async () =>
                    {
                        if (database is not { } store)
                            return (PreparedMailReminder?)null;
                        string? revision = store.GetFolderCacheRevision(check.Account.Id, check.Folder);
                        var summaries = await check.Cursor.Mailbox.ListAsync(check.Folder, "", timeout.Token,
                            null, LocalDatabase.FolderCacheLimit);
                        timeout.Token.ThrowIfCancellationRequested();
                        var unread = UnreadReminderMessages(summaries, check.MessageIds ??
                            (check.Preview is { } original ? new HashSet<Guid> { original.MessageId } : new HashSet<Guid>()));
                        if (unread.Length == 0)
                            return new PreparedMailReminder(check with { Count = 0 }, summaries);
                        var newest = unread.OrderByDescending(mail => mail.Date).First();
                        var currentCheck = check with
                        {
                            Count = unread.Length,
                            MessageIds = unread.Select(mail => mail.Id).ToHashSet(),
                            Preview = check.Preview?.MessageId == newest.Id ? check.Preview :
                                new ServerMailbox.ArrivalPreview(newest.Id, new DateTimeOffset(newest.Date), newest.Subject, null)
                        };
                        store.SaveFolderCache(check.Account.Id, check.Folder, key, summaries,
                            onlyIfUnchanged: true, expectedRevision: revision);
                        if (currentCheck.Preview is { } target)
                        {
                            if (!store.LoadFolderCache(check.Account.Id, check.Folder, key).Any(mail => mail.Id == target.MessageId && !mail.Read))
                                return null; // A concurrent folder update won; retry against its new revision.
                            if (!store.GetCachedMessageBodies(check.Account.Id, check.Folder, key).Contains(target.MessageId))
                            {
                                var content = await check.Cursor.Mailbox.LoadContentAsync(target.MessageId, timeout.Token);
                                timeout.Token.ThrowIfCancellationRequested();
                                if (!content.PreviewTooLarge)
                                    store.SaveMessageBody(check.Account.Id, check.Folder, key, target.MessageId, content,
                                        completePreview: true);
                            }
                        }
                        return new PreparedMailReminder(currentCheck, summaries);
                    }, timeout.Token);
                    if (prepared is not null && !timeout.IsCancellationRequested && IsCurrent(check.Account, check.Cursor) &&
                        ReferenceEquals(pendingMailReminders.GetValueOrDefault((check.Account, check.Folder)), check) &&
                        !recoveringFromSleep)
                    {
                        if (prepared.Check.Count > 0)
                        {
                            if (PublishPreparedNotificationFolder(prepared))
                                ready.Add(prepared.Check);
                        }
                        else
                            pendingMailReminders.Remove((check.Account, check.Folder));
                    }
                }
                catch (Exception error)
                {
                    // Retain the reminder and retry after connectivity or the cache recovers.
                    System.Diagnostics.Debug.WriteLine($"Preparing mail reminder failed ({error.GetType().Name}).");
                }
            }
            return ready.ToArray();
        }
        finally
        {
            preparingMailReminders = false;
            ResumeBackgroundCache();
        }
    }

    internal static MailSummary[] UnreadReminderMessages(IReadOnlyList<MailSummary> summaries, IReadOnlySet<Guid> arrivalIds) =>
        summaries.Where(mail => !mail.Read && arrivalIds.Contains(mail.Id)).ToArray();

    private bool PublishPreparedNotificationFolder(PreparedMailReminder prepared)
    {
        var check = prepared.Check;
        if (SelectedFolder is not { } entry || entry.Folder != check.Folder || entry.Account != check.Account ||
            !string.IsNullOrWhiteSpace(search.Text))
            return true; // Other folders and filtered lists load from the prepared cache when opened.
        if (folderLoad is not null || updatingMessageFolders)
            return false; // A list already loading could overwrite arrivals with its earlier snapshot.

        var existing = messages.Rows.Cast<DataGridViewRow>().Select(row => (MailSummary)row.Tag!).ToArray();
        var present = existing.Select(mail => mail.Id).ToHashSet();
        pendingMoves.TryGetValue((entry, check.Cursor.Mailbox), out var moving);
        var arrivals = prepared.Summaries.Where(mail => !present.Contains(mail.Id) && moving?.Contains(mail.Id) != true).ToArray();
        if (arrivals.Length > 0)
            RenderFolder(existing.Concat(arrivals).ToArray(), SelectedMessage);
        return check.Preview is null || messages.Rows.Cast<DataGridViewRow>()
            .Any(row => row.Tag is MailSummary mail && mail.Id == check.Preview.MessageId);
    }

    private void OnNotificationInvoked(AppNotificationManager _, AppNotificationActivatedEventArgs args)
    {
        var (accountId, messageId) = MailReminderArguments.Parse(args.Argument);
        string folder = MailReminderArguments.ParseFolder(args.Argument);
        this.PostIfHandleAvailable(async () =>
        {
            if (backgroundShutdown)
                return;
            if (MailReminderArguments.IsMarkAsRead(args.Argument))
            {
                await MarkReminderReadAsync(accountId, messageId, folder);
                return;
            }
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Activate();
            var account = accounts.FirstOrDefault(item => item.Id == accountId);
            if (account is not null && settingsPage.Visible)
                backToMail.PerformClick();
            if (!mailLayout.Visible || settingsPage.Visible || account is null)
                return;

            await OpenFolderMessageAsync(account, folder, messageId);
        });
    }

    private async Task OpenFolderMessageAsync(MailAccount account, string folder, Guid? messageId)
    {
        suppressSearchReload = true;
        try { search.Clear(); }
        finally { suppressSearchReload = false; }

        if (!DefaultFolders.Contains(folder) && !account.Counts.ContainsKey(folder) && account.Mailbox is { } mailbox)
            await RefreshFolderCounts(account, mailbox, false, mailboxLifetime.Token);
        var destination = new FolderEntry(account, folder);
        pendingReminderMessage = messageId is { } target ? (destination, target) : null;
        if (messageId is not null)
        {
            messages.CurrentCell = null;
            messages.ClearSelection();
            selectionMade = false;
            selectedMessageId = null;
        }
        if (SelectedFolder == destination)
            await ShowFolder(SelectedMessage, showRefreshStatus: true, prioritizeCurrentFolder: true);
        else
            SelectFolder(account, folder);
    }

    private async Task MarkReminderReadAsync(Guid? accountId, Guid? messageId, string folder)
    {
        var account = accounts.FirstOrDefault(item => item.Id == accountId);
        if (account?.Mailbox is not { } mailbox || messageId is not { } id)
            return;
        var destination = new FolderEntry(account, folder);
        if (pendingMoves.TryGetValue((destination, mailbox), out var moving) && moving.Contains(id))
            return;
        var token = mailboxLifetime.Token;
        string key = account.ConnectionKey();
        try
        {
            var row = SelectedFolder == destination ? messages.Rows.Cast<DataGridViewRow>()
                .FirstOrDefault(row => row.Tag is MailSummary mail && mail.Id == id) : null;
            if (row?.Tag is MailSummary mail)
            {
                if (!mail.Read && !await SaveMessageFlagAsync(destination, mailbox, row, mail, readFlag: true, value: true))
                    return;
                if (!IsDisposed && ReferenceEquals(account.Mailbox, mailbox) && row.Tag is MailSummary { Read: true })
                    MarkNotifiedMessageRead(account, key, folder, id);
                return;
            }
            CancelBackgroundCache(account);
            if (!await RunMessageFlagOperationAsync(mailbox, id,
                () => mailbox.UpdateFlagsAsync(folder, id, true, null, token)))
                return;
            if (!IsDisposed && ReferenceEquals(account.Mailbox, mailbox))
                MarkNotifiedMessageRead(account, key, folder, id);
            if (database is { } store)
            {
                try { await Task.Run(() => store.UpdateCachedMessageFlag(account.Id, folder, key, id, true, true), token); }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }
            if (!IsDisposed && ReferenceEquals(account.Mailbox, mailbox))
            {
                if (SelectedFolder == destination)
                    await ShowFolder(SelectedMessage, backgroundRefresh: true);
                await RefreshFolderCounts(account, mailbox, true, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed)
                ShowBatchStatus(MailOperationError(error, "Could not mark the reminder email as read."));
        }
    }

    private async Task SelectReminderMessageAsync(Guid messageId)
    {
        var row = messages.Rows.Cast<DataGridViewRow>()
            .FirstOrDefault(item => item.Tag is MailSummary mail && mail.Id == messageId);
        if (row is null)
            return;

        if (mailPane.Panel1Collapsed)
            toggleMessageList.PerformClick();
        rebuildingRows = true;
        try
        {
            messages.ClearSelection();
            messages.CurrentCell = row.Cells[3];
            row.Selected = true;
            TryScrollMessagesTo(row.Index);
        }
        finally { rebuildingRows = false; }
        messages.Focus();
        // Rendering cached or refreshed rows may already have recorded this ID without loading its live preview.
        selectedMessageId = null;
        await SelectCurrentMessage();
    }

    private void ResetDesktopNotificationCursor(MailAccount account)
    {
        notificationCursors.Remove(account);
        if (account.DesktopNotifications && account.Mailbox is not null)
            _ = CheckMailIndicatorsAsync();
    }

    private async Task<NotificationCheck[]> CheckDesktopNotificationsAsync()
    {
        if (backgroundShutdown || notificationManager is null)
            return [];

        foreach (var account in notificationCursors.Keys.ToArray())
            if (!accounts.Contains(account) || !account.DesktopNotifications ||
                !ReferenceEquals(account.Mailbox, notificationCursors[account].Mailbox))
                notificationCursors.Remove(account);

        var checks = new List<Task<NotificationCheck[]>>();
        var notifyAfter = notificationsStartedAt;
        foreach (var account in accounts)
        {
            if (!account.DesktopNotifications || account.Mailbox is not ServerMailbox mailbox)
                continue;
            if (!notificationCursors.TryGetValue(account, out var cursor))
                notificationCursors.Add(account, cursor = new(mailbox));
            checks.Add(RunAccountCheckAsync(() => CheckAccountAsync(account, cursor, notifyAfter, mailboxLifetime.Token), mailboxLifetime.Token));
        }

        return (await Task.WhenAll(checks)).SelectMany(check => check).ToArray();
    }

    private NotificationCheck[] ShowMailReminders(NotificationCheck[] results)
    {
        if (notificationManager is not { } manager)
            return [];
        var shown = new List<NotificationCheck>();
        foreach (var check in results.Where(result => result.Count > 0 && IsCurrent(result.Account, result.Cursor)))
        {
            try
            {
                if (check.Preview is { } target &&
                    notifiedUnread.IsRead(check.Account.Id, check.Account.ConnectionKey(), check.Folder, target.MessageId))
                    continue;
                string messages = check.Count == 1 ? "1 new email" : $"{check.Count:N0} new emails";
                string title = check.Account.Counts.GetValueOrDefault(check.Folder)?.LabelName ?? check.Folder;
                if (title.StartsWith(ServerMailbox.GmailLabelPrefix, StringComparison.Ordinal))
                    title = title[ServerMailbox.GmailLabelPrefix.Length..];
                string text = LimitNotificationText($"{messages} in {check.Account.DisplayName} / {title}.", 80);
                if (check.Preview is { } preview)
                {
                    string subject = LimitNotificationText(ServerMailbox.ReadReminderText(preview.Subject), 48);
                    if (subject.Length > 0)
                        text += "\n" + subject;
                    string excerpt = LimitNotificationText(preview.Text, 199 - text.Length);
                    if (excerpt.Length > 0)
                        text += "\n" + excerpt;
                }
                var notification = new AppNotification(CreateMailReminder(text, check.Account.Id, check.Preview?.MessageId, check.Folder));
                manager.Show(notification);
                if (notification.Id != 0)
                    shown.Add(check);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not show a Windows notification ({error.GetType().Name}).");
            }
        }
        return shown.ToArray();
    }

    private static string CreateMailReminder(string summary, Guid? accountId, Guid? messageId, string folder = "Inbox")
    {
        string arguments = MailReminderArguments.Create(accountId, messageId, folder: folder);
        var visual = new XElement("binding", new XAttribute("template", "ToastGeneric"),
            summary.Split('\n').Select(line => new XElement("text", line)));
        return new XElement("toast", new XAttribute("scenario", "reminder"), new XAttribute("launch", arguments),
            new XElement("visual", visual),
            new XElement("actions",
                new XElement("action", new XAttribute("content", accountId is null ? "Open Lit3Mail" : folder == "Inbox" ? "Open Inbox" : "Open Folder"),
                    new XAttribute("arguments", arguments)),
                accountId is not null && messageId is not null
                    ? new XElement("action", new XAttribute("content", "Mark as Read"),
                        new XAttribute("arguments", MailReminderArguments.Create(accountId, messageId, markAsRead: true, folder: folder)))
                    : null))
            .ToString(SaveOptions.DisableFormatting);
    }

    private bool IsCurrent(MailAccount account, MailNotificationCursor cursor) =>
        accounts.Contains(account) && account.DesktopNotifications && ReferenceEquals(account.Mailbox, cursor.Mailbox) &&
        ReferenceEquals(notificationCursors.GetValueOrDefault(account), cursor);

    private async Task<NotificationCheck[]> CheckAccountAsync(
        MailAccount account, MailNotificationCursor cursor, DateTimeOffset? notifyAfter, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var (positions, arrivals) = await cursor.Mailbox.CheckFolderArrivalsAsync(cursor.Positions, notifyAfter, timeout.Token);
            if (!timeout.IsCancellationRequested && !IsDisposed && IsCurrent(account, cursor))
            {
                cursor.Positions = positions;
                foreach (var arrival in arrivals)
                    QueueArrivalCache(account, arrival.Folder, arrival.MessageIds);
                return arrivals.Select(arrival => new NotificationCheck(account, cursor, arrival.Folder, arrival.Count, arrival.Preview, arrival.HasUnread, arrival.MessageIds)).ToArray();
            }
        }
        catch (Exception error)
        {
            // Keep the last confirmed position and retry on the next refresh.
            System.Diagnostics.Debug.WriteLine($"Desktop notification check failed ({error.GetType().Name}).");
        }
        return [];
    }

    private static string LimitNotificationText(string? value, int limit)
    {
        string text = Regex.Replace(value ?? "", @"[\s\p{Cc}]+", " ").Trim();
        if (text.Length <= limit)
            return text;
        int end = limit - 1;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
            end--;
        return text[..end].TrimEnd() + "…";
    }
}
