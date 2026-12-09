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
        var account = SelectedFolder?.Account ?? accounts.FirstOrDefault();
        if (account is null)
        {
            ThemedPopup.Show(this, "Add an email account in Settings before opening email links.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            pendingMailto.Clear();
            return;
        }
        while (pendingMailto.Count > 0)
            (composeOwner ?? this).CreateReplyEditor().OpenMailtoCompose(account, pendingMailto.Dequeue());
    }

    private void OpenMailtoCompose(MailAccount account, MailtoRequest request)
    {
        OpenNewCompose(account);
        (composeTo.Text, composeCc.Text, composeBcc.Text, composeSubject.Text) =
            (request.To, request.Cc, request.Bcc, request.Subject);
        composeAddressDetails.Checked = HasComposeAddressDetails();
        if (request.Body.Length > 0)
        {
            composeBody.SelectionStart = 0;
            composeBody.SelectionLength = 0;
            composeBody.SelectedText = request.Body + Environment.NewLine + Environment.NewLine;
        }
    }
}

