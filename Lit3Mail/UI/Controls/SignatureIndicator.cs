namespace Lit3Mail;

internal sealed class SignatureIndicator : Button
{
    private CancellationTokenSource? pending;
    private SignatureResult? result;
    internal Guid? MessageId { get; private set; }
    internal bool HasStatus => pending is not null || result is not null;

    internal SignatureIndicator()
    {
        Dock = DockStyle.Top;
        AutoSize = true;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        TextAlign = ContentAlignment.MiddleLeft;
        Cursor = Cursors.Hand;
        AccessibleDescription = "Open S/MIME signature and certificate details";
        UseMnemonic = false;
        Visible = false;
        BackColorChanged += (_, _) => UpdateAppearance();
        Click += (_, _) =>
        {
            if (result is { } current && pending is null)
                ThemedPopup.Show(FindForm(), current.Details, "S/MIME signature details");
        };
    }

    internal void ClearStatus()
    {
        pending?.Cancel();
        pending = null;
        MessageId = null;
        result = null;
        Hide();
    }

    internal void BeginLoading(MailSummary mail, ServerMailbox? server)
    {
        bool signed = mail.SmimeSigned || server?.HasKnownSignature(mail.Id) == true;
        ClearStatus();
        if (!signed) return;
        MessageId = mail.Id;
        Enabled = false;
        Text = "Loading signed message…";
        Show();
    }

    internal void FinishLoading(Guid id)
    {
        if (IsDisposed || MessageId != id || HasStatus) return;
        result = SignatureResult.Unknown("The original message could not be loaded for verification.");
        UpdateAppearance();
        Enabled = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) pending?.Cancel();
        base.Dispose(disposing);
    }

    internal async Task CheckAsync(MailSummary mail, MailContent preview, ServerMailbox? server,
        byte[]? original, CancellationToken lifetime, Func<MailContent, Task> showEnclosed)
    {
        bool signed = (MessageId == mail.Id && !HasStatus) || mail.SmimeSigned || server?.HasKnownSignature(mail.Id) == true;
        ClearStatus();
        if (!signed) return;
        MessageId = mail.Id;
        using var check = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        pending = check;
        Enabled = false;
        Text = "Checking S/MIME signature…";
        Show();
        try
        {
            SignatureResult status;
            try
            {
                status = await Task.Run(async () =>
                {
                    if (original is not null)
                    {
                        using var input = new MemoryStream(original, writable: false);
                        return await SmimeVerification.CheckAsync(input, mail.FromAddress, preview, check.Token);
                    }
                    if (server is null)
                        return SignatureResult.Unknown("Connect to the mail server to check the original signed message.");
                    return await server.CheckSignatureAsync(mail, preview, check.Token);
                }, check.Token);
            }
            catch (Exception) when (!check.IsCancellationRequested)
            {
                status = SignatureResult.Unknown("The original message or signature could not be read. Reopen the message to retry.");
            }
            if (check.IsCancellationRequested || IsDisposed) return;
            if (status.Encapsulated is { } content)
                await showEnclosed(content);
            if (check.IsCancellationRequested || IsDisposed) return;
            result = status with { Encapsulated = null };
            UpdateAppearance();
            Enabled = true;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { }
        finally { if (pending == check) pending = null; }
    }

    private void UpdateAppearance()
    {
        if (result is null) return;
        bool dark = BackColor.GetBrightness() < 0.5f;
        (Text, ForeColor) = result.State switch
        {
            SignatureState.Verified => ("✓  Digitally signed · View details", dark ? Color.LightGreen : Color.DarkGreen),
            SignatureState.TrustUnconfirmed => ("⚠  Signature valid — certificate trust unconfirmed · View details", dark ? Color.Orange : Color.SaddleBrown),
            SignatureState.Revoked => ("✕  Certificate revoked · View details", dark ? Color.Salmon : Color.DarkRed),
            SignatureState.Invalid => ("✕  Invalid signature · View details", dark ? Color.Salmon : Color.DarkRed),
            _ => ("⚠  Signature unverified · View details", dark ? Color.Khaki : Color.SaddleBrown)
        };
        if (SystemInformation.HighContrast) ForeColor = SystemColors.ControlText;
    }
}
