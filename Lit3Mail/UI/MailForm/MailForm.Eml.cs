using MimeKit;

namespace Lit3Mail;

public partial class MailForm
{
    private readonly Button openEml = new() { Text = "Open EML...", AutoSize = true, Dock = DockStyle.Bottom };
    private MailSummary? openedEml;
    private string? openedEmlPath;
    private ToolTip? selectionPathTip;
    private MailSummary? PreviewMessage => openedEml ?? SelectedMessage;
    private int emlOpenVersion;

    private void UpdateMessageSelectionCount()
    {
        if (rebuildingRows)
            return;
        int selectedCount = messages.SelectedRows.Count;
        notSpam.Visible = openedEml is null && CanMarkNotSpam(SelectedFolder);
        notSpam.Enabled = notSpam.Visible && selectedCount > 0 && !NetworkUnavailable() && !updatingMessageFolders;
        bool fromSent = SelectedFolder?.Folder == "Sent";
        string targetFolder = fromSent ? "Inbox" : "Sent";
        findRelatedBySubject.Visible = SelectedFolder?.Folder is "Inbox" or "Sent";
        findRelatedBySubject.AccessibleName = $"Find emails in {targetFolder} with this subject";
        findRelatedBySubject.Tag = ToolbarIcon.Send;
        subjectSearchHints?.SetToolTip(findRelatedBySubject, $"Search {targetFolder} for this email's subject");
        findRelatedBySubject.Invalidate();
        findRelatedBySubject.Enabled = openedEml is null && SelectedMessage is { } message &&
            !string.IsNullOrWhiteSpace(message.Subject);
        popOutPreview.Enabled = openedEml is not null || selectionMade && selectedCount == 1;
        bool filePreview = openedEml is not null && selectedCount == 0;
        messageSelectionCount.Text = filePreview ? openedEmlPath : $"{selectedCount:N0} selected";
        selectionPathTip?.SetToolTip(messageSelectionCount, filePreview ? openedEmlPath : null);
    }

    private async Task PickEmlAsync()
    {
        using var picker = new OpenFileDialog
        {
            Filter = "Email message (*.eml)|*.eml", CheckFileExists = true, RestoreDirectory = true
        };
        if (picker.ShowDialog(ComposeDialogOwner) == DialogResult.OK)
            await OpenEmlAsync(picker.FileName);
    }

    public async Task OpenEmlAsync(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            var token = mailboxLifetime.Token;
            var loaded = await Task.Run(async () =>
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    81920, FileOptions.Asynchronous);
                if (stream.Length > ComposeAttachmentLimits.MaxDraftMessageBytes)
                    throw new IOException("The email exceeds the 80 MiB file limit.");
                byte[] original = new byte[checked((int)stream.Length)];
                await stream.ReadExactlyAsync(original, token);
                using var source = new MemoryStream(original, writable: false);
                using var message = await MimeMessage.LoadAsync(source, token);
                var content = await ServerMailbox.ReadMessageContentAsync(message, token);
                // Keep the original snapshot for export and lazily decode files, even if the EML is moved.
                var files = ServerMailbox.FileAttachments(message).Select((part, index) =>
                    new MailAttachmentInfo(index.ToString(), part.ContentDisposition?.FileName ?? part.ContentType.Name ??
                        (part is MessagePart ? "message.eml" : "attachment"), part.ContentType.MimeType)
                    {
                        CopyLocal = (output, ct) => Task.Run(async () =>
                        {
                            using var input = new MemoryStream(original, writable: false);
                            using var copy = await MimeMessage.LoadAsync(input, persistent: true, cancellationToken: ct);
                            await ServerMailbox.WriteAttachmentDataAsync(ServerMailbox.FileAttachments(copy).ElementAt(index), output, ct);
                        }, ct)
                    }).ToArray();
                content = content with { AttachmentList = files };
                var summary = new MailSummary(Guid.NewGuid(), "", true, false, files.Length > 0,
                    message.Subject ?? "(No subject)", "", message.Date.LocalDateTime,
                    message.From.ToString(), message.To.ToString(), message.Cc.ToString(), message.ReplyTo.ToString(),
                    Contacts: MailContact.FromHeaders(message.From, message.To, message.Cc, message.Bcc, message.ReplyTo, message.Headers),
                    Protocols: MessageProtocolDetails.FromHeaders(message.Headers) with { DeliveryReport = MailProtocols.DescribeReport(message) },
                    SmimeSigned: SmimeVerification.FindSignedBody(message.Body) is not null);
                return (Summary: summary, Content: content, Original: original);
            }, token);
            if (IsDisposed || token.IsCancellationRequested)
                return;

            PopOutPreview(loaded.Summary, loaded.Content, loaded.Original);
        }
        catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            if (!IsDisposed)
                ThemedPopup.Show(this, $"Could not open the email file. {error.Message}", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
