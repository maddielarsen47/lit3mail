namespace Lit3Mail;

public partial class MailForm
{
    private readonly Queue<MailtoRequest> pendingMailto = new();

    public void OpenMailto(string link)
    {
        try { pendingMailto.Enqueue(MailtoRequest.Parse(link)); }
        catch (FormatException error)
        {
            ThemedPopup.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        OpenPendingMailto();
    }

    private void OpenPendingMailto()
    {
        if (backgroundShutdown || pendingMailto.Count == 0)
            return;
        if (FocusComposeWindow() || composeSession.OperationPending)
        {
            if (composeWindow is { } current && pendingMailto.Count == 1)
                current.Disposed += (_, _) => this.PostIfHandleAvailable(OpenPendingMailto);
            ThemedPopup.Show(ComposeDialogOwner, "An email link is waiting. Finish or close the current draft to open it.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var account = SelectedFolder?.Account ?? accounts.FirstOrDefault();
        if (account is null)
        {
            ThemedPopup.Show(this, "Add an email account in Settings before opening email links.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            pendingMailto.Clear();
            return;
        }
        var request = pendingMailto.Dequeue();
        PopulateSenders(account);
        (composeTo.Text, composeCc.Text, composeBcc.Text, composeSubject.Text) = ("", "", "", "");
        SetComposeBody(account);
        OpenCompose(composeTo);
        (composeTo.Text, composeCc.Text, composeBcc.Text, composeSubject.Text) =
            (request.To, request.Cc, request.Bcc, request.Subject);
        if (request.Body.Length > 0)
        {
            composeBody.SelectionStart = 0;
            composeBody.SelectionLength = 0;
            composeBody.SelectedText = request.Body + Environment.NewLine + Environment.NewLine;
        }
        if (pendingMailto.Count > 0 && composeWindow is { } window)
            window.Disposed += (_, _) => this.PostIfHandleAvailable(OpenPendingMailto);
    }
}

