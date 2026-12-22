using System.Text.RegularExpressions;

namespace Lit3Mail;

internal static class MailFolders
{
    public static bool IsSpamFolder(string name)
    {
        string leaf = name[(name.LastIndexOfAny(['/', '\\', ':']) + 1)..].Trim();
        return leaf.Equals("Spam", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Junk", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Junk Email", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Junk E-mail", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals("Junk Mail", StringComparison.OrdinalIgnoreCase);
    }

    public static bool AllowsArrivalReminder(string name) => name
        .Split(['/', '\\', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .All(part => !IsSpamFolder(part) && !new[] { "Draft", "Drafts", "Bin", "Trash", "Deleted", "Deleted Items", "Deleted Messages", "Sent", "Sent Items", "Sent Mail", "Sent Messages" }
            .Contains(part, StringComparer.OrdinalIgnoreCase));

    public static bool MarksMovedMessagesRead(string name) =>
        name.Equals("Trash", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Bin", StringComparison.OrdinalIgnoreCase);
}

internal sealed record MessageMoveResult(bool MarkedRead, IReadOnlyDictionary<Guid, Guid>? DestinationIds = null);
internal sealed record ResponseOrigin(Guid AccountId, string ConnectionKey, string Folder, Guid MessageId, bool IsReply, ReplyHeaders? Thread = null);

internal sealed record ReplyHeaders(string? InReplyTo, string[] References);

internal sealed record MailSummary(Guid Id, string Folder, bool Read, bool Star, bool Attachments,
    string Subject, string CorrespondentName, DateTime Date,
    string FromAddress, string ToAddresses, string CcAddresses, string ReplyToAddress,
    bool HasPreviewHeaders = true, string BccAddresses = "", string ExplicitReplyToAddresses = "",
    bool Replied = false, bool Forwarded = false, bool HasStandaloneImages = false, ReplyHeaders? ReplyThread = null, MailContact[]? Contacts = null, MessageProtocolDetails? Protocols = null,
    bool TnefOnly = false, bool SmimeSigned = false)
{
    public string CorrespondentAddresses => GetCorrespondentAddresses();

    internal MailContact[] TooltipContacts(IReadOnlyDictionary<string, MailContact>? known = null)
    {
        var headerContacts = new[] { FromAddress, ToAddresses, CcAddresses, BccAddresses, ReplyToAddress }
            .SelectMany(MailContact.Parse);
        var messageContacts = (Contacts ?? []).Concat(headerContacts).ToArray();
        return messageContacts.GroupBy(contact => contact.Address, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            MailContact? contact = null;
            known?.TryGetValue(group.Key, out contact);
            return new MailContact(group.Key,
                group.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Name))?.Name ?? contact?.Name ?? "",
                group.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Company))?.Company ?? contact?.Company ?? "");
        }).ToArray();
    }

    public string DescribeAddresses(string addresses)
    {
        var contacts = TooltipContacts().ToDictionary(contact => contact.Address, StringComparer.OrdinalIgnoreCase);
        return string.Join("; ", MailContact.Parse(addresses).Select(contact => contacts.GetValueOrDefault(contact.Address) ?? contact));
    }

    public string QuoteAddresses(string addresses)
    {
        // Use this message's metadata only, never names learned from other mail.
        return string.Join("; ", MailContact.Parse(addresses).Select(contact =>
        {
            string name = !string.IsNullOrWhiteSpace(contact.Name) ? contact.Name :
                Contacts?.FirstOrDefault(item => item.Address.Equals(contact.Address, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(item.Name))?.Name ?? "";
            return new MailContact(contact.Address, name).ToString();
        }));
    }

    public string ContactToolTip => string.Join(Environment.NewLine, TooltipContacts().AsEnumerable());

    public string GetCorrespondentAddresses(string? excludedAddress = null) => string.Join("; ",
        new[] { FromAddress, ToAddresses, CcAddresses }
            .SelectMany(addresses => addresses.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(address => !address.Equals(excludedAddress, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase));
}

internal sealed record InlineMailImage(string ContentId, string MediaType, byte[] Bytes, string? ContentLocation = null);
internal sealed record MailFileAttachment(string FileName, string MediaType, byte[] Bytes);
internal sealed record MailAttachmentInfo(string PartId, string FileName, string MediaType)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal byte[]? ExtractedBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal Func<Stream, CancellationToken, Task>? CopyLocal { get; init; }
    internal bool AvailableLocally => CopyLocal is not null || ExtractedBytes is not null;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool StandaloneSignature { get; init; }

    internal static bool IsSignaturePart(string? name, string mediaType) =>
        mediaType.Equals("application/pkcs7-signature", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/x-pkcs7-signature", StringComparison.OrdinalIgnoreCase) ||
        name?.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase) == true;

    internal bool IsTnef => ExtractedBytes is null && IsTnefPart(FileName, MediaType);

    internal static bool IsTnefPart(string? name, string mediaType) =>
        string.Equals(name, "winmail.dat", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/ms-tnef", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/vnd.ms-tnef", StringComparison.OrdinalIgnoreCase);

    internal Task CopyToAsync(IMailbox? mailbox, Guid id, Stream output, CancellationToken token) =>
        ExtractedBytes is { } data ? output.WriteAsync(data, token).AsTask() :
        CopyLocal is not null ? CopyLocal(output, token) :
        mailbox is not null ? mailbox.DownloadAttachmentAsync(id, PartId, output, token) :
            throw new InvalidOperationException("Connect to the mail server to download this attachment.");
}

internal sealed record MailContent(string Body, string? Html = null,
    IReadOnlyList<InlineMailImage>? InlineImages = null, IReadOnlyList<MailAttachmentInfo>? AttachmentList = null,
    bool PreviewTooLarge = false)
{
    private static readonly Regex ContentIdReference = new("""\bcid:([^"'<>\s)]+)""", RegexOptions.IgnoreCase);

    private static readonly Regex ImageSource = new(
        """(<img\b[^<>]*?\s+src\s*=\s*)(?:"([^"]*)"|'([^']*)'|([^\s>]+))""", RegexOptions.IgnoreCase);

    private static string ImageSourceValue(Match match) =>
        System.Net.WebUtility.HtmlDecode(match.Groups.Cast<Group>().Skip(2).First(group => group.Success).Value);

    internal static HashSet<string> ReferencedImageSources(string html) =>
        ImageSource.Matches(html).Select(ImageSourceValue).ToHashSet(StringComparer.Ordinal);

    internal static HashSet<string> ReferencedContentIds(string html) =>
        ContentIdReference.Matches(html).Select(match => Uri.UnescapeDataString(match.Groups[1].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public string? HtmlForPreview() => HtmlWithInlineImages(image =>
        $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Bytes)}");

    public string? HtmlWithInlineImages(Func<InlineMailImage, string> imageSource)
    {
        if (Html is null || InlineImages is not { Count: > 0 } images)
            return Html;

        var byLocation = new Dictionary<string, InlineMailImage>(StringComparer.Ordinal);
        var byId = new Dictionary<string, InlineMailImage>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images)
        {
            if (image.ContentLocation is { } location)
                byLocation.TryAdd(location, image);
            byId.TryAdd(image.ContentId, image);
        }

        string html = ImageSource.Replace(Html, match => byLocation.TryGetValue(ImageSourceValue(match), out var image)
            ? match.Groups[1].Value + "\"" + imageSource(image) + "\""
            : match.Value);
        return ContentIdReference.Replace(html, match =>
            byId.TryGetValue(Uri.UnescapeDataString(match.Groups[1].Value), out var image)
                ? imageSource(image)
                : match.Value);
    }
}
internal sealed record OutgoingMail(string From, string ReplyTo, string To, string Cc, string Subject, string Body, string? Html = null,
    IReadOnlyList<InlineMailImage>? InlineImages = null, string Bcc = "", IReadOnlyList<MailFileAttachment>? Files = null, ReplyHeaders? Thread = null,
    bool RequestDelivery = false, bool RequestReadReceipt = false, string? SubmissionId = null, bool RetryUncertain = false, string SenderName = "", string Organisation = "");
internal sealed record FolderCount(int Unread, int Total, string? LabelName = null, bool HasCounts = true);
internal sealed record SentMailResult(MailSummary? Summary, string? Warning = null);
internal sealed record DraftSaveResult(MailSummary? Summary, bool Replaced = false, string? Warning = null);

internal interface IMailbox
{
    Task<IReadOnlySet<Guid>> GetExportMessageIdsAsync(string folder, CancellationToken token);
    Task ExportMessageAsync(string folder, Guid id, Stream output, CancellationToken token);
    Task<IReadOnlyDictionary<string, FolderCount>> GetFolderCountsAsync(CancellationToken cancellationToken);
    Task<bool> HasUnreadArrivalsAsync(DateTimeOffset since, CancellationToken cancellationToken);
    Task<IReadOnlyList<MailSummary>> ListAsync(string folder, string query, CancellationToken cancellationToken);
    Task<MailContent> LoadContentAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<MailAttachmentInfo>> GetAttachmentsAsync(Guid id, CancellationToken cancellationToken);
    Task DownloadAttachmentAsync(Guid id, string partId, Stream output, CancellationToken cancellationToken);
    Task UpdateFlagsAsync(string folder, Guid id, bool? read, bool? star, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<Guid>> MarkAllReadAsync(string folder, CancellationToken cancellationToken);
    Task<MessageMoveResult> DeleteAsync(string folder, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
    Task<MessageMoveResult> MoveAsync(string source, string destination, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
    Task ExportAsync(string folder, IReadOnlySet<Guid>? ids, System.IO.Compression.ZipArchive archive,
        IProgress<(int Done, int Total)> progress, CancellationToken token);
    Task<DraftSaveResult> SaveDraftAsync(OutgoingMail message, Guid? replacing, CancellationToken cancellationToken);
    Task<OutgoingMail> LoadDraftAsync(Guid id, CancellationToken cancellationToken);
    Task RemoveDraftAsync(Guid id, CancellationToken cancellationToken);
    Task<SentMailResult> SendAsync(OutgoingMail message, CancellationToken cancellationToken);
}
