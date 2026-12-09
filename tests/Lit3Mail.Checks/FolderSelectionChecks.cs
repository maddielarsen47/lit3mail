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
            }
            catch (Exception error) { failure = error; }
            finally { host.Close(); }
        };
        Application.Run(host);
        if (failure is not null) throw new InvalidOperationException("Folder selection checks failed", failure);
    }
}
