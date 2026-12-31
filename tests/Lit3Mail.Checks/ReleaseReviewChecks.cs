using Lit3Mail;
using System.Diagnostics;

internal static partial class Program
{
    private static void CheckRepeatedMailChecks(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "refresh.db"));
        using var form = new MailForm(store);
        _ = form.Handle;
        var requests = new List<TaskCompletionSource<IReadOnlyDictionary<string, FolderCount>>>();
        var summaries = new TaskCompletionSource<IReadOnlyList<MailSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mailbox = new SlowCountsMailbox { ListHandler = (_, token) => summaries.Task.WaitAsync(token), CountsHandler = token =>
        {
            var pending = new TaskCompletionSource<IReadOnlyDictionary<string, FolderCount>>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add(pending);
            return pending.Task.WaitAsync(token);
        }};
        var accountType = typeof(MailForm).GetNestedType("MailAccount", System.Reflection.BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.test", mailbox], null)!;
        var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
        accounts.Clear(); accounts.Add(account);
        var button = (Button)typeof(MailForm).GetField("checkMail", Instance)!.GetValue(form)!;
        var status = (Label)typeof(MailForm).GetField("batchStatus", Instance)!.GetValue(form)!;
        void Click() => typeof(Control).GetMethod("OnClick", Instance, null, [typeof(EventArgs)], null)!.Invoke(button, [EventArgs.Empty]);
        void WaitUntil(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
            Check(condition(), "Queued mail check advances without being dropped");
        }
        var selected = typeof(MailForm).GetField("selectedFolder", Instance)!;
        selected.SetValue(form, Activator.CreateInstance(selected.FieldType, Instance, null, [account, "Inbox"], null));
        Task Load(TimeSpan timeout) => (Task)typeof(MailForm).GetMethod("ShowFolder", Instance)!.Invoke(form,
            [null, false, false, false, false, false, true, true, timeout, null, null])!;
        var stalled = Load(TimeSpan.FromMilliseconds(100));
        WaitUntil(() => stalled.IsCompleted);
        Check(stalled.IsCompletedSuccessfully && status.Text.Contains("server stopped responding"),
            "A stalled folder load reports a server timeout");
        typeof(MailForm).GetField("refreshingManually", Instance)!.SetValue(form, true);
        var olderSummaryLoad = Load(TimeSpan.FromSeconds(30));
        Click();
        WaitUntil(() => olderSummaryLoad.IsCompleted);
        Check(olderSummaryLoad.IsCompletedSuccessfully && requests.Count == 0 && status.Text == "Mail check queued...",
            "Clicking Check again cancels the older download without replacing the queued status with a timeout");
        typeof(MailForm).GetField("refreshingManually", Instance)!.SetValue(form, false);
        summaries.SetResult([]);
        WaitUntil(() => requests.Count == 1);
        Click(); Click();
        Check(status.Text == "Mail check queued..." && requests.Count == 1,
            "Repeated button clicks show immediate feedback and queue behind the active check");
        for (int index = 0; index < 3; index++)
        {
            WaitUntil(() => requests.Count == index + 1);
            Check(index == 0 ? status.Text == "Mail check queued..." : status.Text == "Inboxes refreshed. Checking remaining folders...",
                "Each queued click starts a fresh server check and shows its stage");
            requests[index].SetResult(new Dictionary<string, FolderCount>());
            WaitUntil(() => index < 2 ? requests.Count == index + 2 :
                ((Task)typeof(MailForm).GetField("manualCheckQueue", Instance)!.GetValue(form)!).IsCompleted);
        }
        Check(status.Text == "Mail updated.", "Repeated checks finish with completion feedback");
        Click();
        WaitUntil(() => requests.Count == 4);
        requests[3].SetResult(new Dictionary<string, FolderCount>());
        WaitUntil(() => ((Task)typeof(MailForm).GetField("manualCheckQueue", Instance)!.GetValue(form)!).IsCompleted);
        Check(status.Text == "Mail updated.", "The button still starts another check after the queue has drained");
    }

    private static void CheckExportSelection(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "selection.db"));
        using var form = new MailForm(store);
        _ = form.Handle;
        var grid = (DataGridView)typeof(MailForm).GetField("messages", Instance)!.GetValue(form)!;
        var first = new MailSummary(Guid.NewGuid(), "Inbox", true, false, false, "First", "Sender",
            DateTime.Now, "sender@example.test", "reader@example.test", "", "");
        var second = first with { Id = Guid.NewGuid(), Subject = "Second" };
        foreach (var mail in new[] { first, second })
            grid.Rows.Add((DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [mail])!);
        grid.CurrentCell = grid.Rows[0].Cells[3];
        grid.Rows[0].Selected = true;
        typeof(MailForm).GetField("selectionMade", Instance)!.SetValue(form, true);
        typeof(MailForm).GetField("selectedMessageId", Instance)!.SetValue(form, first.Id);
        void RightClick(int row) => typeof(DataGridView).GetMethod("OnCellMouseDown", Instance, null, [typeof(DataGridViewCellMouseEventArgs)], null)!.Invoke(grid,
            [new DataGridViewCellMouseEventArgs(3, row, 1, 1, new MouseEventArgs(MouseButtons.Right, 1, 1, 1, 0))]);
        RightClick(1);
        Check(grid.SelectedRows.Count == 1 && grid.Rows[1].Selected &&
            (Guid?)typeof(MailForm).GetField("selectedMessageId", Instance)!.GetValue(form) == second.Id,
            "Right-click export selects the clicked email and synchronizes its preview identity");
        grid.Rows[0].Selected = true;
        RightClick(1);
        Check(grid.SelectedRows.Count == 2, "Right-click export preserves an existing multiple-message selection");
    }

    private static void CheckRetryUncertainty(string folder)
    {
        Directory.CreateDirectory(folder);
        Exception? failure = null;
        using var pump = new Form { ShowInTaskbar = false, Opacity = 0 };
        pump.Shown += async (_, _) =>
        {
            try
            {
                using var store = new LocalDatabase(Path.Combine(folder, "retry.db"));
                using var form = new MailForm(store);
                _ = form.Handle;
                OutgoingMail? attempted = null;
                var mailbox = new SlowCountsMailbox { SendHandler = (mail, _) =>
                {
                    attempted = mail;
                    throw new IOException("Simulated failure checking Sent before a retry");
                }};
                var accountType = typeof(MailForm).GetNestedType("MailAccount", System.Reflection.BindingFlags.NonPublic)!;
                var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.test", mailbox], null)!;
                var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
                accounts.Clear(); accounts.Add(account);
                var entryType = typeof(MailForm).GetNestedType("FolderEntry", System.Reflection.BindingFlags.NonPublic)!;
                typeof(MailForm).GetField("selectedFolder", Instance)!.SetValue(form,
                    Activator.CreateInstance(entryType, Instance, null, [account, "Drafts"], null));
                var summary = new MailSummary(Guid.NewGuid(), "Drafts", true, false, false, "Retry test", "", DateTime.Now,
                    "test@example.test", "reader@example.test", "", "");
                var grid = (DataGridView)typeof(MailForm).GetField("messages", Instance)!.GetValue(form)!;
                grid.Rows.Add((DataGridViewRow)typeof(MailForm).GetMethod("CreateMessageRow", Instance)!.Invoke(form, [summary])!);
                typeof(MailForm).GetMethod("SetComposeBody", Instance)!.Invoke(form, [account, null, null, false]);
                var to = (TextBox)typeof(MailForm).GetField("composeTo", Instance)!.GetValue(form)!;
                to.Text = "reader@example.test";
                ((TextBox)typeof(MailForm).GetField("composeSubject", Instance)!.GetValue(form)!).Text = "Retry test";
                var session = typeof(MailForm).GetField("composeSession", Instance)!.GetValue(form)!;
                var draftType = typeof(MailForm).GetNestedType("EditingDraft", System.Reflection.BindingFlags.NonPublic)!;
                session.GetType().GetField("EditingServerDraft", Instance)!.SetValue(session,
                    Activator.CreateInstance(draftType, Instance, null, [account, mailbox, summary.Id, summary], null));
                session.GetType().GetField("SubmissionId", Instance)!.SetValue(session, "earlier-attempt@example.test");
                session.GetType().GetField("DeliveryUncertain", Instance)!.SetValue(session, true);
                typeof(MailForm).GetMethod("OpenCompose", Instance)!.Invoke(form, [to, true]);
                int confirmations = 0;
                using var confirm = new System.Windows.Forms.Timer { Interval = 30 };
                confirm.Tick += (_, _) =>
                {
                    var popup = Application.OpenForms.Cast<Form>().FirstOrDefault(window =>
                        window.AcceptButton is Button { DialogResult: DialogResult.Yes } ||
                        window.Controls.OfType<FlowLayoutPanel>().Any(panel => panel.Controls.OfType<Button>().Any(button => button.DialogResult == DialogResult.Yes)));
                    if (popup is null) return;
                    IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(child => new[] { child }.Concat(Descendants(child)));
                    var yes = Descendants(popup).OfType<Button>().FirstOrDefault(button => button.DialogResult == DialogResult.Yes);
                    if (yes is not null) { confirmations++; yes.PerformClick(); }
                };
                confirm.Start();
                var send = (Task)typeof(MailForm).GetMethod("SendComposeAsync", Instance)!.Invoke(form, null)!;
                Check(grid.Rows.Count == 0 && attempted is null, "Draft disappears before submission starts");
                await send.WaitAsync(TimeSpan.FromSeconds(10));
                confirm.Stop();
                Check(grid.Rows.Count == 1 && grid.Rows[0].Tag is MailSummary restored && restored.Id == summary.Id,
                    "Failed submission restores the original draft");
                Check(confirmations == 2 && attempted is { RetryUncertain: true, SubmissionId: "earlier-attempt@example.test" },
                    "An unchanged uncertain-send retry retains its identity and requires explicit duplicate-send confirmation");
                var saved = store.ListLocalDrafts().Select(entry => store.LoadLocalDraft(entry.Id)!).Single();
                var reopenedSession = typeof(MailForm).GetField("composeSession", Instance)!.GetValue(form)!;
                Check(saved.Editor.DeliveryUncertain && saved.Editor.SubmissionId == "earlier-attempt@example.test" &&
                    (bool)reopenedSession.GetType().GetField("DeliveryUncertain", Instance)!.GetValue(reopenedSession)!,
                    "A failure before resubmission preserves uncertainty both in the editor and across restart");
                ((TextBox)typeof(MailForm).GetField("composeSubject", Instance)!.GetValue(form)!).Text = "Edited after retry";
                var autoSave = (Task<bool>)typeof(MailForm).GetMethod("AutoSaveComposeAsync", Instance)!.Invoke(form, null)!;
                Check(await autoSave, "Edited uncertain draft saves automatically");
                var edited = store.ListLocalDrafts().Select(entry => store.LoadLocalDraft(entry.Id)!).Single();
                Check(edited.Editor.Subject == "Edited after retry" && edited.Editor.SubmissionId is null &&
                    edited.Editor.DeliveryUncertain, "Edits retain the warning but cannot match the old Sent copy after restart");
            }
            catch (Exception error) { failure = error; }
            finally { pump.Close(); }
        };
        Application.Run(pump);
        if (failure is not null) throw new Exception("Uncertain retry regression failed", failure);
    }
}
