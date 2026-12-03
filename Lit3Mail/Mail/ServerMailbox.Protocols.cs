using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MimeKit;
using MimeKit.Cryptography;

namespace Lit3Mail;

internal sealed partial class ServerMailbox
{
    private async Task<MimeMessage> LoadProtocolMessageAsync(Guid id, CancellationToken token)
    {
        using var client = CreateImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadOnly, token);
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.Size, token);
        if (summaries.FirstOrDefault()?.Size is not { } size || size > ComposeAttachmentLimits.MaxDraftMessageBytes)
            throw new IOException("The message exceeds the 80 MiB message-details download limit or its size could not be verified.");
        return await folder.GetMessageAsync(uid, token);
    }

    public async Task<MessageProtocolDetails> LoadProtocolDetailsAsync(Guid id, CancellationToken token)
    {
        using var message = await LoadProtocolMessageAsync(id, token);
        return MessageProtocolDetails.FromHeaders(message.Headers) with { DeliveryReport = MailProtocols.DescribeReport(message) };
    }

    public async Task<Uri> VerifyOneClickUnsubscribeAsync(Guid id, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        token = timeout.Token;
        using var message = await LoadProtocolMessageAsync(id, token);
        var target = OneClickTarget(message);
        if (await VerifyUnsubscribeSignatureAsync(message, new DkimDnsKeys(), token)) return target;
        throw new InvalidOperationException("One-click unsubscribe could not be verified. No unsubscribe request was sent.");
    }

    internal static async Task<bool> VerifyUnsubscribeSignatureAsync(MimeMessage message, IDkimPublicKeyLocator keys, CancellationToken token)
    {
        _ = OneClickTarget(message);
        var verifier = new DkimVerifier(keys);
        foreach (var signature in message.Headers.Where(header => header.Id == HeaderId.DkimSignature).Take(10))
        {
            if (!CoversUnsubscribeHeaders(signature.Value) ||
                !System.Text.RegularExpressions.Regex.IsMatch(signature.Value, @"(?:^|;)\s*a\s*=\s*(?:rsa-sha256|ed25519-sha256)\s*(?:;|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            try
            {
                if (await verifier.VerifyAsync(message, signature, token)) return true;
            }
            catch (Exception error) when (error is FormatException or MimeKit.ParseException or
                System.Security.Cryptography.CryptographicException or NotSupportedException or IOException)
            {
                // A malformed or unverifiable signature does not validate the target.
            }
        }
        return false;
    }

    internal static Uri OneClickTarget(MimeMessage message)
    {
        if (message.Headers.Count(header => header.Field.Equals("List-Unsubscribe", StringComparison.OrdinalIgnoreCase)) != 1 ||
            message.Headers.Count(header => header.Field.Equals("List-Unsubscribe-Post", StringComparison.OrdinalIgnoreCase)) != 1)
            throw new FormatException("Unsubscribe headers are missing or ambiguous.");
        var details = MessageProtocolDetails.FromHeaders(message.Headers);
        if (!details.OneClick || details.UnsubscribeLinks.FirstOrDefault(link => link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) is not { } target ||
            !Uri.TryCreate(target, UriKind.Absolute, out var uri) || !RemoteMailImages.IsWebImageUrl(uri))
            throw new FormatException("This message has no supported one-click unsubscribe URL.");
        return uri;
    }

    internal static bool CoversUnsubscribeHeaders(string signature)
    {
        var tags = signature.Split(';').Select(part => part.Split('=', 2)).Where(parts => parts.Length == 2 && parts[0].Trim() == "h").ToArray();
        if (tags.Length != 1) return false;
        var fields = tags[0][1].Split(':', StringSplitOptions.TrimEntries);
        return fields.Contains("list-unsubscribe", StringComparer.OrdinalIgnoreCase) && fields.Contains("list-unsubscribe-post", StringComparer.OrdinalIgnoreCase);
    }

    private async Task<SentMailResult?> FindAcceptedSubmissionAsync(MimeMessage message, string messageId, OutgoingMail mail, CancellationToken token)
    {
        using var imap = CreateImapClient();
        await ConnectAsync(imap, incoming, token);
        var sent = (await FindFoldersAsync(imap, token, "Sent")).GetValueOrDefault("Sent");
        if (sent is null) return null;
        await sent.OpenAsync(FolderAccess.ReadOnly, token);
        var matches = await sent.SearchAsync(MailKit.Search.SearchQuery.HeaderContains("Message-ID", "<" + messageId + ">"), token);
        if (matches.Count == 0) return null;
        var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
            MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure, MessageProtocolDetails.HeaderNames);
        var summaries = await sent.FetchAsync(matches, request, token);
        var exact = summaries.LastOrDefault(summary => string.Equals(summary.Envelope?.MessageId, messageId, StringComparison.Ordinal));
        return exact is null ? null : new SentMailResult(ConvertSummaries(sent, "Sent", new[] { exact }, 1).Single(),
            "Delivery confirmed by the matching Sent message. The message was not sent again.");
    }

    public async Task SendReadReceiptAsync(MailSummary original, string sender, string messageId, CancellationToken token)
    {
        using var message = MailProtocols.CreateReadReceipt(original, sender, messageId);
        using var client = new NotificationSmtpClient(false);
        await ConnectAsync(client, outgoing, token);
        var options = MailProtocols.SubmissionFormat(message, client.Capabilities, false);
        var progress = new SubmissionProgress();
        try
        {
            // An empty SMTP reverse path prevents receipt/bounce loops (RFC 8098).
            await client.SendAsync(options, message, new MailboxAddress("", ""), message.To.Mailboxes, token, progress);
        }
        catch (Exception error) when (IsUncertainSubmission(error, progress.Started || client.RecipientAccepted))
        {
            throw new DeliveryUncertainException(messageId, error);
        }
    }

    internal sealed class SubmissionProgress : ITransferProgress
    {
        public bool Started { get; private set; }
        public void Report(long bytesTransferred, long totalSize) => Started = true;
        public void Report(long bytesTransferred) => Started = true;
    }

    internal static bool IsUncertainSubmission(Exception error, bool transferring) => transferring &&
        error is not SmtpCommandException && error is (IOException or MailKit.ProtocolException or OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException);
}
