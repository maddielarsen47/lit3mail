using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lit3Mail;
using Microsoft.Data.Sqlite;

internal static class Program
{
    private static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [STAThread]
    private static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("LIT3MAIL_CHECK_RESTART_PROBE") is { Length: > 0 } restartProbe)
        {
            File.WriteAllText(restartProbe, JsonSerializer.Serialize(new { Elevated = DesktopShell.IsElevated }));
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--shell-probe")
        {
            File.WriteAllText(args[1], JsonSerializer.Serialize(new { Elevated = DesktopShell.IsElevated, Arguments = args.Skip(2).ToArray() }));
            return 0;
        }
        if (args is ["--lease-probe", var path])
        {
            using var database = new LocalDatabase(path);
            try { database.EnsureLease(); return 0; }
            catch (IOException) { return 10; }
        }

        string root = Directory.CreateTempSubdirectory("Lit3Mail-checks-").FullName;
        try
        {
            if (args is ["--dialog-check"])
            {
                CheckDialogStyling();
                return 0;
            }
            if (args is ["--preview-check"])
            {
                CheckHtmlRendering(root);
                return 0;
            }
            CheckMessageRemovalRecovery().GetAwaiter().GetResult();
            CheckDraftSaveRecovery().GetAwaiter().GetResult();
            CheckSentCopyRecovery().GetAwaiter().GetResult();
            CheckExactSearch();
            CheckSearchFilters(Path.Combine(root, "search-filters"));
            CheckReminderActions();
            CheckCache();
            CheckWindowChrome();
            CheckPlainTextPadding();
            CheckDatabase(Path.Combine(root, "database"));
            CheckPasswordControls(Path.Combine(root, "passwords"));
            CheckAutomaticDrafts(Path.Combine(root, "automatic-drafts"));
            CheckSearchRefreshSelection(Path.Combine(root, "search-selection"));
            CheckDialogStyling();
            CheckUpdater(Path.Combine(root, "update space ' $literal"));
            CheckDesktopShell(root);
            CheckHtmlRendering(root);
            Console.WriteLine("All regression checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static void CheckDialogStyling()
    {
        bool? original = ThemedPopup.UseDarkTheme;
        try
        {
            ThemedPopup.UseDarkTheme = true;
            using var guide = new SearchHelpWindow();
            guide.Opacity = 0;
            guide.Show();
            Application.DoEvents();
            guide.PerformLayout();
            var viewport = guide.Controls.OfType<Panel>().Single(panel => panel.AutoScroll);
            var content = viewport.Controls.OfType<TableLayoutPanel>().Single();
            Check(content.Bottom + viewport.Padding.Bottom <= viewport.ClientSize.Height,
                "Search guide content fits its default window without clipping the final instructions");
            var close = guide.AcceptButton as Button;
            Check(close is { FlatStyle: FlatStyle.Flat, UseVisualStyleBackColor: false } &&
                close.FlatAppearance.MouseDownBackColor == close.FlatAppearance.MouseOverBackColor,
                "Search guide buttons use the app's flat style and hover colors");
            using (var bitmap = new Bitmap(guide.Width, guide.Height))
            {
                guide.DrawToBitmap(bitmap, new Rectangle(Point.Empty, guide.Size));
                bitmap.Save(Path.Combine(AppContext.BaseDirectory, "search-guide-dark.png"));
            }
            Color darkBackground = close!.BackColor;
            ThemedPopup.UseDarkTheme = false;
            WindowChromeTheme.Apply(guide, false);
            Check(close.FlatStyle == FlatStyle.Flat && close.BackColor != darkBackground && close.BackColor == Color.FromArgb(239, 244, 251),
                "Open popup buttons switch to the same light palette as the main app");
            using var confirmation = new Form();
            var buttons = new FlowLayoutPanel();
            buttons.Controls.AddRange([new Button { Text = "Yes" }, new Button { Text = "No" }, new Button { Text = "Cancel" }]);
            confirmation.Controls.Add(buttons);
            ThemedPopup.ApplyTo(confirmation);
            Check(buttons.Controls.OfType<Button>().All(button => button.FlatStyle == FlatStyle.Flat && !button.UseVisualStyleBackColor),
                "All confirmation choices receive matching app button styling in light theme");
        }
        finally { ThemedPopup.UseDarkTheme = original; }
    }

    private static void CheckSearchRefreshSelection(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "selection.db"));
        using var form = new MailForm(store);
        var grid = (DataGridView)typeof(MailForm).GetField("messages", Instance)!.GetValue(form)!;
        var render = typeof(MailForm).GetMethod("RenderFolder", Instance)!;
        var selected = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, "Matching email", "", DateTime.Now, "", "", "", "");
        var removed = selected with { Id = Guid.NewGuid(), Subject = "No longer matches", Date = selected.Date.AddDays(-1) };
        var added = selected with { Id = Guid.NewGuid(), Subject = "New server result", Date = selected.Date.AddDays(1) };
        render.Invoke(form, new object?[] { new[] { selected, removed }, selected, true, false });
        var selectedRow = grid.SelectedRows.Cast<DataGridViewRow>().Single();
        var selectedCell = grid.CurrentCell;
        int removedRows = 0;
        grid.RowsRemoved += (_, args) => removedRows += args.RowCount;
        var previewBody = (RichTextBox)typeof(MailForm).GetField("previewBody", Instance)!.GetValue(form)!;
        previewBody.Text = "Keep the current preview visible";
        int previewRequest = (int)typeof(MailForm).GetField("previewRequest", Instance)!.GetValue(form)!;
        render.Invoke(form, new object?[] { new[] { added, selected with { Star = true } }, selected, true, true });
        Check(removedRows == 1 && ReferenceEquals(grid.SelectedRows.Cast<DataGridViewRow>().Single(), selectedRow) &&
            ReferenceEquals(grid.CurrentCell, selectedCell), "Server search reconciliation retains the selected row and current cell without clearing the grid");
        Check(grid.Rows.Count == 2 && ((MailSummary)selectedRow.Tag!).Star &&
            previewBody.Text == "Keep the current preview visible" && (int)typeof(MailForm).GetField("previewRequest", Instance)!.GetValue(form)! == previewRequest,
            "Server search reconciliation updates metadata and results without resetting the preview");
        render.Invoke(form, new object?[] { new[] { added }, selected, true, true });
        Check(grid.SelectedRows.Count == 0, "A selected email removed from server results is no longer selected");
    }

    private static void CheckAutomaticDrafts(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "drafts.db"));
        using var form = new MailForm(store);
        using var host = new Form { Opacity = 0, ShowInTaskbar = false };
        object Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(form)!;
        var session = Field("composeSession");
        var page = (Control)Field("composePage");
        host.Controls.Add(page);
        page.Visible = true;
        typeof(MailForm).GetField("composeWindow", Instance)!.SetValue(form, host);
        var capture = typeof(MailForm).GetMethod("CaptureDraft", Instance)!;
        session.GetType().GetField("Baseline", Instance)!.SetValue(session, capture.Invoke(form, null));
        var autoSave = typeof(MailForm).GetMethod("AutoSaveComposeAsync", Instance)!;
        Task<bool> Save() => (Task<bool>)autoSave.Invoke(form, null)!;
        Exception? failure = null;
        bool ran = false;
        host.Shown += async (_, _) =>
        {
            if (ran) return;
            ran = true;
            try
            {
                var initial = capture.Invoke(form, null);
                session.GetType().GetField("Baseline", Instance)!.SetValue(session, initial);
                session.GetType().GetField("CloseBaseline", Instance)!.SetValue(session, initial);
                Check(await Save() && store.CountLocalDrafts() == 0, "Automatic saving skips an untouched blank compose window");
                ((TextBox)Field("composeTo")).Text = "unfinished@";
                ((TextBox)Field("composeBcc")).Text = "private@example.test";
                ((TextBox)Field("composeSubject")).Text = "Working draft";
                ((MailBodyEditor)Field("composeBody")).SetPlainText("Text still being edited");
                ((List<MailFileAttachment>)Field("composeFiles")).Add(new("notes.txt", "text/plain", [1, 2, 3]));
                Check(await Save() && store.CountLocalDrafts() == 1, "Automatic saving preserves incomplete drafts without recipient validation");
                Guid id = store.ListLocalDrafts().Single().Id;
                var draft = store.LoadLocalDraft(id)!;
                Check(draft.Editor.To == "unfinished@" && draft.Editor.Bcc == "private@example.test" &&
                    draft.Editor.BodyRtf.Contains("Text still being edited") && draft.Files.Single().Bytes.SequenceEqual(new byte[] { 1, 2, 3 }),
                    "Automatic drafts retain body formatting, private recipients and attachments");
                ((TextBox)Field("composeSubject")).Text = "Updated working draft";
                Check(await Save() && store.CountLocalDrafts() == 1 && store.ListLocalDrafts().Single().Id == id &&
                    store.LoadLocalDraft(id)!.Editor.Subject == "Updated working draft", "Repeated automatic saves update one stable local draft");
                Check((bool)typeof(MailForm).GetMethod("NeedsComposeCloseDecision", Instance)!.Invoke(form, null)!,
                    "An automatically saved draft still requires a Save or Discard decision when closing");
                ((TextBox)Field("composeSubject")).Text = "Last edit before discard";
                var discardSave = Save();
                var discard = (Task<bool>)typeof(MailForm).GetMethod("DiscardLocalComposeDraftAsync", Instance)!.Invoke(form, [session])!;
                await discardSave;
                Check(await discard && store.CountLocalDrafts() == 0,
                    "Discard waits for an active automatic save and deletes its local draft");
                ((TextBox)Field("composeSubject")).Text = "Last edit before send";
                var saving = Save();
                var remove = (Task)typeof(MailForm).GetMethod("RemoveLocalDraftAfterServerSuccessAsync", Instance)!.Invoke(form, [session])!;
                await saving;
                await remove;
                Check(store.CountLocalDrafts() == 0, "Server success removes the automatic draft after any pending local write");
                ((TextBox)Field("composeSubject")).Text = "Server save unavailable";
                var saveOnClose = (Task)typeof(MailForm).GetMethod("SaveComposeDraftAsync", Instance)!.Invoke(form, [false])!;
                await saveOnClose;
                Check(host.Visible && store.CountLocalDrafts() == 1 && ((TextBox)Field("composeSubject")).Text == "Server save unavailable",
                    "Save-on-close keeps the local draft and editor open when a server save is unavailable");
            }
            catch (Exception error) { failure = error; }
            finally { host.Close(); }
        };
        Application.Run(host);
        if (failure is not null)
            throw new Exception("Automatic draft checks failed", failure);
    }

    private static async Task CheckMessageRemovalRecovery()
    {
        int writes = 0, confirmations = 0;
        var result = await ServerMailbox.CompleteMessageRemovalAsync(_ =>
        {
            writes++;
            return Task.FromException<MessageMoveResult>(new IOException("Lost MOVE response"));
        }, _ => { confirmations++; return Task.FromResult(true); }, CancellationToken.None);
        Check(writes == 1 && confirmations == 1 && result.DestinationIds is null,
            "A delete confirmed absent from its source succeeds without repeating the server move");
        var success = new MessageMoveResult(true);
        confirmations = 0;
        result = await ServerMailbox.CompleteMessageRemovalAsync(_ => Task.FromResult(success),
            _ => { confirmations++; return Task.FromResult(true); }, CancellationToken.None);
        Check(ReferenceEquals(result, success) && confirmations == 0, "Acknowledged message removal does not need an extra server check");
        var original = new IOException("Move failed");
        bool retainedFailure = false;
        try
        {
            await ServerMailbox.CompleteMessageRemovalAsync(_ => Task.FromException<MessageMoveResult>(original),
                _ => Task.FromResult(false), CancellationToken.None);
        }
        catch (IOException error) { retainedFailure = ReferenceEquals(error, original); }
        Check(retainedFailure, "Deletion still reports the original error when messages remain in the source folder");
        retainedFailure = false;
        try
        {
            await ServerMailbox.CompleteMessageRemovalAsync(_ => Task.FromException<MessageMoveResult>(original),
                _ => Task.FromException<bool>(new IOException("Confirmation unavailable")), CancellationToken.None);
        }
        catch (IOException error) { retainedFailure = ReferenceEquals(error, original); }
        Check(retainedFailure, "An unavailable confirmation does not turn a failed deletion into false success");
    }

    private static async Task CheckDraftSaveRecovery()
    {
        var summary = new MailSummary(Guid.NewGuid(), "Drafts", false, false, false, "Draft", "", DateTime.Now, "", "", "", "");
        var confirmed = new DraftSaveResult(summary, true);
        var attempts = new List<bool>();
        var result = await ServerMailbox.CompleteDraftSaveAsync((append, _) =>
        {
            attempts.Add(append);
            return append ? Task.FromException<DraftSaveResult>(new IOException("Lost APPEND response")) : Task.FromResult(confirmed);
        }, CancellationToken.None);
        Check(ReferenceEquals(result, confirmed) && attempts.SequenceEqual([true, false]) && !result.Summary!.Read,
            "Uncertain draft save confirms the unread server copy without appending twice or falling back locally");
        attempts.Clear();
        var accepted = new DraftSaveResult(null, true, "Draft saved but not located yet");
        result = await ServerMailbox.CompleteDraftSaveAsync((append, _) =>
        {
            attempts.Add(append);
            return append ? Task.FromResult(accepted) : Task.FromException<DraftSaveResult>(new IOException("Lookup unavailable"));
        }, CancellationToken.None);
        Check(ReferenceEquals(result, accepted) && attempts.SequenceEqual([true, false]),
            "An acknowledged server save stays successful when follow-up lookup fails");
        result = await ServerMailbox.CompleteDraftSaveAsync((append, _) => Task.FromResult(append ? accepted : new DraftSaveResult(summary)), CancellationToken.None);
        Check(result.Replaced && result.Summary == summary,
            "Draft confirmation preserves successful replacement of the previous server draft");
        attempts.Clear();
        bool failed = false;
        try
        {
            await ServerMailbox.CompleteDraftSaveAsync((append, _) =>
            {
                attempts.Add(append);
                return Task.FromException<DraftSaveResult>(new IOException("Server unavailable"));
            }, CancellationToken.None);
        }
        catch (IOException) { failed = true; }
        Check(failed && attempts.SequenceEqual([true, false]),
            "Unconfirmed draft saves still allow the caller to preserve a local fallback");
    }

    private static async Task CheckSentCopyRecovery()
    {
        var attempts = new List<bool>();
        var confirmed = new SentMailResult(null);
        var result = await ServerMailbox.CompleteSentCopyAsync((append, _) =>
        {
            attempts.Add(append);
            return append ? Task.FromException<SentMailResult>(new IOException("Lost APPEND response")) : Task.FromResult(confirmed);
        }, CancellationToken.None);
        Check(ReferenceEquals(result, confirmed) && attempts.SequenceEqual([true, false]),
            "Uncertain Sent filing reconnects for confirmation without appending another copy");
        attempts.Clear();
        result = await ServerMailbox.CompleteSentCopyAsync((append, _) =>
        {
            attempts.Add(append);
            return Task.FromException<SentMailResult>(new IOException("Server unavailable"));
        }, CancellationToken.None);
        Check(attempts.SequenceEqual([true, false]) && result.Warning?.Contains("do not resend") == true,
            "Sent filing failures remain warnings after SMTP success and explain not to resend");
        using var cancellation = new CancellationTokenSource();
        attempts.Clear();
        result = await ServerMailbox.CompleteSentCopyAsync((append, _) =>
        {
            attempts.Add(append);
            cancellation.Cancel();
            return Task.FromCanceled<SentMailResult>(cancellation.Token);
        }, cancellation.Token);
        Check(attempts.SequenceEqual([true]) && result.Warning is not null,
            "Shutdown cancels Sent confirmation without retrying a write or failing the sent email");
    }

    private static void CheckSearchFilters(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "search.db"));
        store.LoadAccounts();
        var account = Guid.NewGuid();
        store.SaveAccounts([new AccountSettings(account, "Alex", "alex@example.com", "", "", "",
            "imap.example.test", 993, "alex", false, "smtp.example.test", 465, "alex", false,
            true, 0, "Alex", true, true, true, true, false)], []);
        var exact = new MailSummary(Guid.NewGuid(), "Sent", true, false, false, "Re: Project update", "Sam",
            new DateTime(2026, 11, 15), "alex@example.com", "sam@example.com", "other@example.com", "reply@example.com");
        var bodyOnly = exact with { Id = Guid.NewGuid(), Subject = "Something else" };
        var differentSender = exact with { Id = Guid.NewGuid(), FromAddress = "someone@example.com" };
        var earlier = exact with { Id = Guid.NewGuid(), Date = new DateTime(2026, 10, 31) };
        var later = exact with { Id = Guid.NewGuid(), Date = new DateTime(2026, 12, 1) };
        store.SaveFolderCache(account, "Sent", "search", [exact, bodyOnly, differentSender, earlier, later]);
        store.SaveMessageBody(account, "Sent", "search", bodyOnly.Id, new MailContent("Project update"));
        var ids = store.SearchFolderCache(account, "Sent", "search",
            "from:alex@example.com to:sam@example.com subject:\"Project update\" after:2026-11-01 before:2026-12-01", CancellationToken.None);
        Check(ids.Select(mail => mail.Id).SequenceEqual([exact.Id]), "Combined sender, recipient, exact subject and dates match only qualifying cached emails");
        Check(store.SearchFolderCache(account, "Sent", "search", "\"Project update\"", CancellationToken.None).Any(mail => mail.Id == bodyOnly.Id),
            "General phrase search can match the body while subject filters cannot");
        var dates = MailSearch.Parse("date:2026-11-01..2026-11-30");
        Check(dates.MatchesHeaders(exact with { Date = new DateTime(2026, 11, 1) }) &&
            dates.MatchesHeaders(exact with { Date = new DateTime(2026, 11, 30, 23, 59, 59) }) && !dates.MatchesHeaders(later),
            "Date ranges include both endpoint days and exclude later mail");
        Check(MailSearch.Parse("date:2026-11-15").MatchesHeaders(exact) &&
            !MailSearch.Parse("before:2026-11-15").MatchesHeaders(exact) && MailSearch.Parse("after:2026-11-15").MatchesHeaders(exact),
            "Single-day, inclusive after and exclusive before filters use displayed calendar dates");
        Check(!MailSearch.Parse("date:2026-02-30").Valid && !MailSearch.Parse("date:2026-12-01..2026-11-01").Valid &&
            !MailSearch.Parse("subject:\"unfinished").Valid && MailSearch.Parse("date:2024-02-29").Valid,
            "Invalid dates, reversed ranges and incomplete quotes are rejected safely");
        const string subject = "Re: \"Quoted subject\" and \\ folder";
        var shortcut = MailSearch.Parse("subject:" + MailSearch.Quote(subject));
        Check(shortcut.Terms.Single() == new MailSearch.Term("subject", subject, true),
            "Sent shortcut safely quotes subjects containing quotes and backslashes");
        var toggled = MailSearch.Parse(MailSearch.ToggleExact("subject:\"Project update\" date:2026-11-01..2026-11-30"));
        Check(toggled.Valid && toggled.Terms.All(term => term.Field == "subject") && toggled.Dates.Count == 1,
            "Exact toggle preserves field scope and date ranges");
        Check(MailSearch.Parse("https://example.test").Terms.Single().Field == "", "Unrecognized prefixes remain ordinary search text");
    }

    private static void CheckExactSearch()
    {
        var mail = new MailSummary(Guid.NewGuid(), "Sent", true, false, false, "Re: Project Alpha 42", "", DateTime.Now, "", "", "", "");
        Check(MailSearch.MissingHeaderTerms(mail, ["project alpha 42"]).Length == 0,
            "Exact search matches a contiguous subject phrase regardless of case");
        var missing = MailSearch.MissingHeaderTerms(mail with { Subject = "Project 42 Alpha" }, ["Project Alpha 42"]);
        Check(missing.Length == 1 && !MailSearch.BodyMatches("Project and Alpha and 42", missing),
            "Exact search rejects server results containing only separate or reordered words");
        Check(MailSearch.BodyMatches("The subject was Project Alpha 42 yesterday.", missing),
            "Exact search retains literal phrase matches in decoded body text");
        Check(!MailSearch.BodyMatches("Project Alpha 420", ["Project-Alpha 42"]),
            "Exact search preserves punctuation rather than accepting server tokenization");
    }

    private static void CheckReminderActions()
    {
        var account = Guid.NewGuid();
        var message = Guid.NewGuid();
        string open = MailReminderArguments.Create(account, message);
        string read = MailReminderArguments.Create(account, message, markAsRead: true);
        Check(!MailReminderArguments.IsMarkAsRead(open) && MailReminderArguments.IsMarkAsRead(read), "Reminder actions distinguish opening from marking as read");
        Check(MailReminderArguments.Parse(read) == (account, message), "Mark as read preserves the target email");
        var create = typeof(MailForm).GetMethod("CreateMailReminder", BindingFlags.Static | BindingFlags.NonPublic)!;
        var toast = System.Xml.Linq.XElement.Parse((string)create.Invoke(null, new object?[] { "New email", account, message, "Inbox" })!);
        var action = toast.Descendants("action").Single(item => (string?)item.Attribute("content") == "Mark as Read");
        Check((string?)action.Attribute("arguments") == read && action.Attribute("activationType") is null, "Reminder mark as read invokes the app with the target email");
        var unreadNew = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, "New unread", "", DateTime.Now, "", "", "", "");
        var readNew = unreadNew with { Id = Guid.NewGuid(), Read = true };
        var unreadOld = unreadNew with { Id = Guid.NewGuid() };
        var arrivalIds = new HashSet<Guid> { unreadNew.Id, readNew.Id };
        Check(MailForm.UnreadReminderMessages([unreadOld, readNew, unreadNew], arrivalIds).Select(mail => mail.Id).SequenceEqual([unreadNew.Id]),
            "Reminders exclude read arrivals and unrelated older unread mail");
        Check(MailForm.UnreadReminderMessages([unreadNew with { Read = true }, readNew], arrivalIds).Length == 0,
            "Reminders are suppressed when arrivals become read before notification preparation");
        const string folder = "gmail-label:Clients/Quotes; A&B=\u2713";
        string custom = MailReminderArguments.Create(account, message, markAsRead: true, folder: folder);
        Check(MailReminderArguments.ParseFolder(custom) == folder && MailReminderArguments.Parse(custom) == (account, message), "Reminder arguments preserve nested folders and reserved characters");
        Check(MailReminderArguments.ParseFolder($"action=open&account={account:D}&message={message:D}") == "Inbox", "Older reminder notifications still open Inbox");
        toast = System.Xml.Linq.XElement.Parse((string)create.Invoke(null, new object?[] { "New email", account, message, folder })!);
        Check(toast.Descendants("action").All(item => MailReminderArguments.ParseFolder((string)item.Attribute("arguments")!) == folder) && MailReminderArguments.ParseFolder((string)toast.Attribute("launch")!) == folder, "All reminder actions target the original folder");
        foreach (string eligible in new[] { "Inbox", "Archive", "Clients/Invoices", "INBOX/Orders", "[Gmail]/Receipts" })
            Check(ServerMailbox.AllowsArrivalReminder(eligible, MailKit.FolderAttributes.None), $"Arrival reminders include {eligible}");
        foreach (string excluded in new[] { "Drafts", "draft", "Bin", "Trash", "Spam", "Junk", "Junk Email", "Deleted Items", "[Gmail]/Trash", "Junk/Receipts", "Sent", "[Gmail]/All Mail" })
            Check(!ServerMailbox.AllowsArrivalReminder(excluded, MailKit.FolderAttributes.None), $"Arrival reminders exclude {excluded}");
        foreach (var attribute in new[] { MailKit.FolderAttributes.Drafts, MailKit.FolderAttributes.Trash, MailKit.FolderAttributes.Junk, MailKit.FolderAttributes.Sent })
            Check(!ServerMailbox.AllowsArrivalReminder("Localized folder", attribute), $"Special folder flag {attribute} prevents reminders");
    }

    private static long Sql(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void CheckCache()
    {
        var cache = new BoundedCache<int, string>(3);
        cache.TryAdd(1, "one"); cache.TryAdd(2, "two"); cache.TryAdd(3, "three");
        cache.TryGetValue(1, out _);
        cache.TryAdd(4, "four");
        Check(!cache.ContainsKey(2) && cache.ContainsKey(1), "message cache evicts the least recently used location");
        cache.TryRemove(3, out _); cache.TryAdd(3, "again"); cache.TryAdd(5, "five");
        Check(cache.TryGetValue(3, out var value) && value == "again" && cache.Count == 3,
            "removal and reinsertion do not leave stale eviction entries");
        var concurrent = new BoundedCache<int, int>(200);
        Parallel.For(0, 100_000, index =>
        {
            concurrent.TryAdd(index, index);
            concurrent.TryGetValue(index, out _);
            if (index % 3 == 0) concurrent.TryRemove(index, out _);
        });
        Check(concurrent.Count <= 200, "message cache remains bounded under concurrent access");
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    private static void CheckWindowChrome()
    {
        using var window = new Form { ShowInTaskbar = false };
        WindowChromeTheme.Apply(window, true);
        _ = window.Handle;
        Check(DwmGetWindowAttribute(window.Handle, 20, out int dark, sizeof(int)) == 0 && dark == 1,
            "New window handles use the selected dark title bar theme");
        WindowChromeTheme.Apply(window, false);
        Check(DwmGetWindowAttribute(window.Handle, 20, out dark, sizeof(int)) == 0 && dark == 0,
            "Existing title bars update immediately to light theme");
        WindowChromeTheme.Apply(window, true);
        Check(DwmGetWindowAttribute(window.Handle, 20, out dark, sizeof(int)) == 0 && dark == 1,
            "Existing title bars update immediately to dark theme");
        typeof(Control).GetMethod("RecreateHandle", Instance)!.Invoke(window, null);
        Check(DwmGetWindowAttribute(window.Handle, 20, out dark, sizeof(int)) == 0 && dark == 1,
            "Recreated window handles retain the latest title bar theme");
    }

    private static void CheckPlainTextPadding()
    {
        using var body = new PaddedMailBody
        {
            Size = new Size(400, 200), ReadOnly = true, BorderStyle = BorderStyle.None,
            Text = "Hi,\n\nThanks for your email.\n\nI'm currently on leave."
        };
        _ = body.Handle;
        int inset = 16 * body.DeviceDpi / 96;
        var position = body.GetPositionFromCharIndex(0);
        Check(position.X >= inset && position.Y >= inset, "plain-text preview starts inside the reading inset");
        body.Size = new Size(500, 250);
        body.Clear(); body.Text = "Replacement message";
        position = body.GetPositionFromCharIndex(0);
        Check(position.X >= inset && position.Y >= inset, "plain-text inset survives resizing and changing messages");
        Check(body.Text == "Replacement message", "preview padding does not insert whitespace into copied email text");
        Check(PreviewFind.Match("Alpha beta ALPHA", "alpha", 0, false) == 0 &&
            PreviewFind.Match("Alpha beta ALPHA", "alpha", 5, false) == 11,
            "Plain-text preview Find navigates case-insensitive matches");
        Check(PreviewFind.Match("Alpha beta ALPHA", "alpha", 16, false) == 0 &&
            PreviewFind.Match("Alpha beta ALPHA", "alpha", 0, true) == 11 &&
            PreviewFind.Match("Alpha beta ALPHA", "alpha", 11, true) == 0,
            "Plain-text preview Find wraps forward and backward");
        Check(PreviewFind.Match("Email body", "absent", 0, false) == -1 &&
            PreviewFind.Match("Email body", "", 0, false) == -1,
            "Plain-text preview Find handles missing and empty queries");
    }

    private static void CheckHtmlRendering(string root)
    {
        Exception? failure = null;
        using var window = new Form { Opacity = 0, ShowInTaskbar = false, ClientSize = new Size(640, 400) };
        using var preview = new HtmlMailPreview(Path.Combine(root, "browser-profile")) { Dock = DockStyle.Fill, Visible = false };
        window.Controls.Add(preview);
        window.Shown += async (_, _) =>
        {
            try
            {
                var first = new MailContent("First message", Html: "<body style='margin:0;padding:0'>First message</body>");
                Task<bool> loading = preview.DisplayAsync(first, showRemoteImages: false);
                Check(preview.Visible && !preview.IsShowingDocument, "initial browser render stays visible behind its loading cover");
                Check(await loading, "blocked-content preview reaches a painted frame");
                Check(preview.IsShowingDocument, "loading cover is removed only after the preview is painted");

                using (var moveMenu = new ContextMenuStrip())
                {
                    moveMenu.Items.Add("Move to folder");
                    var clicked = new TaskCompletionSource<bool>();
                    EventHandler dismiss = (_, _) => { moveMenu.Close(); clicked.TrySetResult(true); };
                    preview.PreviewPointerPressed += dismiss;
                    moveMenu.Show(window, new Point(10, 10));
                    Check(moveMenu.Visible, "Move menu is open before clicking the HTML preview");
                    await preview.CoreWebView2.ExecuteScriptAsync("document.body.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, button: 0 }));");
                    await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(!moveMenu.Visible && preview.IsShowingDocument, "Clicking the HTML preview dismisses the Move menu without hiding the email");
                    preview.PreviewPointerPressed -= dismiss;
                }

                await preview.ShowFindAsync("First message");
                Check(preview.CoreWebView2.Find.MatchCount == 1,
                    "HTML preview Find locates text within the displayed email");
                preview.CoreWebView2.Find.Stop();
                await preview.ShowFindAsync("not present in this email");
                Check(preview.CoreWebView2.Find.MatchCount == 0,
                    "HTML preview Find reports missing text without searching other emails");
                preview.CoreWebView2.Find.Stop();

                string documentColors = await preview.CoreWebView2.ExecuteScriptAsync("getComputedStyle(document.body).color + getComputedStyle(document.body).backgroundColor");
                ScrollbarTheme.Apply(window, true);
                Check((await preview.CoreWebView2.ExecuteScriptAsync("getComputedStyle(document.documentElement).scrollbarColor")).Contains("32, 41, 57"),
                    "Open HTML previews update their scrollbars to dark theme");
                Check(await preview.CoreWebView2.ExecuteScriptAsync("getComputedStyle(document.body).color + getComputedStyle(document.body).backgroundColor") == documentColors,
                    "Scrollbar theme changes preserve email content colors");
                ScrollbarTheme.Apply(window, false);
                Check((await preview.CoreWebView2.ExecuteScriptAsync("getComputedStyle(document.documentElement).scrollbarColor")).Contains("239, 244, 251"),
                    "Open HTML previews update their scrollbars to light theme");

                preview.CoreWebView2.WebResourceRequested += (_, request) =>
                {
                    if (request.Request.Uri.StartsWith("https://tracking.example.test/", StringComparison.Ordinal))
                    {
                        Check(request.Response?.StatusCode == 403, "remote content remains blocked during covered rendering");
                    }
                };
                var second = new MailContent("Hi, Thanks for your email.", Html:
                    "<body style='padding:0!important;margin:0'><div>Hi,</div><p>Thanks for your email.</p>" +
                    "<img src='https://tracking.example.test/pixel.png' width='1' height='1'></body>");
                Check(await preview.DisplayAsync(second, showRemoteImages: false), "switching blocked-content messages completes without a stale frame");
                Check(await preview.CoreWebView2.ExecuteScriptAsync("document.querySelector('img').naturalWidth") == "0",
                    "remote image remains unloaded with automatic remote content disabled");
                string geometry = await preview.CoreWebView2.ExecuteScriptAsync("""
                    JSON.stringify({left:parseFloat(getComputedStyle(document.body).paddingLeft),top:parseFloat(getComputedStyle(document.body).paddingTop)})
                    """);
                using (var json = JsonDocument.Parse(JsonSerializer.Deserialize<string>(geometry)!))
                    Check(json.RootElement.GetProperty("left").GetDouble() >= 16 && json.RootElement.GetProperty("top").GetDouble() >= 16,
                        "preview padding is applied before the rendered message is revealed");
                using (var capture = new MemoryStream())
                {
                    await preview.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, capture);
                    File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "blocked-preview.png"), capture.ToArray());
                }
                var refresh = preview.DisplayAsync(second, showRemoteImages: false, preserveDisplay: true);
                Check(preview.Visible, "refreshing a visible message does not hide the browser");
                Check(await refresh, "preserved refresh also completes with remote content blocked");
                preview.ClearDisplay();
                Check(!preview.Visible, "clearing a message hides the browser and loading cover");
            }
            catch (Exception error) { failure = error; }
            finally
            {
                var exited = new TaskCompletionSource<bool>();
                var environment = preview.CoreWebView2?.Environment;
                if (environment is not null)
                    environment.BrowserProcessExited += (_, _) => exited.TrySetResult(true);
                preview.Dispose();
                if (environment is not null)
                {
                    try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (Exception error) { failure ??= error; }
                }
                window.Close();
            }
        };
        Application.Run(window);
        if (failure is not null) throw new Exception("HTML preview checks failed", failure);
    }

    private static void CheckDatabase(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "lit3mail.db");
        using (var database = new LocalDatabase(path))
        {
            database.LoadAccounts();
            Check(database.LoadAutomaticRemoteContent(), "automatic remote content remains enabled by default");
            Sql(path, "ALTER TABLE message_body_cache DROP COLUMN attachment_list");
            Sql(path, "PRAGMA user_version=20");
            SqliteConnection.ClearAllPools();
            database.LoadAccounts();
            Check(Sql(path, "PRAGMA user_version") == 21, "older database upgrades automatically");
            CheckLeaseProbe(path, expected: 10);
            File.WriteAllText(path + ".bak", "existing backup");
            File.WriteAllText(path + ".bak.1", "another backup");
            Sql(path, "PRAGMA user_version=99");
            string backup = database.BackUpDatabase();
            Check(backup == path + ".bak.2" && Sql(backup, "PRAGMA user_version") == 99,
                "newer database is preserved with an incrementing backup name");
            Check(File.ReadAllText(path + ".bak") == "existing backup", "existing backups are not overwritten");
            // The lease must remain held even when the original database no longer exists.
            CheckLeaseProbe(path, expected: 10);
            database.LoadAccounts();
            Check(Sql(path, "PRAGMA user_version") == 21, "fresh database opens while the recovery lease remains held");
        }
        CheckLeaseProbe(path, expected: 0);

        using var protectedDatabase = new LocalDatabase(path);
        protectedDatabase.LoadAccounts();
        using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
        writer.Open();
        using (var mode = writer.CreateCommand()) { mode.CommandText = "PRAGMA journal_mode=WAL"; mode.ExecuteScalar(); }
        using (var transaction = writer.BeginTransaction())
        {
            using var write = writer.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "UPDATE app_preferences SET theme=1";
            write.ExecuteNonQuery();
            try { protectedDatabase.BackUpDatabase(); throw new Exception("Active WAL writer was ignored"); }
            catch (SqliteException) { Check(File.Exists(path), "busy SQLite writer prevents recovery without moving the database"); }
            catch (IOException) { Check(File.Exists(path), "busy WAL checkpoint prevents recovery without moving the database"); }
            transaction.Rollback();
        }
    }

    private static void CheckLeaseProbe(string path, int expected)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--lease-probe"); start.ArgumentList.Add(path);
        using var child = Process.Start(start)!;
        if (!child.WaitForExit(15_000)) { child.Kill(entireProcessTree: true); throw new Exception("Lease probe timed out"); }
        Check(child.ExitCode == expected, expected == 10
            ? "another process is blocked from the database during the app session and recovery"
            : "database lease is released when its owner is disposed");
    }

    private static void CheckPasswordControls(string folder)
    {
        Directory.CreateDirectory(folder);
        using var database = new LocalDatabase(Path.Combine(folder, "lit3mail.db"));
        using var form = new MailForm(database);
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var addTab = typeof(MailForm).GetMethod("AddAccountTab", Instance)!;
        foreach (var signIn in new[] { new SavedSignIn("test", "incoming", "outgoing"), new SavedSignIn("test", "same", "same") })
        {
            var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.com", null], null)!;
            accountType.GetProperty("SignIn")!.SetValue(account, signIn);
            var mailbox = accountType.GetMethod("CreateMailbox")!.Invoke(account, [signIn]);
            accountType.GetProperty("Mailbox")!.SetValue(account, mailbox);
            addTab.Invoke(form, [account]);
            var pages = (Control)typeof(MailForm).GetField("accountPages", Instance)!.GetValue(form)!;
            var controls = Descendants(pages.Controls[pages.Controls.Count - 1]).ToArray();
            var same = controls.OfType<CheckBox>().Single(control => control.Text == "Same as IMAP Password");
            var smtp = controls.OfType<TextBox>().Single(control => control.AccessibleName == "SMTP Password");
            Check(same.Checked == signIn.UsesSamePassword && smtp.Enabled != same.Checked,
                signIn.UsesSamePassword ? "shared saved passwords initialize the account controls correctly"
                    : "separate saved SMTP password stays separate when reconnect controls are created");
        }
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void CheckDesktopShell(string root)
    {
        string resultPath = Path.Combine(root, "shell launch.json");
        string[] arguments = ["", "email file.eml", "apostrophe's", "embedded\"quote", "trailing\\", "Unicode ✓"];
        DesktopShell.Start(Environment.ProcessPath!, new[] { "--shell-probe", resultPath }.Concat(arguments), root, show: 0);
        string? result = null;
        var elapsed = Stopwatch.StartNew();
        while (result is null && elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            try { result = File.ReadAllText(resultPath); }
            catch (IOException) { Thread.Sleep(25); }
        }
        Check(result is not null, "desktop shell launches the startup recovery probe");
        using var json = JsonDocument.Parse(result!);
        Check(!json.RootElement.GetProperty("Elevated").GetBoolean(), "desktop shell starts the app without administrator privileges");
        Check(json.RootElement.GetProperty("Arguments").EnumerateArray().Select(item => item.GetString()).SequenceEqual(arguments),
            "desktop relaunch preserves email paths, empty arguments, quotes and trailing backslashes");
    }

    private static void CheckUpdater(string root)
    {
        foreach (string scenario in new[] { "success", "changed-file", "changed-manifest" })
        {
            string work = Path.Combine(root, scenario);
            string source = Path.Combine(work, "source");
            string install = Path.Combine(root, "install-" + scenario);
            Directory.CreateDirectory(source); Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install, "a.txt"), "old a");
            File.WriteAllText(Path.Combine(install, "b.txt"), "old b");
            File.WriteAllText(Path.Combine(source, "a.txt"), "new a");
            File.WriteAllText(Path.Combine(source, "b.txt"), "new b");
            var files = new[] { "a.txt", "b.txt" }.Select(name => new ReleaseUpdate.UpdateFile(name,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, name)))))).ToArray();
            string probe = Path.Combine(root, "restart-" + scenario + ".json");
            using var staged = new ReleaseUpdate.StagedRelease(work, source, install, Environment.ProcessPath!, files);
            var start = staged.CreateInstallerStartInfo(appId: int.MaxValue, elevate: false);
            start.Environment["LIT3MAIL_CHECK_RESTART_PROBE"] = probe;
            var restart = staged.CreateRestartStartInfo(installerId: int.MaxValue);
            Check(!restart.UseShellExecute && restart.Verb == "" && restart.CreateNoWindow,
                "restart helper inherits the original app token without requesting elevation");
            var elevated = staged.CreateInstallerStartInfo(int.MaxValue, elevate: true);
            Check(elevated.UseShellExecute && elevated.Verb == "runas", "only the installer requests elevation");
            if (scenario == "changed-file") File.WriteAllText(Path.Combine(source, "b.txt"), "tampered");
            if (scenario == "changed-manifest") File.WriteAllText(Path.Combine(work, "manifest.json"), "[]");
            var result = RunScript(start, suppressErrorDialog: true);
            int exit = result.ExitCode;
            if (scenario == "success" && exit != 0) throw new Exception(result.Error);
            if (scenario == "success")
            {
                Check(exit == 0 && File.ReadAllText(Path.Combine(install, "a.txt")) == "new a" && File.Exists(Path.Combine(work, "installed")) && !File.Exists(probe),
                    "installer copies verified files and signals success without launching the mail app");
                restart.Environment["LIT3MAIL_CHECK_RESTART_PROBE"] = probe;
                var launched = RunScript(restart, suppressErrorDialog: false);
                Check(launched.ExitCode == 0, "restart helper launches the updated process after installation");
                var elapsed = Stopwatch.StartNew();
                string? probeResult = null;
                while (probeResult is null && elapsed.Elapsed < TimeSpan.FromSeconds(15))
                {
                    try { probeResult = File.ReadAllText(probe); }
                    catch (IOException) { Thread.Sleep(25); }
                }
                Check(probeResult is not null, "restarted process completes its probe");
                using var identity = JsonDocument.Parse(probeResult!);
                Check(identity.RootElement.GetProperty("Elevated").GetBoolean() == DesktopShell.IsElevated,
                    "restart preserves the original app's normal privilege level");
                Check(!Directory.Exists(work), "restart helper removes completed update staging files");
            }
            else
                Check(exit != 0 && File.ReadAllText(Path.Combine(install, "a.txt")) == "old a" &&
                    File.ReadAllText(Path.Combine(install, "b.txt")) == "old b" && !File.Exists(Path.Combine(work, "installed")),
                    scenario == "changed-file" ? "changed staging file is rejected and earlier replacements are rolled back"
                        : "changed installation manifest is rejected before replacing files");
        }
    }

    private static (int ExitCode, string Error) RunScript(ProcessStartInfo start, bool suppressErrorDialog)
    {
        if (suppressErrorDialog)
        {
            // Replace only the modal error report; exercise the actual copy,
            // hash verification and rollback code without blocking unattended checks.
            string script = Encoding.Unicode.GetString(Convert.FromBase64String(start.ArgumentList[^1]));
            script = script.Replace("[Windows.Forms.MessageBox]::Show($message, 'Lit3Mail update failed', 'OK', 'Error') > $null", "throw $message");
            start.ArgumentList[^1] = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { process.Kill(entireProcessTree: true); throw new Exception("Updater check timed out"); }
        Task.WaitAll(output, errors);
        return (process.ExitCode, errors.Result);
    }
}
