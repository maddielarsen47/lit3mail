using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lit3Mail;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--proofing-dictionary-probe", var settingsPath, var addedWord, var proofingLanguage])
        {
            var settings = new ProofingPreferences(settingsPath);
            return settings.Language == proofingLanguage && settings.AcceptedWords().Contains(addedWord) &&
                !ComposeProofing.Check(addedWord, proofingLanguage, personalDictionary: settings).Any(issue => issue.Spelling) ? 0 : 1;
        }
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

        if (args is ["--links"])
        {
            CheckLinks();
            return 0;
        }
        string root = Directory.CreateTempSubdirectory("Lit3Mail-checks-").FullName;
        try
        {
            if (args is ["--compose-tools-check"])
            {
                CheckComposeTools(Path.Combine(root, "compose-tools"));
                return 0;
            }
            if (args is ["--contact-display-check"])
            {
                var contact = new MailContact("jane@example.test", "  \"Jane\r\n Smith\"  ", "Example Company",
                    "Name: Email header (unverified); company: Previously saved contact (source unverified)");
                Check(contact.Hint == "Jane Smith <jane@example.test> — Example Company",
                    "Contact hints show clean names and companies without internal provenance");
                Check(new MailContact("jane@example.test", "'jane@example.test'").Hint == "jane@example.test",
                    "Address-only names are not repeated");
                Check(MailContact.CleanDisplayText("'FPEO' via EDI Summer Reign (Ontario)") ==
                    "'FPEO' via EDI Summer Reign (Ontario)", "Meaningful name text and internal quotes are retained");
                var summary = new MailSummary(Guid.NewGuid(), "Inbox", true, false, false, "Test", "", DateTime.Now,
                    contact.Address, "", "", "", Contacts: [contact]);
                Check(summary.QuoteAddresses(contact.Address) == "Jane Smith <jane@example.test>",
                    "Quote headers use the same cleaned names without company or source text");
                Check(contact.Name.Contains('\r') && contact.Source.StartsWith("Name:"),
                    "Display cleanup preserves original metadata");
                return 0;
            }
            if (args is ["--folder-selection-check"])
            {
                CheckFolderSelections(Path.Combine(root, "folder-selection"));
                return 0;
            }
            if (args is ["--flag-retry-check"])
            {
                Task.Run(CheckFlagRetries).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--reply-windows-check"])
            {
                CheckReplyWindows(Path.Combine(root, "reply-windows"));
                return 0;
            }
            if (args is ["--quote-header-check"])
            {
                CheckQuoteHeaderFont();
                return 0;
            }
            if (args is ["--search-check"])
            {
                CheckExactSearch();
                CheckSearchFilters(Path.Combine(root, "search-filters"));
                return 0;
            }
            if (args is ["--automatic-draft-check"])
            {
                CheckAutomaticDrafts(Path.Combine(root, "automatic-drafts"));
                return 0;
            }
            if (args is ["--export-check"])
            {
                Task.Run(CheckExportFormats).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--eml-check"])
            {
                CheckIndependentEml(Path.Combine(root, "eml"));
                return 0;
            }
            if (args is ["--release-review-check"])
            {
                CheckExportSelection(Path.Combine(root, "export-selection"));
                CheckRetryUncertainty(Path.Combine(root, "retry-uncertainty"));
                Task.Run(() => CheckProtocolStandards(Path.Combine(root, "review-protocols"))).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--support-check"])
            {
                CheckDiagnostics(Path.Combine(root, "support"));
                Task.Run(CheckConnectionDiagnostics).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--protocol-ui-check"])
            {
                CheckProtocolCompose(Path.Combine(root, "protocol-compose"));
                return 0;
            }
            if (args is ["--protocol-check"])
            {
                Task.Run(() => CheckProtocolStandards(Path.Combine(root, "protocols"))).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--protocol-network-check"])
            {
                Task.Run(CheckProtocolNetwork).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--sent-draft-check"])
            {
                CheckSentDraftCleanup(Path.Combine(root, "sent-draft-success"), fail: false);
                CheckSentDraftCleanup(Path.Combine(root, "sent-draft-failure"), fail: true);
                CheckSentDraftCleanup(Path.Combine(root, "sent-draft-flags"), fail: true, readBeforeMove: true);
                CheckSentDraftCleanup(Path.Combine(root, "sent-draft-hidden"), fail: false, sourceOpen: false);
                return 0;
            }
            if (args is ["--edit-draft-check"])
            {
                CheckEditDraftFirstClick(Path.Combine(root, "edit-draft"));
                return 0;
            }
            if (args is ["--compose-scroll-check"])
            {
                CheckComposeScrolling(Path.Combine(root, "compose-scroll"));
                return 0;
            }
            if (args is ["--shutdown-check"])
            {
                CheckShutdownWindow(Path.Combine(root, "shutdown"));
                return 0;
            }
            if (args is ["--database-check"])
            {
                CheckDatabase(Path.Combine(root, "database"));
                return 0;
            }
            if (args is ["--contact-check"])
            {
                CheckContacts(Path.Combine(root, "contacts"));
                return 0;
            }
            if (args is ["--activation-check"])
            {
                Task.Run(CheckMailtoActivation).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--registration-check"])
            {
                CheckInstalledAppsRegistration();
                CheckMailtoParsing();
                CheckMailtoCompose(Path.Combine(root, "mailto-compose"));
                Task.Run(CheckMailtoActivation).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--refresh-check"])
            {
                CheckFocusDuringHandshake(root);
                CheckArrivalTiming(Path.Combine(root, "arrivals"));
                Task.Run(CheckRefreshDeadline).GetAwaiter().GetResult();
                CheckManualRefresh(Path.Combine(root, "refresh"));
                CheckManualRefresh(Path.Combine(root, "startup-refresh"), startup: true);
                CheckManualRefresh(Path.Combine(root, "failed-refresh"), fail: true);
                CheckRepeatedMailChecks(Path.Combine(root, "repeated-refresh"));
                return 0;
            }
            if (args is ["--sync-check"])
            {
                CheckIncrementalFlags();
                Task.Run(CheckFlagRetries).GetAwaiter().GetResult();
                Task.Run(CheckAccountConcurrency).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--settings-check"])
            {
                CheckPasswordControls(Path.Combine(root, "settings"));
                return 0;
            }
            if (args is ["--dialog-check"])
            {
                CheckDialogStyling();
                return 0;
            }
            if (args is ["--preview-recovery-check"])
            {
                CheckPreviewRecovery(root);
                return 0;
            }
            if (args is ["--forward-check"])
            {
                CheckQuoteHeaderFont();
                CheckForwardCompatibility();
                return 0;
            }
            if (args is ["--preview-check"])
            {
                CheckHtmlRendering(root);
                return 0;
            }
            Task.Run(() => CheckProtocolStandards(Path.Combine(root, "protocols"))).GetAwaiter().GetResult();
            Task.Run(CheckProtocolNetwork).GetAwaiter().GetResult();
            CheckMessageRemovalRecovery().GetAwaiter().GetResult();
            CheckDraftSaveRecovery().GetAwaiter().GetResult();
            CheckSentCopyRecovery().GetAwaiter().GetResult();
            CheckLinks();
            CheckExactSearch();
            Task.Run(CheckExportFormats).GetAwaiter().GetResult();
            CheckExportSelection(Path.Combine(root, "export-selection"));
            CheckRetryUncertainty(Path.Combine(root, "retry-uncertainty"));
            CheckIndependentEml(Path.Combine(root, "eml"));
            CheckContacts(Path.Combine(root, "contacts"));
            CheckSearchFilters(Path.Combine(root, "search-filters"));
            CheckQuoteHeaderFont();
            CheckUnreadReminderBadge();
            CheckReminderActions();
            CheckIncrementalFlags();
            Task.Run(CheckFlagRetries).GetAwaiter().GetResult();
            CheckInstalledAppsRegistration();
            CheckMailtoParsing();
            CheckMailtoCompose(Path.Combine(root, "mailto-compose"));
            Task.Run(CheckMailtoActivation).GetAwaiter().GetResult();
            Task.Run(CheckRefreshDeadline).GetAwaiter().GetResult();
            CheckManualRefresh(Path.Combine(root, "refresh"));
            CheckManualRefresh(Path.Combine(root, "startup-refresh"), startup: true);
            CheckManualRefresh(Path.Combine(root, "failed-refresh"), fail: true);
            CheckRepeatedMailChecks(Path.Combine(root, "repeated-refresh"));
            Task.Run(CheckAccountConcurrency).GetAwaiter().GetResult();
            CheckCache();
            CheckFocusDuringHandshake(root);
            CheckArrivalTiming(Path.Combine(root, "arrivals"));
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
            var dropdown = new ComboBox { Text = "Editable" };
            buttons.Controls.Add(dropdown);
            confirmation.Controls.Add(buttons);
            ThemedPopup.ApplyTo(confirmation);
            Check(dropdown.FlatStyle == FlatStyle.Flat && dropdown.BackColor == buttons.Controls[0].BackColor &&
                dropdown.ForeColor == buttons.Controls[0].ForeColor && dropdown.DropDownStyle == ComboBoxStyle.DropDown &&
                dropdown.Text == "Editable", "Nested dialog dropdowns inherit the theme and retain editable text");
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
        var autoSave = new TaskCompletionSource<bool>();
        typeof(MailForm).GetField("composeAutoSaveTask", Instance)!.SetValue(form, autoSave.Task);
        Check((bool)typeof(MailForm).GetProperty("HasPendingShutdownWork", Instance)!.GetValue(form)!,
            "Shutdown waits for in-flight automatic draft persistence");
        autoSave.SetResult(true);
        var setBadge = typeof(MailForm).GetMethod("SetUnreadBadge", Instance)!;
        typeof(MailForm).GetMethod("OnMailWindowActivated", Instance)!.Invoke(form, null);
        setBadge.Invoke(form, [true]);
        Check(!(bool)typeof(MailForm).GetField("unreadBadgeVisible", Instance)!.GetValue(form)!,
            "Late background results cannot turn the red dot on after app activation");
        typeof(MailForm).GetField("unfocusedSince", Instance)!.SetValue(form, DateTimeOffset.UtcNow);
        typeof(MailForm).GetField("backgroundShutdown", Instance)!.SetValue(form, true);
        setBadge.Invoke(form, [true]);
        Check(!(bool)typeof(MailForm).GetField("unreadBadgeVisible", Instance)!.GetValue(form)!,
            "Background shutdown cannot display a new red dot");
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
                var body = (MailBodyEditor)Field("composeBody");
                body.InsertHtmlOrText("<p>Kind regards,<br><b>Shaun</b> <a href=\"mailto:shaun@example.test\">Email Shaun</a></p>");
                string signatureRtf = body.Rtf ?? "";
                string signatureText = body.GetVisibleText();
                bool promptSeen = false, editorEnabled = false;
                using (var promptTimer = new System.Windows.Forms.Timer { Interval = 50 })
                {
                    promptTimer.Tick += (_, _) =>
                    {
                        var prompt = Application.OpenForms.Cast<Form>().FirstOrDefault(window => window.Text == "Close draft");
                        if (prompt is null) return;
                        promptSeen = true;
                        editorEnabled = body.Enabled;
                        prompt.DialogResult = DialogResult.Cancel;
                        promptTimer.Stop();
                    };
                    promptTimer.Start();
                    await (Task)typeof(MailForm).GetMethod("LeaveComposeAsync", Instance)!.Invoke(form, null)!;
                }
                Check(promptSeen && editorEnabled && body.Enabled && body.Rtf == signatureRtf && body.GetVisibleText() == signatureText,
                    "The close prompt preserves the enabled rich-text renderer and Keep Editing retains the HTML signature");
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

    private static void CheckSentDraftCleanup(string folder, bool fail, bool readBeforeMove = false, bool sourceOpen = true)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "draft.db"));
        using var form = new MailForm(store);
        _ = form.Handle;
        var uiContext = new WindowsFormsSynchronizationContext();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        var starSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moved = new TaskCompletionSource<MessageMoveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool remoteRead = false, remoteStar = false;
        int flagCalls = 0, moveCalls = 0;
        var mailbox = new SlowCountsMailbox
        {
            FlagUpdateHandler = async (_, _, read, star, token) =>
            {
                flagCalls++;
                if (star is not null) { await starSaved.Task.WaitAsync(token); remoteStar = star.Value; }
                if (read is not null) remoteRead = read.Value;
            },
            DeleteHandler = (_, _, token) => { moveCalls++; return moved.Task.WaitAsync(token); }
        };
        mailbox.Completion.SetResult(new Dictionary<string, FolderCount>());
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.test", mailbox], null)!;
        var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
        accounts.Clear(); accounts.Add(account);
        var folderType = typeof(MailForm).GetNestedType("FolderEntry", BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(folderType, Instance, null, [account, "Drafts"], null)!;
        typeof(MailForm).GetField("selectedFolder", Instance)!.SetValue(form, entry);
        var mail = new MailSummary(Guid.NewGuid(), "Drafts", false, false, false, "Sent draft", "", DateTime.Now,
            "test@example.test", "reader@example.test", "", "");
        var grid = (DataGridView)typeof(MailForm).GetField("messages", Instance)!.GetValue(form)!;
        var row = (DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [mail])!;
        grid.Rows.Add(row); grid.CurrentCell = row.Cells[3]; row.Selected = true;
        typeof(MailForm).GetField("selectionMade", Instance)!.SetValue(form, true);
        var flag = (Task<bool>)typeof(MailForm).GetMethod("SaveMessageFlagAsync", Instance)!
            .Invoke(form, [entry, mailbox, row, mail, false, true])!;
        Task<bool>? readUpdate = null;
        if (readBeforeMove)
            readUpdate = (Task<bool>)typeof(MailForm).GetMethod("SaveMessageFlagAsync", Instance)!
                .Invoke(form, [entry, mailbox, row, (MailSummary)row.Tag!, true, true])!;
        var other = mail with { Id = Guid.NewGuid(), Folder = "Inbox", Subject = "Unrelated message" };
        if (!sourceOpen)
        {
            typeof(MailForm).GetField("selectedFolder", Instance)!.SetValue(form, null);
            grid.Rows.Clear();
            grid.Rows.Add((DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [other])!);
        }
        var draftType = typeof(MailForm).GetNestedType("EditingDraft", BindingFlags.NonPublic)!;
        var draft = Activator.CreateInstance(draftType, Instance, null, [account, mailbox, mail.Id, mail], null)!;
        var snapshot = typeof(MailForm).GetMethod("CaptureDraft", Instance)!.Invoke(form, null)!;
        var cleanup = (Task)typeof(MailForm).GetMethod("RemoveDraftAfterSend", Instance)!.Invoke(form, [draft, snapshot])!;
        Check(grid.Rows.Count == (sourceOpen ? 0 : 1) && !cleanup.IsCompleted && moveCalls == 0,
            "Sent draft cleanup is immediate and leaves unrelated folders unchanged while pending flags finish");
        if (readBeforeMove)
        {
            Application.DoEvents();
            Check(flagCalls == 1 && !readUpdate!.IsCompleted,
                "Read and star network updates for the same message are serialized before its move");
        }
        var blocked = (Task<bool>)typeof(MailForm).GetMethod("SaveMessageFlagAsync", Instance)!
            .Invoke(form, [entry, mailbox, row, (MailSummary)row.Tag!, true, true])!;
        Check(blocked.IsCompletedSuccessfully && !blocked.Result,
            "New flag changes do not race a message already pending a move");
        starSaved.SetResult();
        var watch = Stopwatch.StartNew();
        while (moveCalls == 0 && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        Check(moveCalls == 1 && remoteRead && remoteStar && flag.IsCompletedSuccessfully,
            "Pending flags complete and the sent draft is marked read before it moves to Trash");
        if (fail) moved.SetException(new IOException("Simulated move failure"));
        else moved.SetResult(new MessageMoveResult(true, new Dictionary<Guid, Guid> { [mail.Id] = Guid.NewGuid() }));
        watch.Restart();
        while (!cleanup.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        Check(cleanup.IsCompletedSuccessfully && ((Task<bool>)cleanup).Result == !fail,
            "Sent-draft cleanup reports its outcome separately from successful delivery");
        if (fail)
        {
            Check(grid.Rows.Count == 1 && grid.Rows[0].Tag is MailSummary restored && restored.Read == readBeforeMove &&
                restored.Star && remoteRead == readBeforeMove && remoteStar,
                "A failed Trash move restores the draft while preserving completed read and star changes");
        }
        else Check(grid.Rows.Count == (sourceOpen ? 0 : 1) && remoteRead && remoteStar &&
            (sourceOpen || ((MailSummary)grid.Rows[0].Tag!).Id == other.Id),
            "A successful sent-draft move keeps it read in Trash without changing an unrelated folder");
        Check(((System.Collections.IDictionary)typeof(MailForm).GetField("pendingMoves", Instance)!.GetValue(form)!).Count == 0,
            "Sent-draft cleanup releases pending move tracking");
        SynchronizationContext.SetSynchronizationContext(previousContext);
    }

    private static void CheckEditDraftFirstClick(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "draft.db"));
        using var form = new MailForm(store);
        _ = form.Handle;
        var mailbox = new SlowCountsMailbox { DraftCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.test", mailbox], null)!;
        var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
        accounts.Clear();
        accounts.Add(account);
        var folderType = typeof(MailForm).GetNestedType("FolderEntry", BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(folderType, Instance, null, [account, "Drafts"], null)!;
        typeof(MailForm).GetField("selectedFolder", Instance)!.SetValue(form, entry);
        typeof(MailForm).GetField("showingCachedFolder", Instance)!.SetValue(form, true);
        var mail = new MailSummary(Guid.NewGuid(), "Drafts", true, false, false, "First click draft", "", DateTime.Now,
            "test@example.test", "reader@example.test", "", "");
        var grid = (DataGridView)typeof(MailForm).GetField("messages", Instance)!.GetValue(form)!;
        var row = (DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [mail])!;
        grid.Rows.Add(row);
        grid.CurrentCell = row.Cells[3];
        row.Selected = true;
        typeof(MailForm).GetField("previewContent", Instance)!.SetValue(form,
            new MailContent("Draft body", "<html><body><a href='https://example.test/first'>First hyperlink</a><p>Draft body</p></body></html>"));
        typeof(MailForm).GetMethod("PopOutPreview", Instance)!.Invoke(form, [mail, null, null]);
        var preview = ((System.Collections.IEnumerable)typeof(MailForm).GetField("previewWindows", Instance)!.GetValue(form)!).Cast<Form>().Single();
        var actions = (FlowLayoutPanel)preview.GetType().GetField("actions", Instance)!.GetValue(preview)!;
        var edit = actions.Controls.OfType<Button>().Single(button => button.Tag as string == "Edit Draft");
        var watch = Stopwatch.StartNew();
        while (!edit.Enabled && watch.Elapsed < TimeSpan.FromSeconds(15)) Application.DoEvents();
        Check(edit.Enabled, "A cached draft preview enables Edit Draft before a folder reload");
        // The main selection can change while the preview remains open.
        typeof(MailForm).GetField("selectedFolder", Instance)!.SetValue(form, null);
        var uiContext = new WindowsFormsSynchronizationContext();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        edit.Focus();
        edit.PerformClick();
        watch.Restart();
        while (mailbox.DraftLoads == 0 && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        Check(mailbox.DraftLoads == 1 && !preview.IsDisposed,
            "The first Edit Draft click loads the captured draft despite cached or changed main selection");
        Check(preview.ActiveControl is TextBox && !edit.Enabled,
            "Loading a draft keeps focus on a header instead of a hyperlink");
        mailbox.DraftCompletion.SetResult(new OutgoingMail("test@example.test", "", "reader@example.test", "",
            "First click draft", "Draft body"));
        watch.Restart();
        while (!preview.IsDisposed && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        var editor = (Form?)typeof(MailForm).GetField("composeWindow", Instance)!.GetValue(form);
        var subject = (TextBox)typeof(MailForm).GetField("composeSubject", Instance)!.GetValue(form)!;
        Check(preview.IsDisposed && editor is { Visible: true } && subject.Text == "First click draft" && mailbox.DraftLoads == 1,
            "One Edit Draft click opens New Mail and closes the draft preview after loading");
        SynchronizationContext.SetSynchronizationContext(previousContext);
    }

    private static void CheckComposeScrolling(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "compose.db"));
        using var form = new MailForm(store);
        using var window = (Form)typeof(MailForm).GetMethod("CreateComposeWindow", Instance)!.Invoke(form, null)!;
        window.WindowState = FormWindowState.Normal;
        window.ClientSize = new Size(800, 500);
        var page = (Panel)typeof(MailForm).GetField("composePage", Instance)!.GetValue(form)!;
        page.Visible = true;
        window.Show();
        Application.DoEvents();
        var scroll = page.Controls.OfType<Panel>().Single(control => control.AutoScroll);
        var fields = scroll.Controls.OfType<TableLayoutPanel>().Single();
        var heading = fields.Controls.OfType<Label>().Single(control => control.Text == "New Mail");
        var help = fields.Controls.OfType<Label>().Single(control => control.Text.StartsWith("Separate multiple addresses"));
        scroll.AutoScrollPosition = Point.Empty;
        var before = help.PointToScreen(Point.Empty);
        scroll.AutoScrollPosition = new Point(0, 180);
        Application.DoEvents();
        int viewportTop = scroll.PointToScreen(Point.Empty).Y;
        Check(scroll.AutoScrollPosition.Y < 0 && help.PointToScreen(Point.Empty).Y < before.Y &&
            heading.PointToScreen(new Point(0, heading.Height)).Y <= viewportTop &&
            help.PointToScreen(new Point(0, help.Height)).Y <= viewportTop,
            "New Mail heading and address help scroll out of view with the form fields");
    }

    private static void CheckShutdownWindow(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "shutdown.db"));
        using var form = new MailForm(store) { Opacity = 0 };
        form.Show();
        Application.DoEvents();
        Control Field(string name) => (Control)typeof(MailForm).GetField(name, Instance)!.GetValue(form)!;
        ((Button)Field("backToMail")).PerformClick();
        Check(Field("mailLayout").Visible && !Field("settingsPage").Visible, "Back returns from Settings to mail");
        ((Button)Field("settings")).PerformClick();
        Check(Field("settingsPage").Visible, "Settings is visible before closing the window");
        nint handle = form.Handle;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(MailForm).GetField("responseFlagCompletion", Instance)!.SetValue(form, pending.Task);
        form.Close();
        var shutdown = (Task)typeof(MailForm).GetField("backgroundShutdownCompletion", Instance)!.GetValue(form)!;
        var watch = Stopwatch.StartNew();
        while (!(bool)typeof(MailForm).GetProperty("HasPendingShutdownWork", Instance)!.GetValue(form)! &&
            watch.Elapsed < TimeSpan.FromSeconds(1)) Application.DoEvents();
        Application.DoEvents();
        Check(!form.Visible && !shutdown.IsCompleted && form.Handle == handle && form.ShowInTaskbar,
            "Background shutdown keeps the hidden window handle instead of recreating it");
        pending.SetResult();
        watch.Restart();
        while (!shutdown.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(10)) Application.DoEvents();
        Check(shutdown.IsCompletedSuccessfully && form.IsDisposed,
            "Shutdown drains pending work and closes the hidden window");
    }

    private static void CheckContacts(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "contacts.db");
        using var store = new LocalDatabase(path);
        store.LoadAccounts();
        var account = Guid.NewGuid();
        store.SaveAccounts([new AccountSettings(account, "Alex", "alex@example.com", "", "", "",
            "imap.example.test", 993, "alex", false, "smtp.example.test", 465, "alex", false,
            true, 0, "Alex", true, true, true, true, false)], []);
        store.SaveKnownAddresses(account, "contacts", ["legacy@example.test"]);
        Sql(path, "ALTER TABLE known_addresses DROP COLUMN name_seen");
        Sql(path, "ALTER TABLE known_addresses DROP COLUMN company_seen");
        Sql(path, "ALTER TABLE known_addresses DROP COLUMN name_source");
        Sql(path, "ALTER TABLE known_addresses DROP COLUMN company_source");
        Sql(path, "DROP TABLE protocol_settings");
        Sql(path, "DROP TABLE protocol_actions");
        Sql(path, "ALTER TABLE known_addresses DROP COLUMN name");
        Sql(path, "ALTER TABLE known_addresses DROP COLUMN company");
        Sql(path, "ALTER TABLE accounts DROP COLUMN sender_name");
        Sql(path, "PRAGMA user_version=21");
        SqliteConnection.ClearAllPools();
        store.LoadAccounts();
        Check(store.FindKnownAddresses(account, "contacts", "legacy").Single() == "legacy@example.test",
            "Contact schema migration preserves existing addresses");
        using var message = MimeKit.MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(
            "From: \"Doe, Jane\" <jane@example.test>\r\nTo: Alex Reader <alex@example.com>\r\n" +
            "Cc: Other Person <other@example.test>\r\nOrganization: Example Company\r\nSubject: Contacts\r\n\r\nHello")));
        var contacts = MailContact.FromHeaders(message.From, message.To, message.Cc, message.Bcc, message.ReplyTo, message.Headers);
        Check(contacts.Single(contact => contact.Address == "jane@example.test") ==
            new MailContact("jane@example.test", "Doe, Jane", "Example Company") &&
            contacts.Single(contact => contact.Address == "other@example.test").Company == "",
            "Header names and organization are captured without assigning the sender company to recipients");
        var mail = new MailSummary(Guid.NewGuid(), "Inbox", true, false, false, "Contacts", "", DateTime.Now,
            "jane@example.test", "alex@example.com", "other@example.test", "", Contacts: contacts);
        store.SaveFolderCache(account, "Inbox", "contacts", [mail]);
        var cached = store.LoadFolderCache(account, "Inbox", "contacts").Single();
        Check(cached.Contacts!.SequenceEqual(contacts) && cached.DescribeAddresses("jane@example.test") ==
            "Doe, Jane <jane@example.test> — Example Company" && cached.ContactToolTip.Contains("Other Person"),
            "Cached correspondents and address tooltips preserve email, name and company");
        using (var form = new MailForm(new LocalDatabase(Path.Combine(folder, "contact-ui.db"))))
        {
            var row = (DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [cached])!;
            Check(row.Cells[4].Value!.ToString() == cached.GetCorrespondentAddresses() &&
                row.Cells[4].ToolTipText.Contains("Doe, Jane <jane@example.test> — Example Company") &&
                row.Cells[4].ToolTipText.Contains("Other Person"),
                "Correspondents shows only addresses while its tooltip includes names and companies");
        }
        Check(store.FindKnownAddresses(account, "contacts", "DOE").Single() == "jane@example.test" &&
            store.FindKnownAddresses(account, "contacts", "ample Comp").Single() == "jane@example.test" &&
            store.FindKnownAddresses(account, "contacts", "@example.test").Count == 3,
            "Autocomplete searches anywhere in addresses, names and companies without case sensitivity");
        var incomplete = mail with { Contacts = [new MailContact("jane@example.test", Company: "Message Company")] };
        var knownContacts = store.FindKnownContacts(account, "contacts", "")
            .ToDictionary(contact => contact.Address, StringComparer.OrdinalIgnoreCase);
        var enriched = incomplete with { Contacts = incomplete.TooltipContacts(knownContacts) };
        Check(enriched.ContactToolTip.Contains("Doe, Jane <jane@example.test> — Message Company") &&
            enriched.ContactToolTip.Contains("Other Person <other@example.test>") &&
            incomplete.Contacts![0].Name == "",
            "Partial message contacts use saved names without hiding other recipients or changing the message metadata");
        var namedHeaders = incomplete with { FromAddress = "Current Name <jane@example.test>" };
        Check(namedHeaders.TooltipContacts(knownContacts).Single(contact => contact.Address == "jane@example.test").Name == "Current Name",
            "A name present in the message headers takes precedence over a saved fallback name");
        using (var uiStore = new LocalDatabase(Path.Combine(folder, "contact-fallback-ui.db")))
        using (var form = new MailForm(uiStore))
        {
            _ = form.Handle;
            var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
            var uiAccount = Activator.CreateInstance(accountType, Instance, null, ["Test", "reader@example.test", null], null)!;
            string uiKey = (string)accountType.GetMethod("ConnectionKey")!.Invoke(uiAccount, null)!;
            var uiId = (Guid)accountType.GetProperty("Id")!.GetValue(uiAccount)!;
            uiStore.SaveAccounts([store.LoadAccounts().Single(item => item.Id == account) with { Id = uiId }], []);
            uiStore.SaveKnownContacts(uiId, uiKey, contacts);
            var entryType = typeof(MailForm).GetNestedType("FolderEntry", BindingFlags.NonPublic)!;
            var entry = Activator.CreateInstance(entryType, Instance, null, [uiAccount, "Inbox"], null)!;
            typeof(MailForm).GetField("selectedFolder", Instance)!.SetValue(form, entry);
            var load = (Task)typeof(MailForm).GetMethod("LoadTooltipContactsAsync", Instance)!.Invoke(form, [uiAccount, CancellationToken.None])!;
            var wait = Stopwatch.StartNew();
            while (!load.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
            Check(load.IsCompletedSuccessfully, "Saved tooltip contacts load for the selected account");
            var row = (DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [incomplete])!;
            Check(row.Cells[4].ToolTipText.Contains("Doe, Jane") && row.Cells[4].ToolTipText.Contains("Other Person") &&
                !row.Cells[4].Value!.ToString()!.Contains("Doe, Jane"),
                "Correspondents tooltips recover saved names while the column still shows only addresses");
            typeof(MailForm).GetMethod("RefreshPreviewDetails", Instance)!.Invoke(form, [incomplete, entry, null]);
            var details = (TextBox)typeof(MailForm).GetField("previewDetails", Instance)!.GetValue(form)!;
            var hints = (ToolTip)details.GetType().GetField("contactHints", Instance)!.GetValue(details)!;
            Check(hints.GetToolTip(details)?.Contains("Doe, Jane") == true,
                "Preview address tooltips also recover saved contact names");
            var anotherAccount = Activator.CreateInstance(accountType, Instance, null, ["Other", "other-account@example.test", null], null)!;
            var separate = (MailSummary)typeof(MailForm).GetMethod("WithTooltipContacts", Instance)!.Invoke(form, [incomplete, anotherAccount])!;
            Check(!separate.ContactToolTip.Contains("Doe, Jane"), "Saved tooltip names cannot leak across accounts");
        }
        store.SaveKnownAddresses(account, "contacts", ["jane@example.test"]);
        Check(store.FindKnownContacts(account, "contacts", "Jane").Single().Company == "Example Company",
            "Learning a bare email address preserves its existing contact details");
        Check(store.FindKnownAddresses(account, "other-connection", "Jane").Count == 0 &&
            store.FindKnownAddresses(Guid.NewGuid(), "contacts", "Jane").Count == 0 &&
            store.FindKnownAddresses(account, "contacts", "%").Count == 0,
            "Contact lookups stay scoped to the account and treat wildcard characters literally");
        using var host = new Form();
        using var field = new TextBox { Text = "Jane", SelectionStart = 4 };
        host.Controls.Add(field);
        var autocomplete = new RecipientAutocomplete(host, store, field);
        typeof(RecipientAutocomplete).GetField("activeField", Instance)!.SetValue(autocomplete, field);
        var suggestions = (ListBox)typeof(RecipientAutocomplete).GetField("suggestions", Instance)!.GetValue(autocomplete)!;
        suggestions.Items.Add(contacts[0]);
        typeof(RecipientAutocomplete).GetMethod("Accept", Instance)!.Invoke(autocomplete, [0]);
        Check(field.Text == "jane@example.test; ", "Accepting a name lookup inserts only the email address");
        Check(MailContact.Parse("\"Doe, Jane\" <jane@example.test>; Other Person <other@example.test>")
            .Select(contact => contact.Address).SequenceEqual(["jane@example.test", "other@example.test"]),
            "Contact parsing supports quoted names and semicolon-separated recipients");
        store.SaveKnownContacts(account, "contacts", Enumerable.Range(0, 40)
            .Select(index => new MailContact($"a{index:00}-midrank@example.test"))
            .Concat([new MailContact("rankfirst@example.test"), new MailContact("z-name@example.test", "Rank Name"),
                new MailContact("a-company@example.test", Company: "Rank Company")]));
        var ranked = store.FindKnownContacts(account, "contacts", "RANK");
        Check(ranked.Count == 43 && ranked[0].Address == "rankfirst@example.test" &&
            ranked.Skip(1).Take(40).All(contact => contact.Address.Contains("midrank")) &&
            ranked[41].Address == "z-name@example.test" && ranked[42].Address == "a-company@example.test",
            "Email prefixes and other email matches rank ahead of name and company matches without truncating results");
        store.SaveKnownContacts(account, "contacts", [new MailContact("admin.systemxyz@company.com", "Shaun"),
            new MailContact("shaun@company.com", "Shaun"), new MailContact("team.shaun@company.com")]);
        Check(store.FindKnownContacts(account, "contacts", "SHAUN").Select(contact => contact.Address)
            .SequenceEqual(["shaun@company.com", "team.shaun@company.com", "admin.systemxyz@company.com"]),
            "Email matches precede name-only matches even when both contacts share the same name");
        autocomplete.SetAccount(account, "contacts");
        field.Text = "RANK";
        field.SelectionStart = field.TextLength;
        var previousContext = SynchronizationContext.Current;
        var uiContext = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(uiContext);
        host.Show();
        host.Activate();
        field.Focus();
        SynchronizationContext.SetSynchronizationContext(uiContext);
        var update = (Task)typeof(RecipientAutocomplete).GetMethod("UpdateAsync", Instance)!.Invoke(autocomplete, [field])!;
        var watch = Stopwatch.StartNew();
        while (!update.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        Check(update.IsCompletedSuccessfully && suggestions.Visible && suggestions.Items.Count == 43 &&
            suggestions.Height >= 7 * suggestions.ItemHeight && suggestions.Height < 10 * suggestions.ItemHeight,
            "Autocomplete retains all matching suggestions in a compact scrollable list");
        for (int index = 1; index < suggestions.Items.Count; index++)
            typeof(RecipientAutocomplete).GetMethod("HandleKey", Instance)!.Invoke(autocomplete, [field, new KeyEventArgs(Keys.Down)]);
        Check(suggestions.SelectedIndex == 42 && suggestions.TopIndex > 0,
            "Keyboard navigation scrolls to suggestions beyond the first eight");
        void UpdateSuggestions(string text)
        {
            field.Focus();
            field.Text = text;
            field.SelectionStart = field.TextLength;
            SynchronizationContext.SetSynchronizationContext(uiContext);
            var pending = (Task)typeof(RecipientAutocomplete).GetMethod("UpdateAsync", Instance)!.Invoke(autocomplete, [field])!;
            watch.Restart();
            while (!pending.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
            Check(pending.IsCompletedSuccessfully, "Autocomplete lookup completes");
        }
        void Key(Control control, Keys key) => typeof(Control).GetMethod("OnKeyDown", Instance)!
            .Invoke(control, [new KeyEventArgs(key)]);
        UpdateSuggestions("Rank ");
        Check(suggestions.Visible && suggestions.Items.Count == 2,
            "A space remains part of the query and continues matching names and companies");
        UpdateSuggestions("Rank Name");
        Check(suggestions.Visible && ((MailContact)suggestions.Items[0]).Address == "z-name@example.test",
            "Autocomplete matches a full name containing spaces");
        Key(field, Keys.Enter);
        Check(field.Text == "z-name@example.test; " && !suggestions.Visible,
            "Enter in the address field accepts only the selected email address");
        UpdateSuggestions("Example Company");
        Check(suggestions.Visible && ((MailContact)suggestions.Items[0]).Address == "jane@example.test",
            "Autocomplete matches a company containing spaces");
        UpdateSuggestions("Rank");
        suggestions.Focus();
        Application.DoEvents();
        Key(suggestions, Keys.Down);
        Check(suggestions.SelectedIndex == 1, "Down moves selection when the suggestion list has focus");
        Key(suggestions, Keys.Up);
        Check(suggestions.SelectedIndex == 0, "Up moves selection when the suggestion list has focus");
        Key(suggestions, Keys.Enter);
        Check(field.Text == "rankfirst@example.test; " && !suggestions.Visible && field.Focused,
            "Enter accepts a suggestion after scrolling or focusing the list");
        foreach (char delimiter in new[] { ',', ';' })
        {
            UpdateSuggestions("Rank Name");
            var press = new KeyPressEventArgs(delimiter);
            typeof(Control).GetMethod("OnKeyPress", Instance)!.Invoke(field, [press]);
            Check(!press.Handled && !suggestions.Visible, "A recipient separator dismisses suggestions without accepting one");
            field.SelectedText = delimiter.ToString();
            Application.DoEvents();
            Check(!suggestions.Visible && field.Text == "Rank Name" + delimiter,
                "Typing a separator keeps the entered text and finishes the current lookup");
        }
        UpdateSuggestions("Rank");
        suggestions.Focus();
        Key(suggestions, Keys.Escape);
        Application.DoEvents();
        Check(field.Focused && !suggestions.Visible, "Escape from the suggestion list restores address focus without restarting autocomplete");
        UpdateSuggestions("Rank");
        Key(field, Keys.Escape);
        Check(!suggestions.Visible && field.Text == "Rank", "Escape dismisses autocomplete without changing the entered text");
        field.Text = "Rank Name";
        field.SelectionStart = field.TextLength;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        var inFlight = (Task)typeof(RecipientAutocomplete).GetMethod("UpdateAsync", Instance)!.Invoke(autocomplete, [field])!;
        Key(field, Keys.Escape);
        watch.Restart();
        while (!inFlight.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        Check(inFlight.IsCompletedSuccessfully && !suggestions.Visible,
            "Escape cancels pending lookups so dismissed suggestions do not reappear");
        SynchronizationContext.SetSynchronizationContext(previousContext);
    }

    private static void CheckSearchFilters(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "search.db"));
        store.LoadAccounts();
        var account = Guid.NewGuid();
        var settings = new AccountSettings(account, "Alex", "alex@example.com", "", "", "",
            "imap.example.test", 993, "alex", false, "smtp.example.test", 465, "alex", false,
            true, 0, "Alex", true, true, true, true, false);
        var other = settings with { Id = Guid.NewGuid(), Email = "other@example.com", Position = 1 };
        store.SaveAccounts([settings, other], []);
        var exact = new MailSummary(Guid.NewGuid(), "Sent", true, false, false, "Re: Project update", "Sam",
            new DateTime(2026, 11, 15), "alex@example.com", "sam@example.com", "other@example.com", "reply@example.com");
        var bodyOnly = exact with { Id = Guid.NewGuid(), Subject = "Something else" };
        var differentSender = exact with { Id = Guid.NewGuid(), FromAddress = "someone@example.com" };
        var earlier = exact with { Id = Guid.NewGuid(), Date = new DateTime(2026, 10, 31) };
        var later = exact with { Id = Guid.NewGuid(), Date = new DateTime(2026, 12, 1) };
        store.SaveFolderCache(account, "Sent", "search", [exact, bodyOnly, differentSender, earlier, later]);
        store.SaveMessageBody(account, "Sent", "search", bodyOnly.Id, new MailContent("Project update"));
        var opened = new MailContent("Opened", InlineImages: [], AttachmentList: []);
        store.SaveMessageBody(account, "Sent", "search", exact.Id, opened, completePreview: true);
        store.SaveMessageBodies(account, "Sent", "search", [(exact.Id, opened with { Body = "Background" })],
            onlyIfMissing: true, completePreview: true);
        Check(store.GetCachedMessageBodies(account, "Sent", "search").SetEquals([exact.Id]) &&
            store.LoadMessageBody(account, "Sent", "search", exact.Id) is { Body: "Opened", AttachmentList.Count: 0 },
            "Complete plain text previews survive a late background save and partial bodies remain eligible");
        Sql(Path.Combine(folder, "search.db"), "UPDATE message_body_cache SET inline_images = NULL");
        Check(store.GetCachedMessageBodies(account, "Sent", "search").SetEquals([exact.Id]) &&
            store.LoadMessageBody(account, "Sent", "search", exact.Id) is { InlineImages: null, Body: "Opened" },
            "Evicted previews skip background downloads while remaining refreshable on demand");
        store.SaveMessageBody(account, "Sent", "search", exact.Id, opened, completePreview: true);
        store.RememberUnpackedFiles(account, "Sent", "search", exact.Id);
        Check(store.LoadBodyExcerpt(account, "Sent", "search", exact.Id) == "Opened" &&
            store.LoadBodyExcerpt(account, "Inbox", "search", exact.Id) is null &&
            store.LoadBodyExcerpt(account, "Sent", "old-key", exact.Id) is null &&
            store.LoadBodyExcerpt(other.Id, "Sent", "search", exact.Id) is null,
            "Hover previews use only the matching account, folder and connection");
        Check(MailForm.SearchExcerpt("  Hi\r\n\tAlex & Sam  ") == "Hi Alex & Sam" &&
            MailForm.SearchExcerpt(" \r\n ") == "", "Search previews collapse whitespace and preserve short messages");
        string prefix = new string('x', 490);
        string imports = string.Concat(Enumerable.Repeat("@import url('https://example.org/fonts.css');\n", 120));
        Check(MailForm.SearchExcerpt(imports + "/* layout */ body { margin:0 } @media screen { .card { width:100% } } Hello Sam") == "Hello Sam" &&
            MailForm.SearchExcerpt("@IMPORT \"fonts.css\"; @font-face { font-family:Test; }") == "" &&
            MailForm.SearchExcerpt("@import url('https://example.org/incomplete") == "",
            "Search previews skip long CSS prefixes and suppress stylesheet-only excerpts");
        Check(MailForm.SearchExcerpt("<html><head><style>@import url('font');</style></head><body><p>Tea &amp; coffee</p></body></html>") == "Tea & coffee" &&
            MailForm.SearchExcerpt("A reminder for {name} about @import and <sam@example.org>") == "A reminder for {name} about @import and <sam@example.org>",
            "Search previews extract visible HTML and preserve ordinary plain text");
        Check(MailForm.SearchExcerpt(prefix + " another-long-word") == prefix + "…" &&
            MailForm.SearchExcerpt(new string('x', 499) + "📧") == new string('x', 499) + "…",
            "Long search previews end at a nearby word boundary and never split a surrogate pair");
        Check(store.UnpackedFiles(account, "Sent", "search").SequenceEqual([exact.Id]) &&
            !store.UnpackedFiles(account, "Sent", "other").Any() && !store.UnpackedFiles(other.Id, "Sent", "search").Any(),
            "Resolved paperclips persist for the matching account, folder and connection");
        var ids = store.SearchFolderCache(account, "Sent", "search",
            "from:alex@example.com to:sam@example.com subject:\"Project update\" after:2026-11-01 before:2026-12-01", CancellationToken.None);
        Check(ids.Select(mail => mail.Id).SequenceEqual([exact.Id]), "Combined sender, recipient, exact subject and dates match only qualifying cached emails");
        Check(store.SearchFolderCache(account, "Sent", "search", "\"Project update\"", CancellationToken.None).Any(mail => mail.Id == bodyOnly.Id),
            "General phrase search can match the body while subject filters cannot");
        var custom = exact with { Id = Guid.NewGuid(), Folder = "Projects/Active" };
        store.SaveFolderCache(account, custom.Folder, "search", [custom]);
        store.SaveFolderCache(other.Id, "Inbox", "search", [exact with { Id = Guid.NewGuid(), Folder = "Inbox" }]);
        store.SaveFolderCache(account, "Trash", "old-key", [exact with { Id = Guid.NewGuid(), Folder = "Trash" }]);
        Task.Run(async () =>
        {
            var counts = new Dictionary<string, FolderCount> { [custom.Folder] = new(0, 1, "Active") };
            var found = new List<Guid>();
            var visited = new List<string>();
            bool serverPhase = false;
            await foreach (var batch in MailForm.SearchAccountAsync(account, "search", counts, store, null,
                "from:alex@example.com \"Project update\" date:2026-11-15", (_, live) => serverPhase |= live, CancellationToken.None))
            {
                visited.Add(batch.Title);
                found.AddRange(batch.Matches.Select(mail => mail.Id));
            }
            Check(!serverPhase, "Offline Search All stays in the cache phase");
            Check(visited.SequenceEqual(["Inbox", "Sent", "Drafts", "Archive", "Trash", "Active"]) &&
                found.Count == 3 && found.ToHashSet().SetEquals([exact.Id, bodyOnly.Id, custom.Id]),
                "Search All includes custom folders and body matches only for the current account and connection");

            var slow = new SlowCountsMailbox();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var batches = new List<MailForm.SearchBatch>();
            await foreach (var batch in MailForm.SearchAccountAsync(account, "search", counts, store, slow,
                "\"Project update\"", (_, _) => { }, timeout.Token, slow.Completion.Task))
            {
                batches.Add(batch);
                if (batch.Folder == custom.Folder)
                    slow.Completion.TrySetResult(counts);
            }
            Check(batches.Count == 12 && batches[5].Matches.Single().Id == custom.Id &&
                batches.Skip(6).All(batch => !batch.Failed && batch.Matches.Count == 0),
                "Cached results across all folders precede slow discovery and live results replace stale hits");
        }).GetAwaiter().GetResult();
        using (var dialog = new Form { Padding = new Padding(12), ClientSize = new Size(900, 520) })
        {
            var (input, _, results, _, toggle, _) = MailForm.BuildSearchAllControls(dialog);
            _ = results.Handle;
            var middle = new ListViewItem(custom.Subject) { Tag = custom };
            results.BeginUpdate();
            results.Items.AddRange(new[] { new ListViewItem(earlier.Subject) { Tag = earlier },
                new ListViewItem(later.Subject) { Tag = later } });
            results.EndUpdate();
            results.Items[1].Selected = true;
            results.BeginUpdate();
            results.Items.AddRange(new[] { middle });
            results.EndUpdate();
            Check(results.Items.Cast<ListViewItem>().Select(item => item.Tag).SequenceEqual([later, custom, earlier])
                && results.Items[2].Selected, "Search All interleaves folders newest first and retains selection");
            void ClickHeader(int column) => typeof(ListView).GetMethod("OnColumnClick", Instance)!
                .Invoke(results, [new ColumnClickEventArgs(column)]);
            MailSummary FirstResult() => (MailSummary)results.Items[0].Tag!;
            ClickHeader(3);
            Check(FirstResult() == earlier, "Clicking Date switches to oldest first");
            results.Items.Clear();
            results.Items.Add(new ListViewItem(new[] { "Zulu", "Alex", "Sent", "" }) { Tag = earlier });
            results.Items.Add(new ListViewItem(new[] { "alpha", "Sam", "Inbox", "" }) { Tag = later });
            foreach (int column in new[] { 0, 1, 2 })
            {
                ClickHeader(column);
                Check(FirstResult() == (column == 1 ? earlier : later), $"{results.Columns[column].Text} sorts A to Z");
                ClickHeader(column);
                Check(FirstResult() == (column == 1 ? later : earlier), $"{results.Columns[column].Text} reverses on a second click");
            }
            results.Items.Add(new ListViewItem(new[] { "Beta", "Ben", "Trash", "" }) { Tag = custom });
            Check(FirstResult() == custom, "New results respect the selected folder sort");
            ClickHeader(3);
            Check(FirstResult() == later, "Returning to Date restores newest first");
            var retained = results.Items[0];
            retained.Selected = true;
            var refreshed = later with { Subject = "Updated", CorrespondentName = "New sender", Date = earlier.Date.AddDays(-1) };
            Check(MailForm.RefreshSearchRow(retained, refreshed, "Renamed"), "Search All detects refreshed metadata");
            results.Sort();
            Check(retained.Selected && retained.Index == 2 && ReferenceEquals(retained.Tag, refreshed) &&
                retained.Text == "Updated" && retained.SubItems[1].Text == "New sender" &&
                retained.SubItems[2].Text == "Renamed" && retained.SubItems[3].Text == refreshed.Date.ToString("g"),
                "Confirmed search rows update labels, sort order and preview data without losing selection");
            foreach (int width in new[] { 900, 550, 1150 })
            {
                dialog.ClientSize = new Size(width, 520);
                var field = input.Parent!;
                Check(field.Top == toggle.Top && field.Bottom == toggle.Bottom && field.Right == toggle.Left &&
                    toggle.Right == toggle.Parent!.ClientSize.Width &&
                    toggle.Parent.Bottom == results.Top && toggle.Bottom < toggle.Parent.Height &&
                    results.Columns.Cast<ColumnHeader>().Sum(column => column.Width) == results.ClientSize.Width,
                    $"Search All aligns the field and button and fills the results width at {width}px");
            }
        }
        using (var form = new MailForm(store))
        {
            _ = form.Handle;
            var searchBox = (TextBox)typeof(MailForm).GetField("search", Instance)!.GetValue(form)!;
            var exactButton = (CheckBox)typeof(MailForm).GetField("exact", Instance)!.GetValue(form)!;
            void ToggleExact() => typeof(CheckBox).GetMethod("OnClick", Instance)!.Invoke(exactButton, [EventArgs.Empty]);
            ToggleExact();
            Check(exactButton.Checked && searchBox.Text == "\"\"" && searchBox.SelectionStart == 1,
                "Exact places the caret inside an empty phrase");
            ToggleExact();
            Check(!exactButton.Checked && searchBox.TextLength == 0, "Exact removes empty quotes without nesting them");
            searchBox.Text = "annual leave";
            searchBox.Select(4, 0);
            ToggleExact();
            Check(searchBox.Text == "\"annual leave\"" && searchBox.SelectionStart == 5,
                "Exact keeps the caret inside the same word after adding quotes");
            ToggleExact();
            Check(searchBox.SelectionStart == 4, "Removing quotes restores the caret inside the word");
            searchBox.Select(searchBox.TextLength, 0);
            ToggleExact();
            Check(searchBox.SelectionStart == searchBox.TextLength - 1, "Exact keeps the end caret inside the closing quote");
            searchBox.Clear();
            var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
            var entryType = typeof(MailForm).GetNestedType("FolderEntry", BindingFlags.NonPublic)!;
            var inbox = Activator.CreateInstance(entryType, Instance, null, [accounts[0], "Inbox"], null)!;
            var selection = typeof(MailForm).GetField("selectedFolder", Instance)!;
            selection.SetValue(form, inbox);
            typeof(MailForm).GetMethod("ShowAccountSearch", Instance)!.Invoke(form, null);
            var searchWindow = form.OwnedForms.Single(window => window.Text.StartsWith("Search All"));
            var list = searchWindow.Controls.OfType<ListView>().Single();
            var bar = searchWindow.Controls.OfType<Panel>().Single(panel => panel.Dock == DockStyle.Top);
            var input = bar.Controls.OfType<Panel>().Single().Controls.OfType<TextBox>().Single();
            var toggle = bar.Controls.OfType<CheckBox>().Single();
            var clear = bar.Controls.OfType<Button>().Single(button => button.Text == "Clear search");
            input.Text = "annual leave";
            input.Select(7, 5);
            typeof(CheckBox).GetMethod("OnClick", Instance)!.Invoke(toggle, [EventArgs.Empty]);
            Check(toggle.Checked && input.Text == "\"annual leave\"" && input.SelectedText == "leave" &&
                clear.Visible && input.Parent!.Right == clear.Left && clear.Right == toggle.Left,
                "Search All preserves selected text and shows adjacent Clear search and Exact buttons");
            list.Items.Add(new ListViewItem("Old match") { Tag = exact });
            clear.PerformClick();
            Check(!toggle.Checked && !clear.Visible && input.TextLength == 0 && list.Items.Count == 0 &&
                input.Parent!.Right == toggle.Left, "Clear search resets Search All and reclaims the button width");
            var accountStop = searchWindow.Controls.OfType<Panel>().Single(panel => panel.Dock == DockStyle.Bottom)
                .Controls.OfType<Button>().Single();
            Check(!accountStop.Visible && searchWindow.AcceptButton is null &&
                !bar.Controls.OfType<Button>().Any(button => button.Text == "Search"),
                "Idle Search All has no Search button or visible Stop button");
            var uiAccount = accounts[0]!;
            var accountType = uiAccount.GetType();
            var accountId = (Guid)accountType.GetProperty("Id")!.GetValue(uiAccount)!;
            var connectionKey = (string)accountType.GetMethod("ConnectionKey")!.Invoke(uiAccount, null)!;
            store.SaveFolderCache(accountId, "Inbox", connectionKey,
                [exact with { Folder = "Inbox", Subject = "Annual leave" }]);
            var requests = new List<(string Query, CancellationToken Token)>();
            var hoverRequests = new List<CancellationToken>();
            var slowMailbox = new SlowCountsMailbox
            {
                ContentHandler = async token =>
                {
                    hoverRequests.Add(token);
                    await Task.Delay(Timeout.Infinite, token);
                    return new MailContent("");
                },
                ListHandler = async (query, token) =>
                {
                    requests.Add((query, token));
                    await Task.Delay(Timeout.Infinite, token);
                    return [];
                }
            };
            slowMailbox.Completion.SetResult(new Dictionary<string, FolderCount>());
            accountType.GetProperty("Mailbox")!.SetValue(uiAccount, slowMailbox);
            void WaitForRequest(int count)
            {
                var watch = Stopwatch.StartNew();
                while (requests.Count < count && watch.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
            }
            input.Text = "annual";
            input.Text = "annual leave";
            Check(!accountStop.Visible, "Search All hides Stop while typing");
            WaitForRequest(1);
            Check(requests.Count == 1 && requests[0].Query == "annual leave" && !input.ReadOnly &&
                accountStop.Visible && list.Items.Count == 1 && list.Items[0].Text == "Annual leave",
                "Typing searches only the latest query and shows cached results while the server is pending");
            void HoverResult()
            {
                int count = hoverRequests.Count;
                var row = list.Items[0].Bounds;
                typeof(ListView).GetMethod("OnMouseMove", Instance)!.Invoke(list,
                    [new MouseEventArgs(MouseButtons.None, 0, row.Left + 5, row.Top + 5, 0)]);
                var watch = Stopwatch.StartNew();
                while (hoverRequests.Count == count && watch.ElapsedMilliseconds < SystemInformation.MouseHoverTime + 3000)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                Check(hoverRequests.Count == count + 1, "Hovering a result requests its uncached body");
            }
            var originalTheme = ThemedPopup.UseDarkTheme;
            try
            {
                ThemedPopup.UseDarkTheme = false;
                ThemedPopup.RefreshColors(searchWindow);
                HoverResult();
                typeof(ListView).GetMethod("OnMouseLeave", Instance)!.Invoke(list, [EventArgs.Empty]);
                Check(hoverRequests[0].IsCancellationRequested, "Leaving the list cancels a pending preview");
                ThemedPopup.UseDarkTheme = true;
                ThemedPopup.RefreshColors(searchWindow);
                Check(!SystemInformation.HighContrast ||
                    (list.BackColor == SystemColors.Window && list.ForeColor == SystemColors.WindowText),
                    "Search results respect system colours in high contrast");
                HoverResult();
            }
            finally
            {
                ThemedPopup.UseDarkTheme = originalTheme;
                ThemedPopup.RefreshColors(searchWindow);
            }
            input.Text = "changed";
            Check(hoverRequests[1].IsCancellationRequested, "Changing the query cancels the old row preview");
            Check(requests[0].Token.IsCancellationRequested && list.Items.Count == 0 && !accountStop.Visible,
                "Editing Search All cancels the preceding server request and clears stale results");
            WaitForRequest(2);
            Check(requests.Count == 2 && requests[1].Query == "changed", "Search All restarts without pressing Enter");
            clear.PerformClick();
            Application.DoEvents();
            Check(requests[1].Token.IsCancellationRequested && !accountStop.Visible && !input.ReadOnly &&
                input.TextLength == 0 && list.Items.Count == 0,
                "Clear search cancels an active search and leaves the box ready to type");
            input.Text = "annual leave";
            WaitForRequest(3);
            accountStop.PerformClick();
            Application.DoEvents();
            Check(requests.Count == 3 && requests[2].Token.IsCancellationRequested && !accountStop.Visible &&
                list.Items.Count == 1 && input.Text == "annual leave", "Stop hides immediately and preserves cached matches");
            clear.PerformClick();
            accountType.GetProperty("Mailbox")!.SetValue(uiAccount, null);
            var draft = exact with { Folder = "Drafts", Subject = "Search result draft" };
            list.Items.Add(new ListViewItem(draft.Subject) { Tag = draft }).Selected = true;
            typeof(ListView).GetMethod("OnItemActivate", Instance)!.Invoke(list, [EventArgs.Empty]);
            var preview = Application.OpenForms.Cast<Form>().Single(window => window.Text.StartsWith(draft.Subject));
            Check(preview.Owner is null && preview.ShowInTaskbar && preview.TopLevel,
                "Email windows can be activated independently of the mail list");
            var actions = (FlowLayoutPanel)preview.GetType().GetField("actions", Instance)!.GetValue(preview)!;
            Check(searchWindow.Visible && preview.Visible && selection.GetValue(form) == inbox &&
                actions.Controls.OfType<Button>().Any(button => button.Visible && button.Tag as string == "Edit Draft"),
                "Opening a Search All result uses its own folder in a new window and keeps search and Inbox intact");
            var info = actions.Controls.OfType<Button>().Single(button => button.AccessibleName == "Message details");
            var move = actions.Controls.OfType<Button>().Single(button => button.Tag as string == "Move");
            Check(info.Height == move.Height && info.Top == move.Top, "Message details matches the action button height");
            preview.Close();
            searchWindow.Close();
            accountType.GetProperty("Mailbox")!.SetValue(uiAccount, slowMailbox);
            searchBox.Text = "folder search";
            WaitForRequest(4);
            var stop = (Button)typeof(MailForm).GetField("stopSearch", Instance)!.GetValue(form)!;
            var searchBar = (Panel)typeof(MailForm).GetField("searchBar", Instance)!.GetValue(form)!;
            var statusRow = stop.Parent!;
            statusRow.PerformLayout();
            Check(statusRow.ClientSize.Width - stop.Right == searchBar.Padding.Right &&
                stop.Height == searchBar.DisplayRectangle.Height &&
                statusRow.ClientSize.Height - stop.Bottom == searchBar.Padding.Bottom &&
                stop.TextAlign == ContentAlignment.MiddleCenter &&
                statusRow.Controls.OfType<Label>().Single().Right == stop.Left,
                "Folder Stop aligns with the search controls and leaves space below the button");
            typeof(Button).GetMethod("OnClick", Instance)!.Invoke(stop, [EventArgs.Empty]);
            Application.DoEvents();
            Check(requests.Count == 4 && requests[3].Token.IsCancellationRequested &&
                searchBox.Text == "folder search", "Folder Stop cancels the server request without clearing the filter");
        }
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
        var shortcut = MailSearch.Parse("subject:" + MailSearch.Quote(MailSearch.RelatedSubject(subject)));
        Check(shortcut.Terms.Single() == new MailSearch.Term("subject", "\"Quoted subject\" and \\ folder", true),
            "Sent shortcut safely quotes subjects containing quotes and backslashes");
        Check(MailSearch.RelatedSubject("  rE: FWD: Re: Project update  ") == "Project update",
            "Related subject shortcut removes repeated reply and forward prefixes regardless of case");
        Check(MailSearch.RelatedSubject("Project Re: Fwd: update") == "Project Re: Fwd: update",
            "Related subject shortcut preserves prefix text within the subject");
        Check(MailSearch.RelatedSubject("Re: Fwd: ") == "",
            "Prefix-only subjects do not produce a search phrase");
        var toggled = MailSearch.Parse(MailSearch.ToggleExact("subject:\"Project update\" date:2026-11-01..2026-11-30"));
        const string fields = "from:alex date:2026-11-01 subject:leave";
        var edit = MailSearch.ToggleExact(fields, fields.IndexOf("leave", StringComparison.Ordinal), 5);
        Check(edit.Text == "from:\"alex\" date:2026-11-01 subject:\"leave\"" &&
            edit.Text.Substring(edit.Start, edit.Length) == "leave" &&
            MailSearch.ToggleExact(edit.Text, edit.Start, edit.Length) == (fields, fields.Length - 5, 5),
            "Exact tracks both selection boundaries across multiple filters and leaves dates in place");
        const string pathQuery = @"work\leave";
        var quotedPath = MailSearch.ToggleExact(pathQuery, 5, 0);
        Check(quotedPath.Start == 7 && MailSearch.ToggleExact(quotedPath.Text, quotedPath.Start, 0) == (pathQuery, 5, 0),
            "Exact accounts for escaped backslashes before the caret");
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
        using var large = new StringReader(new string('x', 4 * 1024 * 1024 + 32765) + "Project Alpha 42");
        Check(ServerMailbox.SearchLargeBody(large, false, missing, CancellationToken.None),
            "Search finds a phrase spanning chunks beyond the preview limit");
        using var html = new StringReader("<b>Project</b> Alpha 42");
        Check(ServerMailbox.SearchLargeBody(html, true, missing, CancellationToken.None),
            "Streaming search matches visible text across HTML tags");
        using var metadata = new StringReader("<html><head><title>Hidden title</title></head><body>Visible</body></html>");
        Check(!ServerMailbox.SearchLargeBody(metadata, true, ["Hidden title"], CancellationToken.None),
            "Search ignores HTML metadata outside the message body");
        using var entities = new StringReader("<head><title>Title</title><body>Tea &amp; biscuits</body>");
        Check(ServerMailbox.SearchLargeBody(entities, true, ["Tea & biscuits"], CancellationToken.None),
            "Search finds decoded body text after an implicitly closed HTML head");
        var mixed = MailSearch.Parse("alpha beta SUBJECT:Project https://example.test");
        Check(mixed.Terms.Count == 4 && mixed.Terms[2].Field == "subject" && mixed.Terms[3].Field == "",
            "Words before a field and a URL retain their original search scopes");
        Check(MailSearch.MissingHeaderTerms(mail with { FromAddress = "a@one.test", ToAddresses = "b@two.test" },
            ["alpha", "a@one.test; b@two.test", "only in body"]).SequenceEqual(["only in body"]),
            "Multi-term searches still match phrases spanning the combined address list");
        Check(MailSearch.Parse("date:2026-12-03").ServerCriteria() == MailKit.Search.SearchQuery.All,
            "Imported messages are not excluded by a different IMAP delivery date");
    }

    private static void CheckQuoteHeaderFont()
    {
        const string header = "--- Original Message ---\nFrom: sender@example.test\nTo: reader@example.test\nBCC: private@example.test\nDate: 1 Dec 2026\nSubject: Original\n\n";
        var quote = ComposeHtmlQuote.Create(header, new MailContent("Original body", Html: "<p style='font-size:18pt'>Original body</p>"), false);
        Check(quote.Html.Contains("font-size:12pt !important") && quote.Html.Contains("font-size:18pt"),
            "Original-message headers use 12pt without changing the original body formatting");
        var oldQuote = new ComposeHtmlQuote(header + "Original body", "<div><p>" + header.Replace("\n", "<br>") + "</p><div>Original body</div></div>", []);
        Check(oldQuote.HtmlForPreview().Contains("font-size:12pt !important"), "Previously saved quote headers also preview at 12pt");
        var outgoing = quote.WithReply(new MailContent("Reply", Html: "<p>Reply</p>"));
        Check(outgoing.Html!.Contains("font-size:12pt") && !outgoing.Html.Contains("private@example.test"),
            "Sending a styled quote preserves 12pt headers and still removes quoted BCC recipients");
    }

    private static void CheckForwardCompatibility()
    {
        string header = ComposeHtmlQuote.ForwardHeader + "\nFrom: sender@example.test\nTo: reader@example.test\nBCC: private@example.test\nDate: 15 Dec 2026\nSubject: Original\n\n";
        var image = new InlineMailImage("evidence", "image/png", [1, 2, 3]);
        var quote = ComposeHtmlQuote.Create(header, new MailContent("Evidence",
            "<p>Evidence</p><img src='cid:evidence'><img src='https://example.test/tracker.png'>",
            [image]), includeImages: false);
        var sent = quote.WithReply(new MailContent("Please investigate", "<p>Please investigate</p>"));
        Check(sent.InlineImages?.Count == 1 && sent.Html!.Contains("cid:evidence") &&
            !sent.Html.Contains("tracker.png"), "Forward retains embedded evidence without enabling remote images");
        Check(!sent.Body.Contains("private@example.test") && !sent.Html!.Contains("private@example.test"),
            "Forward header excludes quoted BCC recipients");
        var draft = quote.WithReply(new MailContent("Please investigate", "<p>Please investigate</p>"), forDraft: true);
        var restored = ComposeHtmlQuote.RestoreDraftQuote(draft, out var editable);
        Check(restored is not null && editable.Body == "Please investigate" && restored.Body.Contains("Evidence"),
            "Forwarded header survives draft restoration");
        Check(string.IsNullOrWhiteSpace(ComposeProofing.MaskExcludedText(header + "mispellled")),
            "Forwarded content is excluded from proofing");
        var original = Encoding.UTF8.GetBytes("From: sender@example.test\r\nTo: reader@example.test\r\nSubject: Original\r\n\r\nComplete original body\r\n");
        using var body = ServerMailbox.CreateMimeBody(new OutgoingMail("reader@example.test", "", "support@example.test", "",
            "Fwd: Original", "See attached", Files: [new("original-message.eml", "message/rfc822", original)]));
        var attached = ((MimeKit.Multipart)body).OfType<MimeKit.MessagePart>().Single();
        Check(attached.Message?.TextBody?.Contains("Complete original body") == true &&
            attached.ContentDisposition?.FileName == "original-message.eml",
            "Original email is attached as a structured RFC822 message");
    }

    private static async Task CheckRefreshDeadline()
    {
        Check(MailForm.SummaryLoadingStatus(299) == "Loading message summaries..." &&
            MailForm.SummaryLoadingStatus(300) is null &&
            MailForm.SummaryLoadingStatus(1000) is null,
            "Summary status is hidden after the first 300 summaries");
        using var lifetime = new CancellationTokenSource();
        using var deadline = new ProgressDeadline(lifetime.Token, TimeSpan.FromMilliseconds(500));
        for (int batch = 0; batch < 5; batch++)
        {
            await Task.Delay(150);
            deadline.ReportProgress();
        }
        Check(!deadline.Cancellation.IsCancellationRequested,
            "Summary loading can exceed the original deadline while batches keep arriving");
        try
        {
            await Task.Delay(Timeout.Infinite, deadline.Cancellation.Token).WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("Inactivity did not cancel the summary load");
        }
        catch (OperationCanceledException) { }
        Check(deadline.Cancellation.IsCancellationRequested, "Summary loading still times out when progress stops");
        deadline.ReportProgress();
        Check(deadline.Cancellation.IsCancellationRequested, "Progress cannot revive an already canceled refresh");
        using var active = new ProgressDeadline(lifetime.Token, TimeSpan.FromSeconds(5));
        lifetime.Cancel();
        Check(active.Cancellation.IsCancellationRequested, "App shutdown cancels progressing summary downloads immediately");
    }

    private static void CheckManualRefresh(string folder, bool startup = false, bool fail = false)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "refresh.db"));
        using var form = new MailForm(store);
        var mailbox = new SlowCountsMailbox();
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.test", mailbox], null)!;
        var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
        accounts.Clear();
        accounts.Add(account);
        // Hold every account slot so the inbox stage has to yield before it can finish.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (startup)
        {
            var limiter = (AccountCheckLimiter)typeof(MailForm).GetField("accountChecks", Instance)!.GetValue(form)!;
            for (int i = 0; i < 3; i++)
                _ = limiter.RunAsync(() => release.Task, CancellationToken.None);
        }
        object? earlierActivity = startup ? null : typeof(MailForm).GetMethod("BeginBatchActivity", Instance)!
            .Invoke(form, ["Background check already running...", false]);
        var refresh = startup
            ? (Task)typeof(MailForm).GetMethod("RefreshStartupMailAsync", Instance)!.Invoke(form, null)!
            : (Task)typeof(MailForm).GetMethod("RefreshMailAsync", Instance)!.Invoke(form, [true, true, false])!;
        var watch = Stopwatch.StartNew();
        while (!refresh.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(2))
            Application.DoEvents();
        Check(refresh.IsCompletedSuccessfully && !mailbox.Completion.Task.IsCompleted,
            $"{(startup ? "Startup" : "Manual")} mail checks finish without waiting for slow full-folder sidebar counts");
        var status = (Label)typeof(MailForm).GetField("batchStatus", Instance)!.GetValue(form)!;
        if (startup)
        {
            Check(status.Text == "Checking inboxes..." &&
                typeof(MailForm).GetField("batchActivity", Instance)!.GetValue(form) is not null,
                "A pending inbox check retains the startup activity until the remaining folders take over");
            release.SetResult();
            watch.Restart();
            while (status.Text == "Checking inboxes..." && watch.Elapsed < TimeSpan.FromSeconds(2))
                Application.DoEvents();
        }
        Check(status.Text == "Inboxes refreshed. Checking remaining folders..." &&
            typeof(MailForm).GetField("batchActivity", Instance)!.GetValue(form) is not null,
            $"{(startup ? "Startup" : "Manual")} refresh keeps the remaining-folders stage visible while sidebar counts are pending");
        if (!startup)
        {
            var pane = (SplitContainer)typeof(MailForm).GetField("mailPane", Instance)!.GetValue(form)!;
            var bar = (Control)typeof(MailForm).GetField("batchBar", Instance)!.GetValue(form)!;
            var host = (TableLayoutPanel)typeof(MailForm).GetField("selectionStatusHost", Instance)!.GetValue(form)!;
            var selection = (Control)typeof(MailForm).GetField("messageSelectionBar", Instance)!.GetValue(form)!;
            Check(host.Parent == pane.Panel1 && bar.Parent == host && selection.Parent == host &&
                host.GetRow(selection) == 0 && host.GetRow(bar) == 1,
                "Mail-check status sits immediately under the selection count");
            var toggle = (Button)typeof(MailForm).GetField("toggleMessageList", Instance)!.GetValue(form)!;
            typeof(Control).GetMethod("OnClick", Instance, null, [typeof(EventArgs)], null)!.Invoke(toggle, [EventArgs.Empty]);
            Check(pane.Panel1Collapsed && host.Parent == pane.Panel2 && bar.Parent == host,
                "Selection count and status stay together when the email list is collapsed");
            typeof(MailForm).GetMethod("EndBatchActivity", Instance)!.Invoke(form, [earlierActivity]);
            Check(typeof(MailForm).GetField("batchActivity", Instance)!.GetValue(form) is not null,
                "An older background check cannot dismiss the manual check's status");
        }
        if (fail) mailbox.Completion.SetException(new IOException("Simulated server failure"));
        else mailbox.Completion.SetResult(new Dictionary<string, FolderCount>());
        var pending = (System.Collections.IDictionary)typeof(MailForm).GetField("folderCountRefreshes", Instance)!.GetValue(form)!;
        watch.Restart();
        while (pending.Count > 0 && watch.Elapsed < TimeSpan.FromSeconds(2))
            Application.DoEvents();
        Check(pending.Count == 0, "Deferred sidebar count checks complete and clear their in-flight tracking");
        Application.DoEvents();
        Check(typeof(MailForm).GetField("batchActivity", Instance)!.GetValue(form) is null,
            "The remaining-folders status finishes when background counts complete");
        Check(fail ? status.Text.StartsWith("Some accounts could not be checked.") : status.Text == "Mail updated.",
            fail ? "A failed mail check leaves a visible error status instead of silently disappearing" :
            $"{(startup ? "Startup" : "Manual")} refresh shows Mail updated. only after remaining-folder checks finish");
        if (!startup && !fail)
        {
            accounts.Clear();
            var disconnected = (Task)typeof(MailForm).GetMethod("RefreshMailAsync", Instance)!.Invoke(form, [true, true, false])!;
            Check(disconnected.IsCompletedSuccessfully && status.Text.StartsWith("Connect an email account"),
                "Checking with no connected accounts explains why no mail can be fetched");
        }
    }

    private static async Task CheckExportFormats()
    {
        var mailbox = new SlowCountsMailbox();
        using var single = new MemoryStream();
        var progress = new Progress<(int Done, int Total)>();
        await MailForm.WriteMailExportAsync(mailbox, "Inbox", new HashSet<Guid> { Guid.NewGuid() }, single,
            progress, CancellationToken.None);
        Check(single.ToArray().SequenceEqual(SlowCountsMailbox.ExportBytes),
            "Single-message exports contain the original EML bytes without a ZIP wrapper");
        using var multiple = new MemoryStream();
        await MailForm.WriteMailExportAsync(mailbox, "Inbox", new HashSet<Guid> { Guid.NewGuid(), Guid.NewGuid() },
            multiple, progress, CancellationToken.None);
        multiple.Position = 0;
        using var archive = new System.IO.Compression.ZipArchive(multiple, System.IO.Compression.ZipArchiveMode.Read);
        Check(archive.Entries.Count == 2 && archive.Entries.All(entry => entry.Name.EndsWith(".eml")),
            "Multiple-message exports remain ZIP archives containing EML files");
    }

    private sealed class SlowCountsMailbox : IMailbox
    {
        public static readonly byte[] ExportBytes = Encoding.UTF8.GetBytes("From: sender@example.test\r\nSubject: Original message\r\n\r\nOriginal body\r\n");
        public Task<IReadOnlySet<Guid>> GetExportMessageIdsAsync(string folder, CancellationToken token) => throw new NotSupportedException();
        public async Task ExportMessageAsync(string folder, Guid id, Stream output, CancellationToken token) =>
            await output.WriteAsync(ExportBytes, token);
        public TaskCompletionSource<IReadOnlyDictionary<string, FolderCount>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken, Task<IReadOnlyDictionary<string, FolderCount>>>? CountsHandler { get; init; }
        public Task<IReadOnlyDictionary<string, FolderCount>> GetFolderCountsAsync(CancellationToken token) =>
            CountsHandler?.Invoke(token) ?? Completion.Task.WaitAsync(token);
        public Task<bool> HasUnreadArrivalsAsync(DateTimeOffset since, CancellationToken token) => Task.FromResult(false);
        public Func<string, CancellationToken, Task<IReadOnlyList<MailSummary>>>? ListHandler { get; init; }
        public Task<IReadOnlyList<MailSummary>> ListAsync(string folder, string query, CancellationToken token) =>
            ListHandler?.Invoke(query, token) ?? Task.FromResult<IReadOnlyList<MailSummary>>([]);
        public Func<CancellationToken, Task<MailContent>>? ContentHandler { get; init; }
        public Task<MailContent> LoadContentAsync(Guid id, CancellationToken token) =>
            ContentHandler?.Invoke(token) ?? throw new NotSupportedException();
        public Task<IReadOnlyList<MailAttachmentInfo>> GetAttachmentsAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public TaskCompletionSource<byte[]>? AttachmentData;
        public async Task DownloadAttachmentAsync(Guid id, string partId, Stream output, CancellationToken token)
        {
            if (AttachmentData is null) throw new NotSupportedException();
            await output.WriteAsync(await AttachmentData.Task.WaitAsync(token), token);
        }
        public Func<string, Guid, bool?, bool?, CancellationToken, Task>? FlagUpdateHandler { get; init; }
        public Task UpdateFlagsAsync(string folder, Guid id, bool? read, bool? star, CancellationToken token) =>
            FlagUpdateHandler?.Invoke(folder, id, read, star, token) ?? throw new NotSupportedException();
        public Task<IReadOnlyCollection<Guid>> MarkAllReadAsync(string folder, CancellationToken token) => throw new NotSupportedException();
        public Func<string, IReadOnlyCollection<Guid>, CancellationToken, Task<MessageMoveResult>>? DeleteHandler { get; init; }
        public Task<MessageMoveResult> DeleteAsync(string folder, IReadOnlyCollection<Guid> ids, CancellationToken token) =>
            DeleteHandler?.Invoke(folder, ids, token) ?? throw new NotSupportedException();
        public Task<MessageMoveResult> MoveAsync(string source, string destination, IReadOnlyCollection<Guid> ids, CancellationToken token) => throw new NotSupportedException();
        public async Task ExportAsync(string folder, IReadOnlySet<Guid>? ids, System.IO.Compression.ZipArchive archive, IProgress<(int Done, int Total)> progress, CancellationToken token)
        {
            foreach (var id in ids!)
            {
                using var entry = archive.CreateEntry(id + ".eml").Open();
                await entry.WriteAsync(ExportBytes, token);
            }
        }
        public Task<DraftSaveResult> SaveDraftAsync(OutgoingMail message, Guid? replacing, CancellationToken token) => throw new NotSupportedException();
        public TaskCompletionSource<OutgoingMail>? DraftCompletion { get; init; }
        public int DraftLoads { get; private set; }
        public Task<OutgoingMail> LoadDraftAsync(Guid id, CancellationToken token)
        {
            DraftLoads++;
            return DraftCompletion?.Task.WaitAsync(token) ?? throw new NotSupportedException();
        }
        public Task RemoveDraftAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public Func<OutgoingMail, CancellationToken, Task<SentMailResult>>? SendHandler { get; init; }
        public Task<SentMailResult> SendAsync(OutgoingMail message, CancellationToken token) =>
            SendHandler?.Invoke(message, token) ?? throw new NotSupportedException();
    }

    private static void CheckIndependentEml(string folder)
    {
        // Use a real STA message loop so WebView2 continuations do not depend on
        // whichever synchronization context an earlier test left behind.
        Exception? failure = null;
        using var pump = new Form { ShowInTaskbar = false, Opacity = 0 };
        pump.Shown += (_, _) =>
        {
            var environment = typeof(HtmlMailPreview).GetField("sharedEnvironment", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previous = environment.GetValue(null);
            Directory.CreateDirectory(folder);
            environment.SetValue(null, Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(folder, "preview-profile")));
            try { CheckIndependentEmlCore(folder); }
            catch (Exception error) { failure = error; }
            finally { environment.SetValue(null, previous); pump.Close(); }
        };
        Application.Run(pump);
        if (failure is not null) throw new Exception("Independent EML checks failed", failure);
    }

    private static void CheckIndependentEmlCore(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "example.eml");
        File.WriteAllText(path, "From: Sender Name <sender@example.test>\r\nOrganization: Sender Company\r\nTo: reader@example.test\r\nSubject: Standalone file\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=test\r\n\r\n--test\r\nContent-Type: text/html; charset=utf-8\r\n\r\n" +
            "<html><body><p>Top of message</p><div style='height:4000px'>Long message</div><a href='https://example.test/footer'>Footer link</a></body></html>" +
            "\r\n--test\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=sample.txt\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n--test--\r\n");
        using var store = new LocalDatabase(Path.Combine(folder, "eml.db"));
        using var form = new MailForm(store);
        _ = form.Handle;
        object Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(form)!;
        var grid = (DataGridView)Field("messages");
        var mail = new MailSummary(Guid.NewGuid(), "Inbox", true, false, false, "Selected inbox email", "Sender",
            DateTime.Now, "sender@example.test", "reader@example.test", "", "sender@example.test");
        var row = (DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [mail])!;
        grid.Rows.Add(row);
        grid.CurrentCell = row.Cells[3];
        row.Selected = true;
        ((TextBox)Field("previewSubject")).Text = "Main preview unchanged";
        var task = (Task)typeof(MailForm).GetMethod("OpenAttachmentFileAsync", Instance)!.Invoke(form, [path])!;
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5))
            Application.DoEvents();
        Check(task.IsCompletedSuccessfully && grid.CurrentCell?.OwningRow == row && row.Selected &&
            ((TextBox)Field("previewSubject")).Text == "Main preview unchanged" &&
            typeof(MailForm).GetField("openedEml", Instance)!.GetValue(form) is null,
            "Opening an EML preserves the main window selection and preview");
        var windows = ((System.Collections.IEnumerable)Field("previewWindows")).Cast<Form>().ToArray();
        Check(windows.Length == 1 && windows[0].Visible && windows[0].Text.Contains("Standalone file"),
            "An EML opens only in its own visible preview window");
        var headers = windows[0].Controls.OfType<TextBox>().ToArray();
        var addresses = headers.Single(control => control.AccessibleName == "Message addresses and details");
        var hints = (ToolTip)addresses.GetType().GetField("contactHints", Instance)!.GetValue(addresses)!;
        Check(hints.GetToolTip(addresses)?.Contains("Sender Name <sender@example.test> — Sender Company") == true,
            "Preview address tooltips show the email, header name and sender company");
        addresses.Focus();
        Application.DoEvents();
        Check(headers.All(control => !control.TabStop) && addresses.SelectionLength == 0,
            "Preview headers do not automatically highlight addresses when focused");
        addresses.Select(0, 4);
        Check(addresses.SelectionLength == 4, "Preview header text remains selectable for copying");
        addresses.Select(0, 0);
        var html = (HtmlMailPreview)windows[0].GetType().GetField("html", Instance)!.GetValue(windows[0])!;
        var plainBody = (Control)windows[0].GetType().GetField("body", Instance)!.GetValue(windows[0])!;
        Check(grid.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>().Any(item => item.ShortcutKeyDisplayString == "Ctrl+S") &&
            plainBody.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>().Any(item => item.ShortcutKeyDisplayString == "Ctrl+S"),
            "The inbox and standalone email preview offer save/export with the Ctrl+S shortcut");
        watch.Restart();
        while ((plainBody.Visible || !html.Visible || html.CoreWebView2 is null) && watch.Elapsed < TimeSpan.FromSeconds(20))
            Application.DoEvents();
        Check(html.Visible && html.CoreWebView2 is not null, "The pop-out HTML message finishes loading");
        File.Move(path, path + ".moved");
        var picker = (ComboBox)windows[0].GetType().GetField("attachments", Instance)!.GetValue(windows[0])!;
        watch.Restart();
        while (picker.Items.Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        var file = (MailAttachmentInfo)picker.SelectedItem!;
        using var output = new MemoryStream();
        file.CopyToAsync(null, Guid.Empty, output, default).GetAwaiter().GetResult();
        Check(file.FileName == "sample.txt" && Encoding.ASCII.GetString(output.ToArray()) == "ABC" &&
            new[] { "save", "open", "saveAll" }.All(name =>
                windows[0].GetType().GetField(name, Instance)!.GetValue(windows[0]) is Button { Enabled: true, Visible: true }),
            "Standalone EML attachments remain available without a mailbox after moving the original");
        var browserExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        html.CoreWebView2!.Environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
        var position = html.CoreWebView2!.ExecuteScriptAsync("JSON.stringify({y:scrollY, tag:document.activeElement?.tagName, height:document.documentElement.scrollHeight, viewport:innerHeight})");
        watch.Restart();
        while (!position.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5))
            Application.DoEvents();
        using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(position.GetAwaiter().GetResult())!);
        Check(state.RootElement.GetProperty("height").GetInt32() > state.RootElement.GetProperty("viewport").GetInt32() &&
            state.RootElement.GetProperty("y").GetInt32() == 0 && state.RootElement.GetProperty("tag").GetString() != "A",
            "A long pop-out email opens at the top without focusing the footer hyperlink");
        foreach (var window in windows) window.Dispose();
        watch.Restart();
        while (!browserExited.Task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(15)) Application.DoEvents();
        Check(browserExited.Task.IsCompleted, "The isolated EML browser exits before its temporary profile is removed");
    }

    private static void CheckMailtoCompose(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "mailto.db"));
        using var form = new MailForm(store);
        _ = form.Handle;
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "me@example.test", null], null)!;
        var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
        accounts.Clear();
        accounts.Add(account);
        form.OpenMailto("mailto:reader@example.test?cc=copy@example.test&bcc=private@example.test&subject=Email%20link&body=Hello%20there");
        using var editor = ((List<MailForm>)typeof(MailForm).GetField("replyEditors", Instance)!.GetValue(form)!).Single();
        object Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(editor)!;
        Check(((TextBox)Field("composeTo")).Text == "reader@example.test" &&
            ((TextBox)Field("composeCc")).Text == "copy@example.test" &&
            ((TextBox)Field("composeBcc")).Text == "private@example.test" &&
            ((TextBox)Field("composeSubject")).Text == "Email link" &&
            ((MailBodyEditor)Field("composeBody")).Text.Contains("Hello there") &&
            ((Form)Field("composeWindow")).Visible,
            "Email links open an editable compose window populated with recipients, subject and body");
        ((Form)Field("composeWindow")).Dispose();
    }

    private static void CheckMailtoParsing()
    {
        var request = MailtoRequest.Parse("MAILTO:person%2Btag@example.test?to=second@example.test&cc=copy@example.test&bcc=private@example.test&subject=Caf%C3%A9%20%26%20plans&body=Line%201%0D%0ALine%202&attachment=C%3A%5Csecret.txt");
        Check(request.To == "person+tag@example.test; second@example.test" && request.Cc == "copy@example.test" &&
            request.Bcc == "private@example.test" && request.Subject == "Café & plans" && request.Body == "Line 1\r\nLine 2",
            "Email links decode recipients, Unicode subjects and multiline bodies without treating unknown fields as attachments");
        Check(MailtoRequest.Parse("mailto:a+b@example.test?subject=A+B").Subject == "A+B",
            "Email links preserve literal plus characters");
        foreach (string invalid in new[] { "https://example.test", "mailto:a@example.test?subject=Hello%0ABcc:other@example.test" })
        {
            try { MailtoRequest.Parse(invalid); throw new Exception("Invalid email link accepted"); }
            catch (FormatException) { }
        }
        Check(true, "Email links reject other protocols and line breaks in headers");
    }

    private static async Task CheckMailtoActivation()
    {
        string pipeName = "Lit3Mail-checks-" + Guid.NewGuid().ToString("N");
        var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = MailtoActivation.Start(received.Enqueue, pipeName);
        Check(listener is not null, "Running app opens a per-user email link activation channel");
        const string link = "mailto:person@example.test?subject=From%20browser";
        Check(await MailtoActivation.TryForwardAsync(link, pipeName) && received.TryDequeue(out var first) && first == link,
            "A second process forwards an email link to the running app without reopening its database");
        Check(await MailtoActivation.TryForwardAsync("mailto:second@example.test", pipeName) && received.TryDequeue(out _),
            "The running app accepts subsequent email links");
        string eml = Path.Combine(Path.GetTempPath(), "Attached email \u65e5\u672c\u8a9e.EML");
        Check(await MailtoActivation.TryForwardAsync(eml, pipeName) && received.TryDequeue(out var file) && file == eml,
            "An EML path with spaces and Unicode is forwarded without reopening the database");
        Check(!await MailtoActivation.TryForwardAsync("relative.eml", pipeName),
            "File activation rejects relative paths");
        Check(await MailtoActivation.TryForwardAsync(link, pipeName) && received.TryDequeue(out _),
            "The activation listener recovers after an invalid file request");
    }

    private static void CheckInstalledAppsRegistration()
    {
        string testKey = @"Software\Lit3Mail.Checks\Registration-" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testKey);
            const string executable = @"C:\Portable apps\Maddie's Lit3Mail\Lit3Mail.exe";
            InstalledAppsRegistration.WriteRegistration(key, executable, new Version(1, 2, 3));
            Check((string?)key.GetValue("DisplayName") == "Lit3Mail" &&
                (string?)key.GetValue("DisplayVersion") == "1.2.3",
                "Installed apps registration includes the app name and version");
            Check((string?)key.GetValue("UninstallString") == $"\"{executable}\" {InstalledAppsRegistration.UnregisterArgument}" &&
                (string?)key.GetValue("DisplayIcon") == $"\"{executable}\",0",
                "Installed apps commands quote paths containing spaces and apostrophes");
            Check((int?)key.GetValue("NoModify") == 1 && (int?)key.GetValue("NoRepair") == 1 &&
                (string?)key.GetValue("InstallLocation") == Path.GetDirectoryName(executable),
                "Portable registration supplies its location and disables unsupported repair and modify actions");
            const string moved = @"D:\Moved app\Lit3Mail.exe";
            InstalledAppsRegistration.WriteRegistration(key, moved, new Version(2, 0, 0));
            Check((string?)key.GetValue("UninstallString") == $"\"{moved}\" {InstalledAppsRegistration.UnregisterArgument}" &&
                (string?)key.GetValue("DisplayVersion") == "2.0.0",
                "Refreshing registration updates moved paths and the installed version");
            InstalledAppsRegistration.RegisterMailto(key, executable);
            using (var associations = key.OpenSubKey(@"Software\Clients\Mail\Lit3Mail\Capabilities\URLAssociations"))
            using (var registered = key.OpenSubKey(@"Software\RegisteredApplications"))
            using (var command = key.OpenSubKey(@"Software\Classes\Lit3Mail.Url.mailto\shell\open\command"))
                Check((string?)associations?.GetValue("mailto") == "Lit3Mail.Url.mailto" &&
                    (string?)registered?.GetValue("Lit3Mail") == @"Software\Clients\Mail\Lit3Mail\Capabilities" &&
                    (string?)command?.GetValue("") == $"\"{executable}\" \"%1\"",
                    "Default apps registration maps MAILTO to a quoted Lit3Mail launch command");
            using (var registered = key.CreateSubKey(@"Software\RegisteredApplications"))
                registered.SetValue("OtherApp", "Keep this");
            InstalledAppsRegistration.UnregisterMailto(key);
            using (var registered = key.OpenSubKey(@"Software\RegisteredApplications"))
            using (var protocol = key.OpenSubKey(@"Software\Classes\Lit3Mail.Url.mailto"))
                Check(registered?.GetValue("Lit3Mail") is null && protocol is null &&
                    (string?)registered?.GetValue("OtherApp") == "Keep this",
                    "Unregistering removes only Lit3Mail's default-app entries and preserves other apps");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false);
        }
    }

    private static void CheckIncrementalFlags()
    {
        var original = new MailSummary(Guid.NewGuid(), "Inbox", false, false, true, "Cached subject", "Sender",
            DateTime.Now, "sender@example.test", "reader@example.test", "", "sender@example.test",
            ReplyThread: new ReplyHeaders("original", ["parent"]));
        var updated = ServerMailbox.WithFlags(original,
            MailKit.MessageFlags.Seen | MailKit.MessageFlags.Flagged | MailKit.MessageFlags.Answered, ["$Forwarded"]);
        Check(updated.Read && updated.Star && updated.Replied && updated.Forwarded,
            "Incremental flag updates apply remote read, star, reply and forward changes");
        Check(updated with { Read = false, Star = false, Replied = false, Forwarded = false } == original,
            "Incremental flag updates preserve cached immutable headers, attachments and reply threads");
        Check(ServerMailbox.WithFlags(updated, MailKit.MessageFlags.None, []) == original,
            "Incremental flag updates also clear remotely removed flags and keywords");
        var first = new MailKit.UniqueId(1);
        var removed = new MailKit.UniqueId(2);
        var arrival = new MailKit.UniqueId(3);
        var cached = new Dictionary<MailKit.UniqueId, MailSummary> { [first] = original, [removed] = updated };
        ServerMailbox.ReconcileSyncMembership(cached, new HashSet<MailKit.UniqueId> { first, arrival }, true);
        Check(cached.Count == 1 && cached[first] == original && !cached.ContainsKey(arrival),
            "Incremental reconciliation removes vanished messages and retains headers while new UIDs still need fetching");
        ServerMailbox.ReconcileSyncMembership(cached, new HashSet<MailKit.UniqueId> { first }, false);
        Check(cached.Count == 0, "A UIDVALIDITY reset invalidates cached summaries even when numeric UIDs are reused");
    }

    private static async Task CheckAccountConcurrency()
    {
        var limiter = new AccountCheckLimiter(3);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, peak = 0, completed = 0;
        var checks = Enumerable.Range(0, 8).Select(_ => limiter.RunAsync(async () =>
        {
            int running = Interlocked.Increment(ref active);
            peak = Math.Max(peak, running);
            await release.Task;
            Interlocked.Decrement(ref active);
            Interlocked.Increment(ref completed);
        }, CancellationToken.None)).ToArray();
        Check(active == 3, "Account checks start three operations while remaining accounts wait");
        using var canceled = new CancellationTokenSource();
        var waiting = limiter.RunAsync(() => Task.CompletedTask, canceled.Token);
        canceled.Cancel();
        try { await waiting; throw new Exception("Canceled account check unexpectedly ran"); }
        catch (OperationCanceledException) { }
        release.SetResult();
        await Task.WhenAll(checks).WaitAsync(TimeSpan.FromSeconds(5));
        Check(peak == 3 && completed == 8 && active == 0,
            "Account checks drain the queue without exceeding the shared concurrency limit");
        try { await limiter.RunAsync(() => Task.FromException(new IOException("offline")), CancellationToken.None); }
        catch (IOException) { }
        Check(await limiter.RunAsync(() => Task.FromResult(true), CancellationToken.None),
            "Canceled and failed account checks release capacity for subsequent checks");
    }

    private static void CheckUnreadReminderBadge()
    {
        var tracker = new UnreadNotificationTracker();
        var account = Guid.NewGuid();
        var otherAccount = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        tracker.Record(account, "connection", "Inbox", [first, second]);
        tracker.MarkRead(account, "connection", "Inbox", first);
        Check(tracker.HasUnread(account, "connection"), "Marking one reminder read retains the badge for other unread mail");
        tracker.MarkRead(account, "connection", "Inbox", second);
        Check(!tracker.HasUnread(account, "connection"), "Marking the last notified email read clears its account's badge state");
        Check(!tracker.Record(account, "connection", "Inbox", [first, second]), "In-flight reminder results cannot restore a badge for acknowledged read messages");
        tracker.Record(account, "connection", "Receipts", [first]);
        tracker.Record(otherAccount, "connection", "Inbox", [second]);
        tracker.MarkRead(account, "connection", "Inbox", first);
        Check(tracker.HasUnread(account, "connection") && tracker.HasUnread(otherAccount, "connection"),
            "Reminder read actions preserve unread mail in other folders and accounts");
        var snapshot = tracker.Snapshot(account, "connection");
        tracker.Record(account, "connection", "Receipts", [second]);
        tracker.Reconcile(account, "connection", "Receipts", snapshot["Receipts"], new HashSet<Guid>());
        Check(tracker.HasUnread(account, "connection") && tracker.Snapshot(account, "connection")["Receipts"].SetEquals([second]),
            "Remote read/deletion checks remove stale badge messages without removing newer arrivals");
        tracker.Reconcile(account, "connection", "Receipts", new HashSet<Guid> { second }, new HashSet<Guid>());
        Check(!tracker.HasUnread(account, "connection") && tracker.IsRead(account, "connection", "Receipts", second),
            "Reading or deleting the last notified message elsewhere clears stale badge state");
        Check(!tracker.HasUnread(account, "changed-connection") && tracker.HasUnread(otherAccount, "connection"),
            "Badge state cannot leak across changed account connections");
        tracker.Clear();
        Check(tracker.Record(account, "connection", "Inbox", [first]), "Returning to the app resets notification tracking for the next unfocused session");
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

    private static void CheckArrivalTiming(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "mail.db"));
        using var form = new MailForm(store);
        var endpoint = new MailEndpoint("localhost", 993, "test", "test", false);
        var mailbox = new ServerMailbox(endpoint, endpoint);
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.test", mailbox], null)!;
        var counts = accountType.GetProperty("Counts")!;
        var initial = new FolderCount(0, 0);
        counts.SetValue(account, new Dictionary<string, FolderCount> { ["Inbox"] = initial });
        var stage = typeof(MailForm).GetMethod("StageFolderCount", Instance)!;
        var publish = typeof(MailForm).GetMethod("PublishReadyCount", Instance)!;
        var workType = typeof(MailForm).GetNestedType("CacheWork", BindingFlags.NonPublic)!;
        var work = Activator.CreateInstance(workType, Instance, null, [account, mailbox, "Inbox", "key", null, true, null], null)!;
        var one = new FolderCount(1, 1);
        var two = new FolderCount(2, 2);
        Check(Equals(stage.Invoke(form, [account, "Inbox", one]), initial) &&
            Equals(stage.Invoke(form, [account, "Inbox", two]), initial), "STATUS changes wait for downloaded mail");
        var mail = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, "Hello", "", DateTime.Now, "", "", "", "");
        FolderCount Published() => ((IReadOnlyDictionary<string, FolderCount>)counts.GetValue(account)!)["Inbox"];
        publish.Invoke(form, [work, new[] { mail }, one]);
        Check(Published() == initial, "An older download cannot publish the count for a later arrival");
        publish.Invoke(form, [work, new[] { mail, mail with { Id = Guid.NewGuid() } }, two]);
        Check(Published() == two, "Ready folder snapshot publishes the matching count");
        var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();
        Check(ArrivalDownloads.SelectArrivals(ids, ids[8..].ToHashSet(), null).SetEquals(ids[..8]) &&
            ArrivalDownloads.SelectArrivals(ids, new HashSet<Guid>(), null).Count == ids.Length,
            "All new UIDs are downloaded, including arrivals into a previously empty folder");
        Check(ArrivalDownloads.SelectArrivals(ids, ids.ToHashSet(), ids[9..].ToHashSet()).SetEquals(ids[9..]),
            "All grouped reminder targets require previews even if their headers were already cached");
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
                var first = new MailContent("First message", Html: """
                    <body style="margin:0;padding:0">First message
                    <a href="https://example.test/" target="_blank"><table style="display:inline-block"><tr>
                    <td style="cursor:auto;padding:10px 25px"><span>Join meeting</span></td>
                    </tr></table></a><span id="plain" style="cursor:text">Meeting details</span>
                    <a href="https://example.test/" style="cursor:default" id="link">
                    <span style="cursor:text!important">Text</span><span style="cursor:help">Help</span>
                    <span style="cursor:not-allowed">Disabled</span><span style="cursor:crosshair">Target</span></a>
                    <a id="placeholder" style="cursor:auto">No destination</a>
                    <p id="urls">(https://example.test/a(b)). www.example.org, <a href="https://example.test/">www.keep.test</a></p></body>
                    """);
                Task<bool> loading = preview.DisplayAsync(first, showRemoteImages: false);
                Check(preview.Visible && !preview.IsShowingDocument, "initial browser render stays visible behind its loading cover");
                Check(await loading, "blocked-content preview reaches a painted frame");
                Check(preview.IsShowingDocument, "loading cover is removed only after the preview is painted");
                Check(await preview.CoreWebView2.ExecuteScriptAsync("""
                    [...document.querySelectorAll('#urls a')].map(a => a.href).join(' ') ===
                        'https://example.test/a(b) https://www.example.org/ https://example.test/' &&
                        document.querySelector('#urls').textContent === '(https://example.test/a(b)). www.example.org, www.keep.test'
                    """) == "true", "HTML preview links bare URLs and preserves punctuation and existing anchors");
                var hoverResult = await preview.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                        const check = (selector, expected) => {
                            const target = document.querySelector(selector);
                            const original = target.getAttribute('style');
                            target.dispatchEvent(new PointerEvent('pointerover', { bubbles: true }));
                            const cursor = getComputedStyle(target).cursor;
                            target.dispatchEvent(new PointerEvent('pointerout', { bubbles: true }));
                            return cursor === expected && target.getAttribute('style') === original ? true : [selector, cursor, original, target.getAttribute('style')];
                        };
                        return [...['td', 'td span', '#link', '#link span'].map(selector => check(selector, 'pointer')),
                            check('#link span:nth-child(2)', 'help'), check('#link span:nth-child(3)', 'not-allowed'),
                            check('#link span:nth-child(4)', 'crosshair'), check('#plain', 'text'), check('#placeholder', 'auto')].filter(value => value !== true);
                    })()
                    """);
                Check(hoverResult == "[]", "Link hover replaces only auto, default and text cursors and restores original styles " + hoverResult);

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
                using var picture = new Bitmap(900, 450);
                using var png = new MemoryStream();
                picture.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                var illustrated = new MailContent("Photos", Html:
                    "Photos<img src='cid:photo' width='300' style='max-width:150px!important;height:auto'>" +
                    "<img src='cid:photo' style='width:900px;max-width:none'>",
                    InlineImages: [new("photo", "image/png", png.ToArray())]);
                Check(await preview.DisplayAsync(illustrated, showRemoteImages: false, showInlineImages: true),
                    "Inline photos render with remote content blocked");
                Check(await preview.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                        const [small, full] = document.images;
                        if (small.width !== 150 || small.height !== 75) return false;
                        small.click();
                        if (small.width !== 900 || small.height !== 450 || getComputedStyle(small).cursor !== 'zoom-out') return false;
                        small.click();
                        full.click();
                        return small.width === 150 && small.height === 75 && full.width === 900 &&
                            getComputedStyle(full).cursor !== 'zoom-out' && globalThis.lit3mailSelectedImage === full.currentSrc;
                    })()
                    """) == "true", "Click toggles reduced images to natural size and back while preserving image selection");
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
            Sql(path, "ALTER TABLE known_addresses DROP COLUMN name_seen");
            Sql(path, "ALTER TABLE known_addresses DROP COLUMN company_seen");
            Sql(path, "ALTER TABLE known_addresses DROP COLUMN name_source");
            Sql(path, "ALTER TABLE known_addresses DROP COLUMN company_source");
            Sql(path, "DROP TABLE protocol_settings");
            Sql(path, "DROP TABLE protocol_actions");
            Sql(path, "ALTER TABLE known_addresses DROP COLUMN name");
            Sql(path, "ALTER TABLE known_addresses DROP COLUMN company");
            Sql(path, "ALTER TABLE accounts DROP COLUMN sender_name");
            Sql(path, "DROP TABLE unpacked_files");
            Sql(path, "PRAGMA user_version=20");
            SqliteConnection.ClearAllPools();
            database.LoadAccounts();
            Check(Sql(path, "PRAGMA user_version") == 26, "older database upgrades automatically");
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
            Check(Sql(path, "PRAGMA user_version") == 26, "fresh database opens while the recovery lease remains held");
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
        foreach (bool expanded in new[] { true, false })
        foreach (float points in new[] { 10f, 11f, 15f })
        {
            using var font = new Font("Segoe UI", points, FontStyle.Bold);
            using var heading = new SettingsSectionHeading("Updates & support", expanded)
            {
                Font = font, Padding = new Padding(24, 2, 0, 3), Width = 420,
                BackColor = Color.White, ForeColor = Color.Black, DividerColor = Color.White
            };
            heading.FlatAppearance.CheckedBackColor = Color.White;
            int InkRows(int height, bool referenceText = false)
            {
                heading.Height = height;
                using var bitmap = new Bitmap(heading.Width, height);
                if (referenceText)
                {
                    using var graphics = Graphics.FromImage(bitmap);
                    graphics.Clear(Color.White);
                    TextRenderer.DrawText(graphics, heading.Text, font, heading.ClientRectangle, Color.Black,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
                else heading.DrawToBitmap(bitmap, heading.ClientRectangle);
                return Enumerable.Range(0, height).Count(y =>
                    Enumerable.Range(30, bitmap.Width - 35).Any(x => bitmap.GetPixel(x, y).GetBrightness() < 0.5f));
            }
            int preferred = heading.GetPreferredSize(new Size(heading.Width, 0)).Height;
            int actual = InkRows(preferred), reference = InkRows(preferred + 20, true);
            Check(actual > 0 && actual == reference,
                $"Settings heading retains all text rows at {points}pt (expanded={expanded}, {actual}/{reference} rows)");
        }
        Directory.CreateDirectory(folder);
        using var database = new LocalDatabase(Path.Combine(folder, "lit3mail.db"));
        database.LoadAccounts();
        using var form = new MailForm(database);
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var addTab = typeof(MailForm).GetMethod("AddAccountTab", Instance)!;
        var fresh = Activator.CreateInstance(accountType, Instance, null, ["New account", "", null], null)!;
        addTab.Invoke(form, [fresh]);
        var accountPages = (Control)typeof(MailForm).GetField("accountPages", Instance)!.GetValue(form)!;
        using (var generalHost = new Form { Font = form.Font, ClientSize = new Size(830, 720), Opacity = 0 })
        {
            var general = accountPages.Controls[0];
            generalHost.Controls.Add(general);
            general.Show();
            generalHost.Show();
            Application.DoEvents();
            using var image = new Bitmap(general.Width, general.Height);
            general.DrawToBitmap(image, general.ClientRectangle);
            image.Save(Path.Combine(AppContext.BaseDirectory, "settings-general.png"));
            var link = Descendants(general).OfType<LinkLabel>().Single();
            var update = (Button)typeof(MailForm).GetField("checkForUpdates", Instance)!.GetValue(form)!;
            var edge = general.PointToClient(update.PointToScreen(Point.Empty)).X;
            var top = general.PointToClient(link.PointToScreen(Point.Empty)).Y;
            Check(Enumerable.Range(edge, 2).Any(x => Enumerable.Range(top, link.Height).Any(y =>
                Math.Abs(image.GetPixel(x, y).GetBrightness() - link.BackColor.GetBrightness()) > 0.35f)),
                "Repository link begins at the update button's left edge");
            var fields = (TableLayoutPanel)link.Parent!.Parent!;
            int authorRow = fields.GetRow(link.Parent) + 1;
            Check(fields.GetControlFromPosition(0, authorRow)?.Text == "Author:" &&
                fields.GetControlFromPosition(1, authorRow) is SettingsTextLabel { Text: "Maddie Larsen, 2026+" },
                "The author credit appears directly below the repository link");
            accountPages.Controls.Add(general);
            accountPages.Controls.SetChildIndex(general, 0);
        }
        var setup = Descendants(accountPages.Controls[accountPages.Controls.Count - 1]).ToArray();
        Check(setup.OfType<SettingsSectionHeading>().Count(section => section.Checked &&
            section.AccessibleName is "Incoming mail · IMAP" or "Outgoing mail · SMTP") == 2,
            "Initial setup shows both server sections");
        using (var setupHost = new Form { ClientSize = new Size(830, 680), Opacity = 0 })
        {
            var page = accountPages.Controls[accountPages.Controls.Count - 1];
            setupHost.Controls.Add(page);
            page.Show();
            setupHost.Show();
            var identity = setup.OfType<SettingsSectionHeading>().Single(section => section.AccessibleName == "Account identity");
            identity.Checked = false;
            setup.OfType<Button>().Single(button => button.Text == "Connect to mail servers").PerformClick();
            Check(identity.Checked && setup.OfType<TextBox>().Single(input => input.AccessibleName == "Email Address").Visible,
                "A missing email address reveals the collapsed identity fields");
        }
        foreach (var signIn in new[] { new SavedSignIn("test", "incoming", "outgoing"), new SavedSignIn("test", "same", "same") })
        {
            var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.com", null], null)!;
            accountType.GetProperty("SignIn")!.SetValue(account, signIn);
            var mailbox = accountType.GetMethod("CreateMailbox")!.Invoke(account, [signIn]);
            accountType.GetProperty("Mailbox")!.SetValue(account, mailbox);
            addTab.Invoke(form, [account]);
            var pages = (Control)typeof(MailForm).GetField("accountPages", Instance)!.GetValue(form)!;
            var controls = Descendants(pages.Controls[pages.Controls.Count - 1]).ToArray();
            var modes = controls.OfType<ComboBox>().Where(box => box.Items.Contains("STARTTLS (required)")).ToArray();
            Check(modes.Length == 2 && modes.All(box => box.SelectedIndex == 0 &&
                box.DropDownStyle == ComboBoxStyle.DropDownList), "IMAP and SMTP both default to implicit TLS");
            var theme = (ComboBox)typeof(MailForm).GetField("theme", Instance)!.GetValue(form)!;
            foreach (int index in new[] { 1, 2 })
            {
                theme.SelectedIndex = index;
                var retry = (Button)typeof(MailForm).GetField("retryPreviewAttachments", Instance)!.GetValue(form)!;
                Check(retry.FlatStyle == FlatStyle.Flat && retry.BackColor == theme.BackColor &&
                    retry.ForeColor == theme.ForeColor, $"Hidden attachment buttons match the {theme.Text} theme");
                Check(modes.All(box => box.FlatStyle == theme.FlatStyle && box.BackColor == theme.BackColor &&
                    box.ForeColor == theme.ForeColor && box.SelectedIndex == 0),
                    $"Both security dropdowns match the Settings theme picker in {theme.Text} mode");
            }
            var same = controls.OfType<CheckBox>().Single(control => control.Text == "Same as IMAP Password");
            var smtp = controls.OfType<TextBox>().Single(control => control.AccessibleName == "SMTP Password");
            Check(same.Checked == signIn.UsesSamePassword && smtp.Enabled != same.Checked,
                signIn.UsesSamePassword ? "shared saved passwords initialize the account controls correctly"
                    : "separate saved SMTP password stays separate when reconnect controls are created");
            var sections = controls.OfType<SettingsSectionHeading>().ToArray();
            var incoming = sections.Single(section => section.AccessibleName == "Incoming mail · IMAP");
            var outgoing = sections.Single(section => section.AccessibleName == "Outgoing mail · SMTP");
            Check(!incoming.Checked && !outgoing.Checked && sections.Single(section => section.AccessibleName == "Connection").Checked,
                "Connected accounts keep status visible and server details collapsed");
            if (!signIn.UsesSamePassword) continue;
            using var host = new Form { Font = form.Font, ClientSize = new Size(830, 680), Opacity = 0 };
            var page = pages.Controls[pages.Controls.Count - 1];
            host.Controls.Add(page);
            page.Show();
            host.Show();
            Application.DoEvents();
            var fields = page.Controls.OfType<TableLayoutPanel>().Single();
            Check(sections.All(section => section.ClientSize.Height >= section.Font.Height + section.Padding.Vertical +
                section.LogicalToDeviceUnits(10)), "Settings layout leaves room for descenders above each divider");
            int compact = fields.Height;
            using (var bitmap = new Bitmap(host.ClientSize.Width, host.ClientSize.Height))
            {
                page.DrawToBitmap(bitmap, page.ClientRectangle);
                bitmap.Save(Path.Combine(AppContext.BaseDirectory, "settings-account.png"));
                var title = sections.Single(section => section.AccessibleName == "Account identity");
                var label = fields.Controls.OfType<Label>().Single(item => item.Text.StartsWith("Account Name", StringComparison.Ordinal));
                int FirstLetter(Control control)
                {
                    var start = page.PointToClient(control.PointToScreen(Point.Empty));
                    return Enumerable.Range(start.X + control.Padding.Left, control.Width - control.Padding.Left)
                        .First(x => Enumerable.Range(start.Y, control.Height - 2).Any(y =>
                            Math.Abs(bitmap.GetPixel(x, y).GetBrightness() - control.BackColor.GetBrightness()) > 0.35f));
                }
                Check(Math.Abs(FirstLetter(title) - FirstLetter(label)) <= 1,
                    "Settings captions line up with the title after the arrow at the app font size");
            }
            outgoing.Checked = true;
            Application.DoEvents();
            Check(smtp.Visible && fields.Height > compact && !incoming.Checked,
                "Expanding one section reveals only its own fields");
            outgoing.Checked = false;
            Application.DoEvents();
            Check(!smtp.Visible && fields.Height == compact && same.Checked && !smtp.Enabled,
                "Collapsing server details recovers space and preserves the password link");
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
