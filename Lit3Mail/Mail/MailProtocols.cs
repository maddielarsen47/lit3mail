using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using MimeKit.Cryptography;

namespace Lit3Mail;

internal sealed class DeliveryUncertainException(string submissionId, Exception cause)
    : IOException("Delivery could not be confirmed. Check Sent before retrying; another send could create a duplicate.", cause)
{
    public string SubmissionId { get; } = submissionId;
}

internal sealed record MessageProtocolDetails(string? MessageId, string? ReturnPath, string[] AuthenticationResults,
    string[] UnsubscribeLinks, bool OneClick, string? ReceiptTo, string? ReceiptOptions, bool Automatic,
    string? DeliveryReport = null)
{
    internal static readonly string[] HeaderNames = ["Reply-To", "References", "Organization", "X-Organization", "X-Company",
        "Message-ID", "Return-Path", "Authentication-Results", "List-Unsubscribe", "List-Unsubscribe-Post",
        "Disposition-Notification-To", "Disposition-Notification-Options", "Auto-Submitted", "Content-Type"];

    internal static MessageProtocolDetails FromHeaders(HeaderList? headers) => new(
        headers?["Message-ID"]?.Trim().Trim('<', '>'), headers?["Return-Path"],
        headers?.Where(header => header.Id == HeaderId.AuthenticationResults).Select(header => header.Value).ToArray() ?? [],
        Regex.Matches(headers?["List-Unsubscribe"] ?? "", "<([^<>]+)>").Select(match => match.Groups[1].Value.Trim())
            .Where(link => Uri.TryCreate(link, UriKind.Absolute, out var uri) &&
                (uri.Scheme == "https" && uri.UserInfo.Length == 0 || uri.Scheme == "mailto")).Take(10).ToArray(),
        string.Equals(headers?["List-Unsubscribe-Post"]?.Trim(), "List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase),
        headers?["Disposition-Notification-To"], headers?["Disposition-Notification-Options"],
        headers?["Auto-Submitted"] is { } automatic && !automatic.Trim().Equals("no", StringComparison.OrdinalIgnoreCase) ||
            ContentType.TryParse(headers?["Content-Type"], out var contentType) && contentType.IsMimeType("multipart", "report"));

    internal string DescribeAuthentication(IEnumerable<string> trustedServices) => string.Join(Environment.NewLine + Environment.NewLine,
        AuthenticationResults.Select(value =>
        {
            if (!TryParseAuthentication(value, out var parsed)) return "Malformed, unverified authentication header: " + value;
            bool trusted = trustedServices.Contains(parsed!.AuthenticationServiceIdentifier, StringComparer.OrdinalIgnoreCase);
            return (trusted ? "Trusted receiving-server report: " : "Unverified header report: ") + parsed.AuthenticationServiceIdentifier +
                Environment.NewLine + string.Join(Environment.NewLine, parsed.Results.Select(result =>
                    $"{result.Method}: {result.Result}"));
        }));

    internal static bool TryParseAuthentication(string value, out AuthenticationResults? results) =>
        MimeKit.Cryptography.AuthenticationResults.TryParse(System.Text.Encoding.UTF8.GetBytes(value), out results);

    internal MailboxAddress? ReadReceiptTarget()
    {
        if (Automatic || ReceiptTo is null || Regex.IsMatch(ReceiptOptions ?? "", @"=\s*required\b", RegexOptions.IgnoreCase) ||
            !InternetAddressList.TryParse(ReceiptTo, out var addresses) || addresses.Mailboxes.Count() != 1)
            return null;
        var address = addresses.Mailboxes.Single();
        return address.Address.Contains('@') ? address : null;
    }
}

internal sealed class NotificationSmtpClient(bool requestDelivery) : SmtpClient
{
    public bool RecipientAccepted { get; private set; }
    protected override void OnRecipientAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
    {
        RecipientAccepted = true;
        base.OnRecipientAccepted(message, mailbox, response);
    }
    protected override string? GetEnvelopeId(MimeMessage message) => requestDelivery
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(message.MessageId ?? ""))) : null;
    protected override DeliveryStatusNotification? GetDeliveryStatusNotifications(MimeMessage message, MailboxAddress mailbox) =>
        requestDelivery ? DeliveryStatusNotification.Success | DeliveryStatusNotification.Failure | DeliveryStatusNotification.Delay : null;
}

internal static class MailProtocols
{
    internal static FormatOptions SubmissionFormat(MimeMessage message, SmtpCapabilities capabilities, bool requestDelivery)
    {
        var addresses = message.From.Mailboxes.Concat(message.To.Mailboxes).Concat(message.Cc.Mailboxes)
            .Concat(message.Bcc.Mailboxes).Concat(message.ReplyTo.Mailboxes).ToArray();
        bool required = addresses.Any(address => address.LocalPart.Any(character => character > 127));
        bool international = capabilities.HasFlag(SmtpCapabilities.UTF8) && addresses.Any(address => address.IsInternational);
        if (required && !capabilities.HasFlag(SmtpCapabilities.UTF8))
            throw new NotSupportedException("This email address requires SMTPUTF8, which the outgoing server does not support.");
        if (requestDelivery && !capabilities.HasFlag(SmtpCapabilities.Dsn))
            throw new NotSupportedException("The outgoing server does not support delivery notifications. Untick the delivery notification request to send.");
        var options = ServerMailbox.CreateSmtpFormatOptions();
        options.International = international;
        return options;
    }

    internal static MimeMessage CreateReadReceipt(MailSummary original, string sender, string messageId)
    {
        var details = original.Protocols ?? throw new InvalidOperationException("This message has no receipt request.");
        var recipient = details.ReadReceiptTarget() ?? throw new InvalidOperationException("The read receipt request is unsupported.");
        var message = new MimeMessage { MessageId = messageId, Subject = "Read: " + original.Subject };
        message.From.Add(MailboxAddress.Parse(sender));
        message.To.Add(recipient);
        message.Headers.Add("Auto-Submitted", "auto-replied");
        var notification = new MessageDispositionNotification();
        notification.Fields.Add("Reporting-UA", "Lit3Mail");
        bool internationalRecipient = MailboxAddress.Parse(sender).IsInternational;
        if (internationalRecipient) notification.ContentType.MediaSubtype = "global-disposition-notification";
        notification.Fields.Add("Final-Recipient", (internationalRecipient ? "utf-8; " : "rfc822; ") + sender);
        if (!string.IsNullOrWhiteSpace(details.MessageId)) notification.Fields.Add("Original-Message-ID", "<" + details.MessageId + ">");
        notification.Fields.Add("Disposition", "manual-action/MDN-sent-manually; displayed");
        message.Body = new MultipartReport("disposition-notification") {
            new TextPart("plain") { Text = "Your message was displayed. This receipt was sent manually by the recipient." }, notification };
        return message;
    }

    internal static string? DescribeReport(MimeMessage message)
    {
        var lines = new List<string>();
        foreach (var part in message.BodyParts)
        {
            if (part is MessageDeliveryStatus delivery)
                foreach (var group in delivery.StatusGroups)
                    lines.Add(string.Join("; ", group.Where(header => new[] { "Final-Recipient", "Action", "Status", "Diagnostic-Code", "Original-Envelope-ID" }
                        .Contains(header.Field, StringComparer.OrdinalIgnoreCase)).Select(header => header.Field + ": " + header.Value)));
            if (part is MessageDispositionNotification receipt)
                lines.Add(string.Join("; ", receipt.Fields.Select(header => header.Field + ": " + header.Value)));
        }
        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines.Where(line => line.Length > 0));
    }
}
