using System.Reflection;
using Lit3Mail;

internal static partial class Program
{
    private static void CheckFolderSelections(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "mail.db"));
        using var form = new MailForm(store);
        object Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(form)!;
        var account = ((System.Collections.IList)Field("accounts"))[0]!;
        var accountType = account.GetType();
        var id = (Guid)accountType.GetProperty("Id")!.GetValue(account)!;
        string key = (string)accountType.GetMethod("ConnectionKey")!.Invoke(account, null)!;
        MailSummary Mail(string name, string source) => new(Guid.NewGuid(), source, true, false, false,
            name, "Sender", DateTime.Now, "sender@example.test", "me@example.test", "", "");
        var inbox = new[] { Mail("First", "Inbox"), Mail("Remember this", "Inbox") };
        var sent = Mail("Sent selection", "Sent");
        store.SaveFolderCache(id, "Inbox", key, inbox);
        store.SaveFolderCache(id, "Sent", key, [sent]);
        var grid = (DataGridView)Field("messages");
        var selectFolder = typeof(MailForm).GetMethod("SelectFolder", Instance)!;
        using var host = new Form { Opacity = 0, ShowInTaskbar = false };
        Exception? failure = null;
        host.Shown += async (_, _) =>
        {
            try
            {
                typeof(MailForm).GetMethod("RebuildFolders", Instance)!.Invoke(form, [account, "Inbox", false]);
                async Task Navigate(string name)
                {
                    selectFolder.Invoke(form, [account, name]);
                    for (int i = 0; i < 100 && (grid.Rows.Count == 0 || Field("folderLoad") is not null); i++)
                        await Task.Delay(20);
                }
                await Navigate("Inbox");
                typeof(MailForm).GetMethod("RenderFolder", Instance)!.Invoke(form, [inbox, inbox[1], false, false]);
                await Navigate("Sent");
                typeof(MailForm).GetMethod("RenderFolder", Instance)!.Invoke(form, [new[] { sent }, sent, false, false]);
                await Navigate("Inbox");
                Check(grid.SelectedRows.Count == 1 && ((MailSummary)grid.SelectedRows[0].Tag!).Id == inbox[1].Id,
                    "Returning to Inbox restores its previously selected message");
                await Navigate("Sent");
                Check(grid.SelectedRows.Count == 1 && ((MailSummary)grid.SelectedRows[0].Tag!).Id == sent.Id,
                    "Each folder retains its own selection");
                store.SaveFolderCache(id, "Inbox", key, [inbox[0]]);
                await Navigate("Inbox");
                Check(grid.SelectedRows.Count == 0, "A removed message does not cause a different message to be selected");
                var outlook = inbox[0] with { Attachments = true, TnefOnly = true };
                var regular = inbox[1] with { Attachments = true };
                store.SaveFolderCache(id, "Inbox", key, [outlook, regular]);
                void RefreshRows() => typeof(MailForm).GetMethod("RenderFolder", Instance)!.Invoke(form,
                    [store.LoadFolderCache(id, "Inbox", key), outlook, false, false]);
                bool Clip(MailSummary item) => (bool)grid.Rows.Cast<DataGridViewRow>()
                    .Single(row => ((MailSummary)row.Tag!).Id == item.Id).Cells[2].Value!;
                RefreshRows();
                Check(!Clip(outlook) && Clip(regular), "Cached TNEF wrapper alone does not show a paperclip");
                var source = new SlowCountsMailbox();
                async Task Preview(byte[] data)
                {
                    source.AttachmentData = new();
                    source.AttachmentData.SetResult(data);
                    MailAttachmentInfo[] files = [new("2", "winmail.dat", "application/ms-tnef")];
                    await (Task)typeof(MailForm).GetMethod("LoadPreviewAttachmentsAsync", Instance)!.Invoke(form,
                        [source, outlook.Id, Field("previewRequest"), files])!;
                }
                await Preview(WinmailSample("report.txt"));
                Check(Clip(outlook), "Unpacking a real file adds the paperclip");
                await Navigate("Sent");
                await Navigate("Inbox");
                Check(Clip(outlook), "Resolved paperclip survives folder navigation");
                typeof(MailForm).GetMethod("SortMessagesByColumn", Instance)!.Invoke(form, [2]);
                await Preview(WinmailSample("image.png", outlook: true));
                Check(!Clip(outlook) && Clip(regular), "Signature-only preview clears only its own paperclip");
                Check(((MailSummary)grid.Rows[0].Tag!).Id == regular.Id,
                    "Paperclip sorting uses the decoded attachment result");
                var endpoint = new MailEndpoint("mail.example.test", 993, "test", "", false);
                var server = new ServerMailbox(endpoint, endpoint);
                accountType.GetProperty("Mailbox")!.SetValue(account, server);
                int downloads = 0;
                var wrapper = new MailAttachmentInfo("2", "winmail.dat", "application/ms-tnef")
                {
                    CopyLocal = (stream, token) =>
                    {
                        downloads++;
                        return stream.WriteAsync(WinmailSample("report.txt"), token).AsTask();
                    }
                };
                await TnefAttachments.ResolveAsync(server, outlook.Id, [wrapper], default);
                var reused = await TnefAttachments.ResolveAsync(server, outlook.Id, [wrapper], default);
                Check(downloads == 1 && reused.Single().FileName == "report.txt",
                    "Reopening a small Outlook attachment reuses its decoded file");
                accountType.GetProperty("Counts")!.SetValue(account,
                    new Dictionary<string, FolderCount> { ["Inbox"] = new(2, 3) });
                // Hold the worker so we can inspect queued refreshes without connecting.
                typeof(MailForm).GetField("processingCache", Instance)!.SetValue(form, true);
                var adjust = typeof(MailForm).GetMethod("AdjustFolderCount", Instance)!;
                var queue = (System.Collections.IEnumerable)Field("cacheQueue");
                adjust.Invoke(form, [account, "Inbox", -1, 0]);
                Check(!queue.Cast<object>().Any(), "Reading a message does not interrupt inbox prefetch with a relist");
                adjust.Invoke(form, [account, "Inbox", -1, -1]);
                Check(queue.Cast<object>().Any(), "Moving a message still queues a folder refresh");
            }
            catch (Exception error) { failure = error; }
            finally { host.Close(); }
        };
        Application.Run(host);
        if (failure is not null) throw new InvalidOperationException("Folder selection checks failed", failure);
    }
}
