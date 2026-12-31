using Microsoft.Data.Sqlite;

namespace Lit3Mail;

public partial class MailForm
{
    private const string SavedMessagesStatus = "Could not refresh from the mail server. Showing saved messages.";

    private readonly Button localDrafts = new()
    {
        Text = "Local Drafts", Dock = DockStyle.Bottom, Height = 30, FlatStyle = FlatStyle.Flat
    };

    private int localDraftCountRequest;

    // Each reply window owns its editor and its in-flight sends, but all of
    // them save into the same local draft list.
    private MailForm? LocalDraftEditor(Guid id) => replyEditors.FirstOrDefault(editor =>
        editor.composeWindow is { Visible: true } && editor.composeSession.EditingLocalDraft == id);

    private bool LocalDraftSending(Guid id) =>
        sendingSessions.Any(session => session.EditingLocalDraft == id) ||
        replyEditors.Any(editor => editor.sendingSessions.Any(session => session.EditingLocalDraft == id));

    private async Task RefreshLocalDraftCountAsync()
    {
        if (composeOwner is not null)
        {
            await composeOwner.RefreshLocalDraftCountAsync();
            return;
        }
        if (database is null || IsDisposed || Disposing)
            return;
        int request = ++localDraftCountRequest;
        try
        {
            long count = await Task.Run(database.CountLocalDrafts);
            if (!IsDisposed && !Disposing && request == localDraftCountRequest)
            {
                localDrafts.Text = $"Local Drafts ({count:N0})";
                localDrafts.Font = count > 0 ? unreadFont : Font;
            }
        }
        catch (SqliteException)
        {
            if (!IsDisposed && !Disposing && request == localDraftCountRequest)
            {
                localDrafts.Text = "Local Drafts";
                localDrafts.Font = Font;
            }
        }
    }

    private async Task<Guid?> ChooseLocalDraftAsync(LocalDatabase store)
    {
        var drafts = await Task.Run(store.ListLocalDrafts, mailboxLifetime.Token);
        if (IsDisposed || Disposing)
            return null;
        using var picker = new Form
        {
            Text = "Local Drafts", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(530, 300), MinimizeBox = false, MaximizeBox = false
        };
        var list = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Drafts saved on this computer", HorizontalScrollbar = true };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(6) };
        var open = new Button { Text = "Open", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
        var delete = new Button { Text = "Delete", AutoSize = true, Enabled = false };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var description = new Label
        {
            Text = "Drafts saved on this computer. Open a draft to edit, save, or send it.",
            Dock = DockStyle.Top, Height = 32, Padding = new Padding(6)
        };
        actions.Controls.AddRange([open, delete, close]);
        picker.Controls.AddRange([list, actions, description]);
        ThemedPopup.ApplyTo(picker);
        picker.AcceptButton = open;
        picker.CancelButton = close;
        list.Items.AddRange(drafts.Cast<object>().ToArray());
        if (list.Items.Count == 0)
        {
            ThemedPopup.Show(this, "There are no drafts saved on this computer.", Text);
            return null;
        }
        void UpdateActions()
        {
            var selected = list.SelectedItem as LocalDraftEntry;
            open.Enabled = list.Enabled && selected is not null && !LocalDraftSending(selected.Id);
            delete.Enabled = open.Enabled && LocalDraftEditor(selected!.Id) is null;
        }
        list.SelectedIndexChanged += (_, _) => UpdateActions();
        list.DoubleClick += (_, _) =>
        {
            if (open.Enabled && list.SelectedItem is LocalDraftEntry)
                picker.DialogResult = DialogResult.OK;
        };
        delete.Click += async (_, _) =>
        {
            if (list.SelectedItem is not LocalDraftEntry draft || LocalDraftSending(draft.Id) ||
                LocalDraftEditor(draft.Id) is not null ||
                ThemedPopup.Show(picker, "Delete this local draft?", picker.Text, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            int index = list.SelectedIndex;
            list.Enabled = open.Enabled = delete.Enabled = false;
            try
            {
                await Task.Run(() => store.DeleteLocalDraft(draft.Id));
                if (picker.IsDisposed)
                    return;
                list.Items.RemoveAt(index);
                await RefreshLocalDraftCountAsync();
                if (picker.IsDisposed)
                    return;
                list.SelectedIndex = Math.Min(index, list.Items.Count - 1);
            }
            catch (SqliteException)
            {
                if (!picker.IsDisposed)
                    ThemedPopup.Show(picker, "Could not delete the local draft. Try again.", picker.Text);
            }
            finally
            {
                if (!picker.IsDisposed)
                {
                    list.Enabled = true;
                    UpdateActions();
                }
            }
        };
        list.SelectedIndex = 0;
        return picker.ShowDialog(ComposeDialogOwner) == DialogResult.OK && list.SelectedItem is LocalDraftEntry selected ? selected.Id : null;
    }

    private static bool NetworkUnavailable() => !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();

    private static string MailOperationError(Exception error, string fallback)
    {
        if (NetworkUnavailable())
            return "The computer appears to be offline. Reconnect and try again.";
        return error switch
        {
            DeliveryUncertainException => error.Message,
            NotSupportedException => error.Message,
            MailKit.Security.AuthenticationException => "The server rejected the sign-in. Check your account settings.",
            MailKit.Security.SslHandshakeException => "Could not establish a secure connection. Check your server settings.",
            TimeoutException or System.Net.Sockets.SocketException or IOException =>
                "The mail server could not be reached or the connection was interrupted. Check your connection and try again.",
            _ => fallback
        };
    }
}
