using System.Runtime.CompilerServices;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MimeKit.Text;

namespace Lit3Mail;

internal sealed record MailEndpoint(string Host, int Port, string User, string Password, bool StartTls);

internal sealed partial class ServerMailbox(MailEndpoint incoming, MailEndpoint outgoing, Func<ImapClient>? imapClientFactory = null) : IMailbox
{
    private ImapClient CreateImapClient() => imapClientFactory?.Invoke() ?? new ImapClient();

    internal const string GmailLabelPrefix = "gmail-label:";
    private const string ForwardedKeyword = "$Forwarded";
    private const int MaxPreviewTextBytes = 4 * 1024 * 1024;
    private const int MaxInlineImageBytes = 5 * 1024 * 1024;
    private const int MaxInlinePreviewBytes = 12 * 1024 * 1024;
    public bool IsGmail => string.Equals(incoming.Host, "imap.gmail.com", StringComparison.OrdinalIgnoreCase);

    private static readonly (string Name, SpecialFolder Special, FolderAttributes Attribute)[] SpecialFolders =
    [
        ("Sent", SpecialFolder.Sent, FolderAttributes.Sent), ("Drafts", SpecialFolder.Drafts, FolderAttributes.Drafts),
        ("Archive", SpecialFolder.Archive, FolderAttributes.Archive), ("Trash", SpecialFolder.Trash, FolderAttributes.Trash)
    ];

    private readonly BoundedCache<Guid, (string Folder, uint Validity, UniqueId Uid)> messages = new(20_000);
    private readonly SemaphoreSlim flagUpdateGate = new(1, 1);
    internal SemaphoreSlim ArrivalGate { get; } = new(1, 1);
    private readonly Dictionary<Guid, PreviewStructure> previewStructures = new();
    internal readonly BoundedCache<(Guid Message, string Part), (int Size, List<MailAttachmentInfo> Files)> UnpackedParts = new(16);
    private readonly Queue<Guid> previewStructureOrder = new();

    private sealed record PreviewStructure(BodyPartText? Text, BodyPartText? Html,
        BodyPartBasic[] InlineParts, IReadOnlyList<MailAttachmentInfo> Attachments, bool Batchable, bool Signed);

    private async Task ConnectAsync(MailService client, MailEndpoint endpoint, CancellationToken token, int timeoutMilliseconds = 30000, Action<string>? progress = null)
    {
        client.Timeout = timeoutMilliseconds;
        progress?.Invoke("Connecting / TLS");
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect, token);
        }
        // MailKit can wrap cancellation of a pending TLS read as a handshake failure.
        // Keep it on the same path as cancellation during the initial connection.
        catch (SslHandshakeException error) when (error.GetBaseException() is OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("The mail server connection timed out.", error);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The mail server connection timed out.", error);
        }
        client.AuthenticationMechanisms.Remove("XOAUTH2");
        client.AuthenticationMechanisms.Remove("OAUTHBEARER");
        progress?.Invoke("Authentication");
        await client.AuthenticateAsync(endpoint.User, endpoint.Password, token);
    }

    public async Task TestAsync(CancellationToken token)
    {
        using var imap = CreateImapClient();
        await ConnectAsync(imap, incoming, token);
        using var smtp = new SmtpClient();
        await ConnectAsync(smtp, outgoing, token);
    }

    private static async Task<Dictionary<string, IMailFolder>> FindFoldersAsync(ImapClient client, CancellationToken token,
        string? requestedFolder = null, IReadOnlyList<IMailFolder>? listedFolders = null)
    {
        var folders = new Dictionary<string, IMailFolder> { ["Inbox"] = client.Inbox };
        if ((client.Capabilities & (ImapCapabilities.SpecialUse | ImapCapabilities.XList)) != 0)
        {
            foreach (var (name, special, _) in SpecialFolders)
            {
                if (client.GetFolder(special) is { } folder)
                    folders[name] = folder;
            }
        }

        if (requestedFolder is not null && folders.ContainsKey(requestedFolder))
            return folders;

        if (folders.Count <= SpecialFolders.Length)
        {
            var candidates = (listedFolders ?? await ListPersonalFoldersAsync(client, StatusItems.None, token))
                .Where(CanOpenFolder).ToArray();
            bool gmail = client.Capabilities.HasFlag(ImapCapabilities.GMailExt1);
            foreach (var (name, _, attribute) in SpecialFolders)
            {
                var match = candidates.FirstOrDefault(folder => folder.Attributes.HasFlag(attribute));
                if (match is null && !gmail)
                    match = candidates.FirstOrDefault(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));
                if (match is null && !gmail && name == "Sent")
                    match = candidates.FirstOrDefault(folder => new[] { "Sent Items", "Sent Messages", "Sent Mail" }
                        .Contains(folder.Name, StringComparer.OrdinalIgnoreCase));
                if (match is not null)
                    folders.TryAdd(name, match);
            }
        }
        return folders;
    }

    private static bool CanOpenFolder(IMailFolder folder) =>
        (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;

    private static async Task<IReadOnlyList<IMailFolder>> ListPersonalFoldersAsync(ImapClient client,
        StatusItems items, CancellationToken token)
    {
        var folders = new List<IMailFolder>();
        foreach (var ns in client.PersonalNamespaces)
            folders.AddRange(await client.GetFoldersAsync(ns, items, cancellationToken: token));
        return folders;
    }

    private bool SupportsGmailLabels(ImapClient client) =>
        IsGmail || client.Capabilities.HasFlag(ImapCapabilities.GMailExt1);

    internal static bool IsExcludedGmailLabel(string name)
    {
        int separator = name.IndexOf('/');
        if (separator < 0 ||
            !(name[..separator].Equals("[Gmail]", StringComparison.OrdinalIgnoreCase) ||
              name[..separator].Equals("[Google Mail]", StringComparison.OrdinalIgnoreCase)))
            return false;

        string label = name[(separator + 1)..];
        return label.Equals("All Mail", StringComparison.OrdinalIgnoreCase) ||
            label.Equals("Important", StringComparison.OrdinalIgnoreCase) ||
            label.Equals("Starred", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedGmailFolder(IMailFolder folder) =>
        (folder.Attributes & (FolderAttributes.All | FolderAttributes.Important | FolderAttributes.Flagged)) != 0 ||
        IsExcludedGmailLabel(folder.FullName);

    public async Task<IReadOnlyDictionary<string, FolderCount>> GetFolderCountsAsync(CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var counts = new Dictionary<string, FolderCount>();
        bool listStatus = client.Capabilities.HasFlag(ImapCapabilities.ListStatus);
        const StatusItems countItems = StatusItems.Count | StatusItems.Unread;
        var labels = await ListPersonalFoldersAsync(client, listStatus ? countItems : StatusItems.None, token);
        var standard = await FindFoldersAsync(client, token, listedFolders: labels);
        foreach (var (name, folder) in standard)
        {
            if (!listStatus || labels is null || !labels.Any(item => item.FullName == folder.FullName))
                await folder.StatusAsync(countItems, token);
            counts[name] = new(folder.Unread, folder.Count);
        }
        if (labels is not null)
        {
            var standardNames = standard.Values.Select(folder => folder.FullName).ToHashSet(StringComparer.Ordinal);
            foreach (var folder in labels)
            {
                if (!CanOpenFolder(folder) || folder.Attributes.HasFlag(FolderAttributes.Inbox) ||
                    IsExcludedGmailFolder(folder) || standardNames.Contains(folder.FullName))
                    continue;
                counts[SupportsGmailLabels(client) ? GmailLabelPrefix + folder.FullName : folder.FullName] = new(folder.Unread, folder.Count, folder.FullName, listStatus);
            }
        }
        return counts;
    }

    public async Task<FolderCount> GetInboxCountAsync(CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var inbox = client.Inbox;
        await inbox.StatusAsync(StatusItems.Count | StatusItems.Unread, token);
        return new FolderCount(inbox.Unread, inbox.Count);
    }

    internal readonly record struct FolderPosition(uint Validity, uint NextUid, DateTimeOffset CheckedAt);
    internal sealed record FolderArrival(string Folder, IReadOnlySet<Guid> MessageIds);

    public async Task<(Dictionary<string, FolderPosition> Positions, IReadOnlyList<FolderArrival> Arrivals)> CheckFolderArrivalsAsync(
        IReadOnlyDictionary<string, FolderPosition> previous, DateTimeOffset? notifyAfter, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        bool listStatus = client.Capabilities.HasFlag(ImapCapabilities.ListStatus);
        var listed = await ListPersonalFoldersAsync(client,
            listStatus ? StatusItems.UidValidity | StatusItems.UidNext : StatusItems.None, token);
        var listedNames = listed.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
        var standard = await FindFoldersAsync(client, token, listedFolders: listed);
        var positions = new Dictionary<string, FolderPosition>();
        var arrivals = new List<FolderArrival>();
        var folders = standard.Values.Concat(listed).DistinctBy(folder => folder.FullName).ToArray();
        var excluded = folders.Where(folder =>
            !AllowsArrivalReminder(folder.FullName.Replace(folder.DirectorySeparator, '/'), folder.Attributes) ||
            standard.Any(pair => pair.Value.FullName == folder.FullName && !MailFolders.AllowsArrivalReminder(pair.Key)))
            .ToArray();
        foreach (var folder in folders)
        {
            if (!CanOpenFolder(folder) || excluded.Any(parent => folder.FullName == parent.FullName ||
                folder.FullName.StartsWith(parent.FullName + parent.DirectorySeparator, StringComparison.Ordinal)))
                continue;
            string name = standard.FirstOrDefault(pair => pair.Value.FullName == folder.FullName).Key
                ?? (SupportsGmailLabels(client) ? GmailLabelPrefix + folder.FullName : folder.FullName);
            FolderPosition? old = previous.TryGetValue(name, out var position) ? position : null;
            var result = await CheckFolderArrivalsAsync(folder, old, notifyAfter, token,
                listStatus && listedNames.Contains(folder.FullName) && folder.UidValidity != 0 && folder.UidNext is { IsValid: true });
            if (result.Position is { } current)
                positions[name] = current;
            if (result.MessageIds.Count > 0)
                arrivals.Add(new(name, result.MessageIds));
        }
        return (positions, arrivals);
    }

    internal static bool AllowsArrivalReminder(string name, FolderAttributes attributes) =>
        (attributes & (FolderAttributes.Drafts | FolderAttributes.Trash | FolderAttributes.Junk |
            FolderAttributes.Sent | FolderAttributes.All | FolderAttributes.Important | FolderAttributes.Flagged)) == 0 &&
        MailFolders.AllowsArrivalReminder(name) && !IsExcludedGmailLabel(name);

    private async Task<(FolderPosition? Position, IReadOnlySet<Guid> MessageIds)> CheckFolderArrivalsAsync(
        IMailFolder folder, FolderPosition? previous, DateTimeOffset? notifyAfter, CancellationToken token, bool hasStatus)
    {
        var checkedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (!hasStatus)
            await folder.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext, token);
        if (folder.UidNext is not { IsValid: true } next || folder.UidValidity == 0)
            return (previous, new HashSet<Guid>());

        var current = new FolderPosition(folder.UidValidity, next.Id, checkedAt);
        if (notifyAfter is not { } since || previous is not { } old ||
            old.Validity != current.Validity || old.NextUid >= current.NextUid)
            return (current, new HashSet<Guid>());

        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        if (folder.UidValidity != current.Validity)
            return (null, new HashSet<Guid>());
        var range = new UniqueIdRange(new UniqueId(old.NextUid), new UniqueId(current.NextUid - 1));
        var earliestArrival = since > old.CheckedAt ? since : old.CheckedAt;
        var candidates = await folder.SearchAsync(SearchQuery.Uids(range).And(SearchQuery.NotDraft).And(SearchQuery.NotSeen)
            .And(SearchQuery.DeliveredAfter(earliestArrival.UtcDateTime.Date.AddDays(-1))), token);
        var arrivals = new HashSet<Guid>();
        foreach (var batch in candidates.Chunk(100))
        {
            var summaries = await folder.FetchAsync(batch, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate | MessageSummaryItems.Flags, token);
            // A move can assign a new UID while retaining the original delivery time.
            var recent = summaries.Where(item => item.InternalDate >= earliestArrival && item.Flags is { } flags &&
                (flags & (MessageFlags.Seen | MessageFlags.Draft)) == 0).ToArray();
            foreach (var item in recent)
                arrivals.Add(RegisterMessage(folder, item.UniqueId));
        }
        return (current, arrivals);
    }

    internal async Task<IReadOnlyDictionary<string, IReadOnlySet<Guid>>> FindUnreadNotifiedMessagesAsync(
        IReadOnlyDictionary<string, IReadOnlySet<Guid>> tracked, CancellationToken token)
    {
        var result = new Dictionary<string, IReadOnlySet<Guid>>();
        if (tracked.Count == 0)
            return result;
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        foreach (var (name, ids) in tracked)
        {
            var folder = await ResolveFolderAsync(client, name, token);
            if (folder is null)
            {
                result[name] = new HashSet<Guid>();
                continue;
            }
            await folder.OpenAsync(FolderAccess.ReadOnly, token);
            var unread = await folder.SearchAsync(SearchQuery.NotSeen.And(SearchQuery.NotDraft), token);
            result[name] = unread.Select(uid => MessageIdFor(folder, uid)).Where(ids.Contains).ToHashSet();
        }
        return result;
    }

    public async Task<bool> HasUnreadArrivalsAsync(DateTimeOffset since, CancellationToken token) =>
        await FindUnreadArrivalAsync(since, token) is not null;

    internal async Task<Guid?> FindUnreadArrivalAsync(DateTimeOffset since, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var folder = client.Inbox;
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        if (folder.Count == 0)
            return null;

        // IMAP SINCE compares calendar dates. Include the previous day for server time zones,
        // then compare each message's actual arrival timestamp to the focus time.
        var criteria = SearchQuery.NotSeen.And(SearchQuery.NotDraft)
            .And(SearchQuery.DeliveredAfter(since.UtcDateTime.Date.AddDays(-1)));
        var matches = await folder.SearchAsync(criteria, token);
        foreach (var uids in matches.OrderByDescending(uid => uid.Id).Chunk(50))
        {
            var summaries = await folder.FetchAsync(uids, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate | MessageSummaryItems.Flags, token);
            var arrival = summaries.LastOrDefault(summary => summary.InternalDate >= since &&
                summary.Flags is { } flags && (flags & (MessageFlags.Seen | MessageFlags.Draft)) == 0);
            if (arrival is not null)
                return RegisterMessage(folder, arrival.UniqueId);
        }
        return null;
    }

    public Task<IReadOnlyList<MailSummary>> ListAsync(string folder, string query, CancellationToken token) =>
        ListAsync(folder, query, token, null);

    public async Task<IReadOnlyList<MailSummary>> ListAsync(string folder, string query, CancellationToken token,
        Action<IReadOnlyList<MailSummary>>? publishBatch, int? limit = null, Guid? prioritizedMessage = null,
        Task<IReadOnlyList<MailSummary>>? cachedSearchMatches = null, Action<bool>? summaryLoadingChanged = null,
        Action<int>? summaryProgress = null, ArrivalDownloads? downloads = null, Action? syncProgress = null)
    {
        var parsed = MailSearch.Parse(query);
        if (!parsed.Valid)
            return [];
        if (parsed.IsEmpty)
            return await ListIncrementallyAsync(folder, token, publishBatch, limit, prioritizedMessage,
                summaryLoadingChanged, summaryProgress, downloads, syncProgress);

        // Large search sections use the same temporary-file backing as attachments.
        using var client = imapClientFactory?.Invoke() ?? new AttachmentImapClient();
        await ConnectAsync(client, incoming, token);
        return await SearchFolderAsync(client, folder, parsed, token, publishBatch, cachedSearchMatches);
    }

    internal AccountSearch CreateAccountSearch() =>
        new(this, imapClientFactory?.Invoke() ?? new AttachmentImapClient(), incoming);

    internal sealed class AccountSearch(ServerMailbox mailbox, ImapClient client, MailEndpoint endpoint) : IDisposable
    {
        public async Task<IReadOnlyList<MailSummary>> SearchAsync(string folder, MailSearch.Query query,
            IReadOnlyList<MailSummary> cached, CancellationToken token)
        {
            if (!client.IsConnected)
                await mailbox.ConnectAsync(client, endpoint, token);
            return await mailbox.SearchFolderAsync(client, folder, query, token, null, Task.FromResult(cached),
                reuseCachedMatches: true);
        }

        public void Dispose() => client.Dispose();
    }

    private async Task<IReadOnlyList<MailSummary>> SearchFolderAsync(ImapClient client, string folder,
        MailSearch.Query parsed, CancellationToken token, Action<IReadOnlyList<MailSummary>>? publishBatch,
        Task<IReadOnlyList<MailSummary>>? cachedSearchMatches, bool reuseCachedMatches = false)
    {
        var remote = await ResolveFolderAsync(client, folder, token);
        if (remote is null)
            return [];
        await remote.OpenAsync(FolderAccess.ReadOnly, token);
        if (remote.Count == 0)
            return [];

        const MessageSummaryItems items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
            MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure | MessageSummaryItems.Size;
        var request = new FetchRequest(items, MessageProtocolDetails.HeaderNames);
        const int FirstBatchSize = 50;
        var criteria = parsed.ServerCriteria();
        var uids = (await remote.SearchAsync(criteria, token)).ToList();
        var confirmed = new List<MailSummary>();
        if (cachedSearchMatches is not null)
        {
            var cachedMatches = await cachedSearchMatches;
            token.ThrowIfCancellationRequested();
            var missing = cachedMatches.Select(mail => mail.Id).ToHashSet();
            missing.ExceptWith(uids.Select(uid => MessageIdFor(remote, uid)));
            if (missing.Count > 0)
            {
                // Server text searches can tokenize docket codes differently from local substring searches.
                // Confirm cached-only matches against live UIDs so moved/deleted messages cannot linger.
                var live = await remote.SearchAsync(SearchQuery.All, token);
                uids.AddRange(live.Where(uid => missing.Contains(MessageIdFor(remote, uid))));
            }
            if (reuseCachedMatches && cachedMatches.Count > 0)
            {
                // The ID includes the folder, UIDVALIDITY and UID. A live match has immutable
                // message content, so Search All need not download its headers or body again.
                var byId = cachedMatches.ToDictionary(mail => mail.Id);
                uids.RemoveAll(uid =>
                {
                    if (!byId.TryGetValue(MessageIdFor(remote, uid), out var match))
                        return false;
                    RegisterMessage(remote, uid);
                    confirmed.Add(match);
                    return true;
                });
            }
        }
        if (uids.Count == 0)
            return confirmed;
        if (publishBatch is not null)
        {
            var results = new List<MailSummary>();
            var ordered = uids.OrderByDescending(uid => uid.Id).ToArray();
            for (int offset = 0; offset < ordered.Length;)
            {
                int count = Math.Min(offset == 0 ? FirstBatchSize : 200, ordered.Length - offset);
                var fetched = await remote.FetchAsync(new ArraySegment<UniqueId>(ordered, offset, count), request, token);
                var batch = await FilterSearchResultsAsync(remote, fetched,
                    ConvertSummaries(remote, folder, fetched, Math.Max(0, LocalDatabase.FolderCacheLimit - offset)), parsed, token);
                results.AddRange(batch);
                if (batch.Length > 0)
                    publishBatch(batch);
                offset += count;
            }
            return results;
        }
        var summaries = await remote.FetchAsync(uids, request, token);
        var fresh = await FilterSearchResultsAsync(remote, summaries,
            ConvertSummaries(remote, folder, summaries, LocalDatabase.FolderCacheLimit), parsed, token);
        return confirmed.Count == 0 ? fresh : [.. confirmed, .. fresh];
    }

    private static async Task<MailSummary[]> FilterSearchResultsAsync(IMailFolder folder, IList<IMessageSummary> fetched,
        MailSummary[] summaries, MailSearch.Query parsed, CancellationToken token)
    {
        if (parsed.IsEmpty)
            return summaries;
        var matches = new List<MailSummary>();
        for (int index = 0; index < summaries.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var mail = summaries[index];
            if (!parsed.MatchesHeaders(mail))
                continue;
            var missing = parsed.MissingBodyTerms(mail);
            if (missing.Length == 0)
            {
                matches.Add(mail);
                continue;
            }
            // IMAP servers may tokenize quoted text. Confirm the literal phrase in decoded
            // visible text, just as the local cache does, before publishing server results.
            var remote = fetched[index];
            var part = remote.TextBody is { IsAttachment: false } plain ? plain : remote.HtmlBody;
            if (part is null || part.IsAttachment)
                continue;
            using var stream = await folder.GetStreamAsync(remote.UniqueId, PreviewSection(part), token);
            if (stream.Length <= MaxPreviewTextBytes)
            {
                string text = DecodePreviewText(part, stream);
                if (MailSearch.BodyMatches(part.IsHtml ? ReadHtmlAsText(text) : text, missing))
                    matches.Add(mail);
                continue;
            }
            using var content = new MimeContent(stream, PreviewEncoding(part));
            using var decoded = content.Open();
            Encoding encoding;
            try { encoding = Encoding.GetEncoding(part.ContentType.Charset ?? "utf-8"); }
            catch (ArgumentException) { encoding = Encoding.UTF8; }
            using var reader = new StreamReader(decoded, encoding);
            if (SearchLargeBody(reader, part.IsHtml, missing, token))
                matches.Add(mail);
        }
        return matches.ToArray();
    }

    internal static bool SearchLargeBody(TextReader reader, bool html, string[] terms, CancellationToken token)
    {
        var remaining = terms.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int overlap = terms.Max(term => term.Length) - 1;
        string tail = "";
        foreach (var chunk in html ? HtmlTextChunks(reader, token) : PlainTextChunks())
        {
            token.ThrowIfCancellationRequested();
            string window = tail + chunk;
            remaining.RemoveWhere(term => window.Contains(term, StringComparison.OrdinalIgnoreCase));
            if (remaining.Count == 0)
                return true;
            tail = window.Length <= overlap ? window : window[^overlap..];
        }
        return false;

        IEnumerable<string> PlainTextChunks()
        {
            var buffer = new char[32768];
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                yield return new string(buffer, 0, count);
        }
    }

    private async Task<IMailFolder?> ResolveFolderAsync(ImapClient client, string folder, CancellationToken token)
    {
        IMailFolder? remote;
        if (folder.StartsWith(GmailLabelPrefix, StringComparison.Ordinal) && SupportsGmailLabels(client))
        {
            string name = folder[GmailLabelPrefix.Length..];
            if (IsExcludedGmailLabel(name))
                return null;
            try
            {
                remote = await client.GetFolderAsync(name, token);
                if (IsExcludedGmailFolder(remote))
                    return null;
            }
            catch (FolderNotFoundException)
            {
                return null;
            }
        }
        else
            remote = folder == "Inbox" ? client.Inbox :
                (await FindFoldersAsync(client, token, folder)).GetValueOrDefault(folder);
        if (remote is null && !folder.StartsWith(GmailLabelPrefix, StringComparison.Ordinal))
        {
            try { remote = await client.GetFolderAsync(folder, token); }
            catch (FolderNotFoundException) { return null; }
        }
        return remote is not null && CanOpenFolder(remote) ? remote : null;
    }

    private MailSummary[] ConvertSummaries(IMailFolder remote, string folder, IList<IMessageSummary> summaries, int remember)
    {
        var recent = summaries.Count > remember && remember > 0
            ? summaries.OrderByDescending(item => item.UniqueId.Id).Take(remember).Select(item => item.UniqueId).ToHashSet()
            : null;
        return summaries.Select(item =>
        {
            Guid id = RegisterMessage(remote, item.UniqueId);
            if (remember > 0 && (recent is null || recent.Contains(item.UniqueId)) && item.Body is not null &&
                !TryGetPreviewStructure(id, out _))
                RememberPreviewStructure(id, item);
            var envelope = item.Envelope ?? new Envelope();
            // IMAP may substitute the sender in the envelope when the Reply-To header is absent.
            string explicitReplyTo = item.Headers?[HeaderId.ReplyTo] is { } replyToHeader &&
                InternetAddressList.TryParse(replyToHeader, out var replyTo) ? Addresses(replyTo) : "";
            var correspondent = (folder is "Sent" or "Drafts" ? envelope.To : envelope.From).Mailboxes.FirstOrDefault();
            bool standaloneImages = item.BodyParts.Any(IsStandaloneImage);
            bool hasAttachments = standaloneImages;
            bool tnefOnly = false;
            if (!standaloneImages)
            {
                foreach (var part in FileAttachments(item))
                {
                    hasAttachments = true;
                    tnefOnly = MailAttachmentInfo.IsTnefPart(part.FileName, part.ContentType.MimeType);
                    if (!tnefOnly) break;
                }
            }
            return new MailSummary(id, folder, item.Flags?.HasFlag(MessageFlags.Seen) == true,
                item.Flags?.HasFlag(MessageFlags.Flagged) == true, hasAttachments,
                envelope.Subject ?? "(No subject)", correspondent?.Name ?? correspondent?.Address ?? "",
                (envelope.Date ?? item.InternalDate)?.LocalDateTime ?? DateTime.MinValue,
                Addresses(envelope.From), Addresses(envelope.To), Addresses(envelope.Cc),
                envelope.ReplyTo.Mailboxes.FirstOrDefault()?.Address ?? envelope.From.Mailboxes.FirstOrDefault()?.Address ?? "",
                BccAddresses: Addresses(envelope.Bcc), ExplicitReplyToAddresses: explicitReplyTo,
                Replied: item.Flags?.HasFlag(MessageFlags.Answered) == true,
                Forwarded: item.Keywords?.Contains(ForwardedKeyword, StringComparer.OrdinalIgnoreCase) == true,
                HasStandaloneImages: standaloneImages,
                ReplyThread: CreateReplyHeaders(envelope.MessageId, item.Headers?[HeaderId.References], envelope.InReplyTo),
                Contacts: MailContact.FromHeaders(envelope.From, envelope.To, envelope.Cc, envelope.Bcc, envelope.ReplyTo, item.Headers, item.InternalDate),
                Protocols: MessageProtocolDetails.FromHeaders(item.Headers), TnefOnly: tnefOnly,
                SmimeSigned: SmimeVerification.HasSignature(item));
        }).ToArray();
    }

    private PreviewStructure RememberPreviewStructure(Guid id, IMessageSummary summary)
    {
        var inline = summary.BodyParts.Where(part => part.ContentId is not null || part.ContentLocation is not null ||
            IsStandaloneImage(part)).ToArray();
        var files = DescribeAttachments(summary);
        // Only batch small messages whose complete MIME content is safe to fetch for a preview.
        // Large messages and attachments still use the bounded section-by-section reader.
        bool batchable = summary.Size is > 0 and <= 256 * 1024 && files.Count == 0 &&
            (summary.TextBody is not null || summary.HtmlBody is not null) &&
            summary.BodyParts.All(part => part is BodyPartText || part.ContentId is not null &&
                part.ContentLocation is null && part.ContentType.MimeType.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/gif" or "image/webp");
        var structure = new PreviewStructure(summary.TextBody, summary.HtmlBody, inline, files, batchable,
            SmimeVerification.HasSignature(summary));
        RememberPreviewStructure(id, structure);
        return structure;
    }

    private void RememberPreviewStructure(Guid id, PreviewStructure structure)
    {
        lock (previewStructures)
        {
            if (previewStructures.TryAdd(id, structure))
            {
                previewStructureOrder.Enqueue(id);
                if (previewStructureOrder.Count > 2000)
                    previewStructures.Remove(previewStructureOrder.Dequeue());
            }
        }
    }

    private bool TryGetPreviewStructure(Guid id, out PreviewStructure? structure)
    {
        lock (previewStructures)
            return previewStructures.TryGetValue(id, out structure);
    }

    internal bool HasKnownSignature(Guid id) =>
        TryGetPreviewStructure(id, out var structure) && structure is { Signed: true };

    private Guid RegisterMessage(IMailFolder folder, UniqueId uid)
    {
        Guid id = MessageIdFor(folder, uid);
        messages.TryAdd(id, (folder.FullName, folder.UidValidity, uid));
        return id;
    }

    private static Guid MessageIdFor(IMailFolder folder, UniqueId uid) =>
        MessageIdFor(folder.FullName, folder.UidValidity, uid);

    private static Guid MessageIdFor(string fullName, uint validity, UniqueId uid)
    {
        string identity = string.Create(CultureInfo.InvariantCulture, $"{validity}:{uid.Id}:{fullName}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
    }

    private static string Addresses(InternetAddressList list) =>
        string.Join("; ", list.Mailboxes.Select(mailbox => mailbox.Address));

    public bool KnowsMessage(Guid id) => messages.ContainsKey(id);

    private async Task<(IMailFolder Folder, UniqueId Uid)> OpenMessageFolderAsync(
        ImapClient client, Guid id, FolderAccess access, CancellationToken token)
    {
        await ConnectAsync(client, incoming, token);
        if (!messages.TryGetValue(id, out var message))
        {
            // An evicted location can be recovered from the stable message ID.
            // Do not retain every message ever listed just to keep old previews usable.
            var listed = await ListPersonalFoldersAsync(client, StatusItems.None, token);
            var standard = await FindFoldersAsync(client, token, listedFolders: listed);
            foreach (var remote in standard.Values.Concat(listed).Where(CanOpenFolder)
                .DistinctBy(folder => folder.FullName))
            {
                token.ThrowIfCancellationRequested();
                if (SupportsGmailLabels(client) && IsExcludedGmailFolder(remote))
                    continue;
                try { await remote.OpenAsync(FolderAccess.ReadOnly, token); }
                catch (FolderNotFoundException) { continue; }
                catch (ImapCommandException) { continue; } // A listed folder may no longer be accessible.
                var uids = await remote.SearchAsync(SearchQuery.All, token);
                var uid = uids.FirstOrDefault(uid => MessageIdFor(remote, uid) == id);
                if (!uid.IsValid)
                    continue;
                RegisterMessage(remote, uid);
                if (access != FolderAccess.ReadOnly)
                    await remote.OpenAsync(access, token);
                return (remote, uid);
            }
            throw new InvalidOperationException("The message is no longer available. Refresh the folder and try again.");
        }
        var folder = await client.GetFolderAsync(message.Folder, token);
        await folder.OpenAsync(access, token);
        if (folder.UidValidity != message.Validity)
            throw new InvalidOperationException("The server rebuilt this folder. Refresh it and try again.");
        return (folder, message.Uid);
    }

    internal async Task<string> LoadBodyExcerptAsync(Guid id, CancellationToken token)
    {
        using var client = CreateImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadOnly, token).ConfigureAwait(false);
        var structure = await GetPreviewStructureAsync(folder, uid, id, token);
        var part = structure.Text is { IsAttachment: false } plain ? plain : structure.Html;
        if (part is null || part.IsAttachment)
            return "";

        // A hover should never fetch inline images or an entire large message.
        using var stream = await folder.GetStreamAsync(uid, PreviewSection(part), 0, 32768, token);
        string text = DecodePreviewText(part, stream);
        return part.IsHtml ? ReadHtmlAsText(text) : text;
    }

    public async Task<MailContent> LoadContentAsync(Guid id, CancellationToken token)
    {
        if (activeBatch?.TryGetValue(id, out var shared) == true && await shared.Task.WaitAsync(token) is { } ready)
            return ready;
        if (activeDownload is { } download && download.Id == id)
        {
            // Changing selection cancels only this wait. A stopped background job can be retried interactively.
            try { return await download.Content.WaitAsync(token); }
            catch (Exception) when (!token.IsCancellationRequested) { }
        }
        using var client = CreateImapClient();
        // Keep MIME decoding and inline image processing off the preview window's UI thread.
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadOnly, token).ConfigureAwait(false);
        return await LoadContentAsync(folder, uid, id, token).ConfigureAwait(false);
    }

    private async Task<MailContent> LoadContentAsync(IMailFolder folder, UniqueId uid, Guid id, CancellationToken token)
    {
        var structure = await GetPreviewStructureAsync(folder, uid, id, token);
        var (text, textLimited) = await ReadTextPartAsync(folder, uid, structure.Text, token);
        var (html, htmlLimited) = await ReadTextPartAsync(folder, uid, structure.Html, token);
        string body = text ?? (html is null ? "" : ReadHtmlAsText(html));
        var inlineImages = new List<InlineMailImage>();
        int imageBudget = MaxInlinePreviewBytes;
        var standaloneImages = new StringBuilder();
        var pending = html is null ? null : MailContent.ReferencedContentIds(html);
        var sources = html is null ? null : MailContent.ReferencedImageSources(html);
        foreach (var part in structure.InlineParts)
        {
            string mediaType = part.ContentType.MimeType.ToLowerInvariant();
            string? contentId = part.ContentId?.Trim('<', '>');
            string? location = part.ContentLocation?.OriginalString;
            bool standalone = html is null && IsStandaloneImage(part);
            if (!IsPreviewImage(mediaType) || !(standalone ||
                contentId is not null && pending?.Contains(contentId) == true ||
                location is not null && sources?.Contains(location) == true))
                continue;
            using var image = await ReadPreviewPartAsync(folder, uid, part, Math.Min(imageBudget, MaxInlineImageBytes), token);
            if (image is null)
                continue;
            imageBudget -= (int)image.Length;
            using var content = new MimeContent(image, PreviewEncoding(part));
            using var bytes = new MemoryStream();
            await content.DecodeToAsync(bytes, token);
            contentId ??= MimeKit.Utils.MimeUtils.GenerateMessageId();
            inlineImages.Add(new(contentId, mediaType, bytes.ToArray(), location));
            if (standalone)
            {
                string label = System.Net.WebUtility.HtmlEncode(part.FileName ?? "Inline image");
                standaloneImages.Append($"<p><img src=\"cid:{contentId}\" alt=\"{label}\"></p>");
            }
            if (imageBudget == 0)
                break;
        }
        bool previewTooLarge = text is null && html is null && (textLimited || htmlLimited);
        if (standaloneImages.Length > 0)
        {
            string shownBody = previewTooLarge ? "This message body is too large to preview." : body;
            html = $"<div style=\"white-space:pre-wrap\">{System.Net.WebUtility.HtmlEncode(shownBody)}</div>{standaloneImages}";
        }
        if (string.IsNullOrWhiteSpace(body) && string.IsNullOrWhiteSpace(html) && !previewTooLarge)
        {
            var original = await ReadOriginalPreviewAsync(folder, uid, id, structure.Signed, token);
            return original with { AttachmentList = structure.Attachments };
        }
        return new(body, Html: html ?? "", InlineImages: inlineImages,
            AttachmentList: structure.Attachments, PreviewTooLarge: previewTooLarge);
    }

    private async Task<MailContent> ReadOriginalPreviewAsync(
        IMailFolder folder, UniqueId uid, Guid id, bool signed, CancellationToken token)
    {
        // Some servers return an empty body section despite a valid original MIME message.
        // Bound this fallback download just like individual preview text parts.
        using var stream = await folder.GetStreamAsync(uid, 0, MaxPreviewTextBytes + 1, token);
        if (stream.Length > MaxPreviewTextBytes)
            return new("", PreviewTooLarge: true);
        if (signed)
        {
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, token);
            lastSignedOriginal = new(id, bytes);
            stream.Position = 0;
        }
        using var message = await MimeMessage.LoadAsync(stream, token);
        return await ReadMessageContentAsync(message, token);
    }

    internal static async Task<MailContent> ReadMessageContentAsync(MimeMessage message, CancellationToken token)
    {
        string? html = message.HtmlBody;
        var inlineImages = new List<InlineMailImage>();
        if (html is not null)
        {
            var pending = MailContent.ReferencedContentIds(html);
            foreach (var part in message.BodyParts.OfType<MimePart>())
            {
                string mediaType = part.ContentType.MimeType.ToLowerInvariant();
                if (mediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp") ||
                    part.ContentId is not { } contentId || part.Content is null || !pending.Remove(contentId))
                    continue;
                using var data = new MemoryStream();
                await part.Content.DecodeToAsync(data, token);
                inlineImages.Add(new(contentId, mediaType, data.ToArray()));
            }
        }
        return new(message.TextBody ?? (html is null ? "" : ReadHtmlAsText(html)),
            Html: html ?? "", InlineImages: inlineImages);
    }

    public async Task<IReadOnlyList<MailAttachmentInfo>> GetAttachmentsAsync(Guid id, CancellationToken token)
    {
        using var client = CreateImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadOnly, token);
        return (await GetPreviewStructureAsync(folder, uid, id, token)).Attachments;
    }

    private async Task<PreviewStructure> GetPreviewStructureAsync(IMailFolder folder, UniqueId uid, Guid id, CancellationToken token)
    {
        if (TryGetPreviewStructure(id, out var structure) && structure is not null)
            return structure;

        return RememberPreviewStructure(id, await FetchBodyStructureAsync(folder, uid, token));
    }

    private static async Task<IMessageSummary> FetchBodyStructureAsync(IMailFolder folder, UniqueId uid, CancellationToken token)
    {
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, token);
        return summaries.FirstOrDefault() ?? throw new InvalidOperationException("The message is no longer available.");
    }

    // A detached signature belongs to the signed body. A .p7s sent as a regular file
    // outside that position must remain available, including inside the signed content.
    private static bool IsSignatureSlot(BodyPart? body, BodyPartBasic part) =>
        body is BodyPartMultipart group &&
        ((group.ContentType.IsMimeType("multipart", "signed") && group.BodyParts.Count == 2 &&
          group.BodyParts[1] == part) || group.BodyParts.Any(child => IsSignatureSlot(child, part)));

    private static bool IsSignatureSlot(MimeEntity? body, MimeEntity part) =>
        body is Multipart group &&
        ((group.ContentType.IsMimeType("multipart", "signed") && group.Count == 2 && group[1] == part) ||
         group.Any(child => IsSignatureSlot(child, part)));

    private static IEnumerable<BodyPartBasic> FileAttachments(IMessageSummary summary) =>
        summary.Attachments.Where(part => !MailAttachmentInfo.IsSignaturePart(part.FileName, part.ContentType.MimeType) ||
            !IsSignatureSlot(summary.Body, part));

    internal static IEnumerable<MimeEntity> FileAttachments(MimeMessage message) =>
        message.Attachments.Where(part => !MailAttachmentInfo.IsSignaturePart(
            part.ContentDisposition?.FileName ?? part.ContentType.Name, part.ContentType.MimeType) ||
            !IsSignatureSlot(message.Body, part));

    internal static IReadOnlyList<MailAttachmentInfo> DescribeAttachments(IMessageSummary summary) =>
        FileAttachments(summary).Concat(summary.BodyParts.Where(IsStandaloneImage)).DistinctBy(part => part.PartSpecifier)
        .Select(part => new MailAttachmentInfo(part.PartSpecifier,
            part.FileName ?? (part is BodyPartMessage ? "message.eml" : "attachment"), part.ContentType.MimeType)
        {
            StandaloneSignature = MailAttachmentInfo.IsSignaturePart(part.FileName, part.ContentType.MimeType)
        }).ToArray();

    private static bool IsStandaloneImage(BodyPartBasic part) =>
        part.ContentDisposition?.Disposition.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase) == true &&
        string.IsNullOrEmpty(part.ContentId) && part.ContentLocation is null &&
        IsPreviewImage(part.ContentType.MimeType.ToLowerInvariant());

    private static bool IsPreviewImage(string mediaType) =>
        mediaType is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif" or "image/svg+xml";

    public async Task DownloadAttachmentAsync(Guid id, string partId, Stream output, CancellationToken token)
    {
        using var client = new AttachmentImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadOnly, token);
        bool rootPart = partId.Length == 0;
        using var headerStream = await folder.GetStreamAsync(uid, rootPart ? "HEADER" : partId + ".MIME", token);
        using var body = await folder.GetStreamAsync(uid, rootPart ? "TEXT" : partId, token);
        await WriteDownloadedAttachmentAsync(headerStream, body, output, rootPart, token);
    }

    private static async Task WriteDownloadedAttachmentAsync(Stream headerStream, Stream body, Stream output,
        bool rootPart, CancellationToken token)
    {
        var headers = await HeaderList.LoadAsync(headerStream, token);
        if (ContentType.TryParse(headers[HeaderId.ContentType], out var type) &&
            type.MediaType.Equals("multipart", StringComparison.OrdinalIgnoreCase))
        {
            if (rootPart)
            {
                var mimeHeaders = new HeaderList();
                foreach (var header in headers.Where(header => header.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)))
                    mimeHeaders.Add(header);
                var format = FormatOptions.Default.Clone();
                format.NewLineFormat = NewLineFormat.Dos;
                await mimeHeaders.WriteToAsync(format, output, token);
                await output.WriteAsync("\r\n"u8.ToArray(), token);
            }
            else
            {
                headerStream.Position = 0;
                await headerStream.CopyToAsync(output, token);
            }
            await body.CopyToAsync(output, token);
            return;
        }

        var encoding = MimeKit.Utils.MimeUtils.TryParse(headers[HeaderId.ContentTransferEncoding], out ContentEncoding transferEncoding)
            ? transferEncoding : ContentEncoding.Default;
        using var content = new MimeContent(body, encoding);
        await content.DecodeToAsync(output, token);
    }

    private sealed class AttachmentImapClient : ImapClient
    {
        protected override ImapFolder CreateImapFolder(ImapFolderConstructorArgs args) => new AttachmentImapFolder(args);
    }

    private sealed class AttachmentImapFolder(ImapFolderConstructorArgs args) : ImapFolder(args)
    {
        protected override Stream CreateStream(UniqueId? uid, string section, int offset, int length)
        {
            if (length <= 1024 * 1024)
                return base.CreateStream(uid, section, offset, length);
            return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        }
    }

    internal static Task WriteAttachmentDataAsync(MimeEntity entity, Stream output, CancellationToken token) =>
        entity switch
        {
            MimePart { Content: { } content } => content.DecodeToAsync(output, token),
            MessagePart { Message: { } message } => message.WriteToAsync(output, token),
            _ => entity.WriteToAsync(output, token)
        };

    // The UI publishes a new snapshot when selection changes. Only the worker touches the backlog.
    internal volatile Guid[] NearbyMessages = [];
    private sealed record ActiveDownload(Guid Id, Task<MailContent> Content);
    private volatile ActiveDownload? activeDownload;
    private volatile Dictionary<Guid, TaskCompletionSource<MailContent?>>? activeBatch;

    public async IAsyncEnumerable<(Guid Id, MailContent Content)> PrefetchContentsAsync(
        IReadOnlyList<Guid> ids, [EnumeratorCancellation] CancellationToken token,
        bool includeOversized = false, IMailFolder? opened = null)
    {
        if (ids.Count == 0)
            yield break;

        using var client = opened is null ? CreateImapClient() : null;
        var folder = opened ?? (await OpenMessageFolderAsync(client!, ids[0], FolderAccess.ReadOnly, token)).Item1;
        var known = new Dictionary<UniqueId, Guid>();
        foreach (Guid id in ids)
        {
            if (messages.TryGetValue(id, out var location) &&
                location.Folder == folder.FullName && location.Validity == folder.UidValidity)
                known.TryAdd(location.Uid, id);
        }

        if (known.Count < ids.Count)
            foreach (var uid in await ResolveMessageUidsAsync(folder, ids.ToHashSet(), token))
                known[uid] = RegisterMessage(folder, uid);

        var pending = known.ToDictionary(pair => pair.Value, pair => pair.Key);
        var backlog = new Queue<Guid>(ids);
        bool allowBatch = folder is IImapFolder;
        while (backlog.TryPeek(out var next))
        {
            token.ThrowIfCancellationRequested();
            if (!pending.ContainsKey(next))
            {
                backlog.Dequeue();
                continue;
            }
            var nearby = NearbyMessages;
            Guid id = nearby.FirstOrDefault(pending.ContainsKey, next);
            var uid = pending[id];
            if (!TryGetPreviewStructure(id, out _))
            {
                // Folder listing usually supplied BODYSTRUCTURE. Batch only the missing structures.
                var batch = nearby.Concat(backlog).Distinct()
                    .Where(candidate => pending.ContainsKey(candidate) && !TryGetPreviewStructure(candidate, out _))
                    .Take(25).Select(candidate => pending[candidate]).ToArray();
                if (batch.Length == 0)
                    continue;
                var summaries = await folder.FetchAsync(batch, MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure | MessageSummaryItems.Size, token);
                foreach (var item in summaries)
                    if (item.Body is not null && known.TryGetValue(item.UniqueId, out var messageId))
                        RememberPreviewStructure(messageId, item);
                if (!TryGetPreviewStructure(id, out _))
                {
                    pending.Remove(id); // Removed from the server since the folder was listed.
                    continue;
                }
            }
            if (allowBatch && TryGetPreviewStructure(id, out var first) && first is { Batchable: true })
            {
                var group = nearby.Concat(backlog).Distinct().Where(pending.ContainsKey).Take(12)
                    .Where(key => TryGetPreviewStructure(key, out var part) && part is { Batchable: true })
                    .Take(6).ToDictionary(key => key, _ => new TaskCompletionSource<MailContent?>(TaskCreationOptions.RunContinuationsAsynchronously));
                if (group.Count > 1 && group.ContainsKey(id))
                {
                    activeBatch = group;
                    try
                    {
                        try
                        {
                            await ((IImapFolder)folder).GetStreamsAsync(group.Keys.Select(key => pending[key]).ToArray(),
                                async (_, _, fetched, stream, ct) =>
                                {
                                    if (!known.TryGetValue(fetched, out var key) || !group.TryGetValue(key, out var slot) ||
                                        stream.Length > 256 * 1024) return;
                                    using var message = await MimeMessage.LoadAsync(stream, ct);
                                    var content = await ReadMessageContentAsync(message, ct);
                                    if (!string.IsNullOrWhiteSpace(content.Body) || !string.IsNullOrWhiteSpace(content.Html))
                                        slot.TrySetResult(content with { AttachmentList = [] });
                                }, token);
                        }
                        catch (Exception error) when (error is ImapCommandException or FormatException or NotSupportedException)
                        {
                            allowBatch = false;
                        }
                        foreach (var (key, slot) in group)
                        {
                            slot.TrySetResult(null);
                            if (await slot.Task is not { } content) continue;
                            pending.Remove(key);
                            yield return (key, content);
                        }
                    }
                    finally
                    {
                        activeBatch = null;
                        foreach (var slot in group.Values) slot.TrySetResult(null);
                    }
                    if (!pending.ContainsKey(id)) continue;
                    allowBatch = false;
                }
            }
            pending.Remove(id);
            var download = LoadContentAsync(folder, uid, id, token);
            activeDownload = new(id, download);
            try
            {
                MailContent content;
                try { content = await download; }
                catch (MessageNotFoundException) { continue; }
                if (includeOversized || !content.PreviewTooLarge)
                    yield return (id, content);
            }
            finally { activeDownload = null; }
        }
    }

    private static async Task<(string? Text, bool Limited)> ReadTextPartAsync(
        IMailFolder folder, UniqueId uid, BodyPartText? part, CancellationToken token)
    {
        if (part is null || part.IsAttachment)
            return (null, false);

        using var stream = await ReadPreviewPartAsync(folder, uid, part, MaxPreviewTextBytes, token);
        if (stream is null)
            return (null, true);
        return (DecodePreviewText(part, stream), false);
    }

    private static string DecodePreviewText(BodyPartText part, Stream stream)
    {
        using var text = new TextPart(part.ContentType.MediaSubtype)
        {
            Content = new MimeContent(stream, PreviewEncoding(part))
        };
        text.ContentType.Charset = part.ContentType.Charset;
        return text.Text;
    }

    private static async Task<Stream?> ReadPreviewPartAsync(IMailFolder folder, UniqueId uid, BodyPartBasic part,
        int limit, CancellationToken token)
    {
        if (limit <= 0 || part.Octets > limit)
            return null;
        // Request one extra byte to detect an oversized part even if BODYSTRUCTURE understated its size.
        var stream = await folder.GetStreamAsync(uid, PreviewSection(part), 0, limit + 1, token);
        if (stream.Length <= limit)
            return stream;
        stream.Dispose();
        return null;
    }

    private static string PreviewSection(BodyPart part) =>
        string.IsNullOrEmpty(part.PartSpecifier) ? "TEXT" : part.PartSpecifier;

    private static ContentEncoding PreviewEncoding(BodyPartBasic part) => part.ContentTransferEncoding?.ToLowerInvariant() switch
    {
        "base64" => ContentEncoding.Base64,
        "quoted-printable" => ContentEncoding.QuotedPrintable,
        "x-uuencode" or "uuencode" or "uue" or "x-uue" => ContentEncoding.UUEncode,
        _ => ContentEncoding.Default
    };

    internal static string ReadReminderText(string? value)
    {
        string text = value ?? "";
        for (int pass = 0; pass < 3; pass++)
        {
            string decoded = System.Net.WebUtility.HtmlDecode(text);
            if (decoded == text)
                break;
            text = decoded;
        }

        if (text.Contains('<'))
            text = ReadHtmlAsText(text);

        // A byte-limited excerpt can end mid-tag or contain a bare stylesheet.
        return Regex.IsMatch(text, @"<\s*(?:[!/?]|[a-z][\w:-]*(?=\s|[/>]|$))|&(?:lt|#0*60|#x0*3c);|/\*|@(?:media|font-face|import|supports)\b|\{\s*[-\w]+\s*:",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "" : text;
    }

    internal static string ReadHtmlAsText(string html)
    {
        using var reader = new StringReader(html);
        return string.Concat(HtmlTextChunks(reader, CancellationToken.None)).Trim();
    }

    private static IEnumerable<string> HtmlTextChunks(TextReader reader, CancellationToken token)
    {
        var tokenizer = new HtmlTokenizer(reader) { DecodeCharacterReferences = true };
        string? hiddenTag = null;
        while (tokenizer.ReadNextToken(out var part))
        {
            token.ThrowIfCancellationRequested();
            if (hiddenTag is not null)
            {
                if (part is HtmlTagToken { IsEndTag: true } close &&
                    hiddenTag.Equals(close.Name, StringComparison.OrdinalIgnoreCase))
                    hiddenTag = null;
                continue;
            }
            // Skip individual metadata elements. HTML allows the closing head tag
            // to be omitted, so waiting for it can discard the entire message.
            if (part is HtmlTagToken { IsEndTag: false, IsEmptyElement: false } open &&
                open.Name.ToLowerInvariant() is "style" or "script" or "title" or "template" or "noscript" or "xml")
            {
                hiddenTag = open.Name;
                continue;
            }
            if (part is HtmlDataToken data && part.Kind == HtmlTokenKind.Data)
                yield return data.Data;
            else if (part is HtmlTagToken { Id: HtmlTagId.Br or HtmlTagId.P or HtmlTagId.Div })
                yield return Environment.NewLine;
        }
    }

    public async Task<bool> MarkResponseAsync(ResponseOrigin response, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var folder = await ResolveFolderAsync(client, response.Folder, token);
        if (folder is null)
            return false;
        await folder.OpenAsync(FolderAccess.ReadWrite, token);
        if (response.IsReply ? !folder.PermanentFlags.HasFlag(MessageFlags.Answered) :
            !folder.PermanentFlags.HasFlag(MessageFlags.UserDefined) &&
            !folder.PermanentKeywords.Contains(ForwardedKeyword, StringComparer.OrdinalIgnoreCase))
            return false;

        var uids = await ResolveMessageUidsAsync(folder, [response.MessageId], token);
        if (response.IsReply)
            await folder.AddFlagsAsync(uids, MessageFlags.Answered, true, token);
        else
            await folder.AddFlagsAsync(uids, MessageFlags.None, [ForwardedKeyword], true, token);
        return true;
    }

    public async Task<IReadOnlyCollection<Guid>> MarkAllReadAsync(string folderName, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var folder = await ResolveFolderAsync(client, folderName, token)
            ?? throw new InvalidOperationException("The folder is unavailable on this server.");
        await folder.OpenAsync(FolderAccess.ReadWrite, token);
        var unread = await folder.SearchAsync(SearchQuery.NotSeen, token);
        foreach (var batch in unread.Chunk(1000))
            await folder.AddFlagsAsync(batch, MessageFlags.Seen, true, token);
        return unread.Select(uid => RegisterMessage(folder, uid)).ToArray();
    }

    public async Task UpdateFlagsAsync(string folderName, Guid id, bool? read, bool? star, CancellationToken token)
    {
        // A selection can update many messages at once. Limit flag writes per account
        // so rapid clicks do not exhaust the server's simultaneous connection limit.
        await flagUpdateGate.WaitAsync(token);
        try
        {
            await RetryFlagUpdateAsync(() => UpdateFlagsCoreAsync(folderName, id, read, star, token), token);
        }
        finally
        {
            flagUpdateGate.Release();
        }
    }

    internal static async Task RetryFlagUpdateAsync(Func<Task> update, CancellationToken token)
    {
        // Setting/clearing these flags is idempotent, even if the server applied
        // the previous request before the connection dropped. Each attempt opens
        // a fresh connection; retain the account gate to avoid a reconnect storm.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await update();
                return;
            }
            catch (Exception error) when (attempt < 2 && !token.IsCancellationRequested && IsTemporaryFlagFailure(error))
            {
                await Task.Delay(attempt == 0 ? 500 : 1500, token);
            }
        }
    }

    private static bool IsTemporaryFlagFailure(Exception error) => error switch
    {
        AuthenticationException or SslHandshakeException => false,
        // Gmail sometimes rejects STORE with this server error on a live connection.
        // Other NO responses can indicate permanent failures such as denied access.
        ImapCommandException command => command.Response == ImapCommandResponse.No &&
            string.Equals(command.ResponseText?.Trim(), "System Error (Failure)", StringComparison.OrdinalIgnoreCase),
        IOException or System.Net.Sockets.SocketException or TimeoutException or
            ProtocolException or ServiceNotConnectedException => true,
        // MailKit can report its own connection timeout as cancellation.
        OperationCanceledException => true,
        _ => false
    };

    private async Task UpdateFlagsCoreAsync(string folderName, Guid id, bool? read, bool? star, CancellationToken token)
    {
        using var client = CreateImapClient();
        IMailFolder folder;
        UniqueId uid;
        if (messages.ContainsKey(id))
        {
            (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadWrite, token);
        }
        else
        {
            await ConnectAsync(client, incoming, token);
            folder = await ResolveFolderAsync(client, folderName, token)
                ?? throw new InvalidOperationException("The message folder is unavailable on this server.");
            await folder.OpenAsync(FolderAccess.ReadWrite, token);
            uid = (await ResolveMessageUidsAsync(folder, [id], token))[0];
        }
        var add = MessageFlags.None;
        var remove = MessageFlags.None;
        if (read == true) add |= MessageFlags.Seen;
        if (read == false) remove |= MessageFlags.Seen;
        if (star == true) add |= MessageFlags.Flagged;
        if (star == false) remove |= MessageFlags.Flagged;
        if (add != MessageFlags.None)
            await folder.AddFlagsAsync(uid, add, true, token);
        if (remove != MessageFlags.None)
            await folder.RemoveFlagsAsync(uid, remove, true, token);
    }

    public async Task<MessageMoveResult> DeleteAsync(string folder, IReadOnlyCollection<Guid> ids, CancellationToken token)
    {
        if (folder != "Trash")
        {
            return await MoveMessagesAsync(folder, "Trash", ids, token);
        }
        if (ids.Count == 0)
            return new(true);

        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var source = await ResolveFolderAsync(client, folder, token)
            ?? throw new InvalidOperationException("The source folder is unavailable on this server.");
        if (!client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
            throw new InvalidOperationException("This server cannot permanently delete only the selected messages.");

        await source.OpenAsync(FolderAccess.ReadWrite, token);
        var uids = await ResolveMessageUidsAsync(source, ids, token);
        uint sourceValidity = source.UidValidity;
        await CompleteMessageRemovalAsync(async cancellation =>
        {
            await source.AddFlagsAsync(uids, MessageFlags.Deleted | MessageFlags.Seen, true, cancellation);
            await source.ExpungeAsync(uids, cancellation);
            return new MessageMoveResult(true);
        }, cancellation => AreSourceMessagesAbsentAsync(source.FullName, sourceValidity, uids, cancellation), token);
        foreach (Guid id in ids)
            messages.TryRemove(id, out _);
        return new(true);
    }

    public Task<MessageMoveResult> MoveAsync(string sourceFolder, string destinationFolder, IReadOnlyCollection<Guid> ids,
        CancellationToken token) =>
        MoveMessagesAsync(sourceFolder, destinationFolder, ids, token);

    private async Task<MessageMoveResult> MoveMessagesAsync(string sourceFolder, string destinationFolder, IReadOnlyCollection<Guid> ids,
        CancellationToken token)
    {
        if (ids.Count == 0)
            return new(false);
        if (sourceFolder == destinationFolder)
            throw new InvalidOperationException("Choose a different destination folder.");

        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var source = await ResolveFolderAsync(client, sourceFolder, token)
            ?? throw new InvalidOperationException("The source folder is unavailable on this server.");
        var destination = await ResolveFolderAsync(client, destinationFolder, token);
        if (destination is null || destination.FullName == source.FullName)
            throw new InvalidOperationException("The destination folder is unavailable on this server.");
        if ((client.Capabilities & (ImapCapabilities.UidPlus | ImapCapabilities.Move)) == 0)
            throw new InvalidOperationException("This server cannot move only the selected messages.");

        await source.OpenAsync(FolderAccess.ReadWrite, token);
        var uids = await ResolveMessageUidsAsync(source, ids, token);
        bool markRead = MailFolders.MarksMovedMessagesRead(destinationFolder) ||
            MailFolders.MarksMovedMessagesRead(destination.Name);
        uint sourceValidity = source.UidValidity;
        var result = await CompleteMessageRemovalAsync(async cancellation =>
        {
            var moved = await source.MoveToAsync(uids, destination, cancellation);
            bool markedRead = false;
            if (markRead && moved.Count == uids.Count)
            {
                try
                {
                    await destination.OpenAsync(FolderAccess.ReadWrite, cancellation);
                    var movedUids = moved.Destination.ToList();
                    if (movedUids.All(uid => uid.Validity == 0 || uid.Validity == destination.UidValidity))
                    {
                        await destination.AddFlagsAsync(movedUids, MessageFlags.Seen, true, cancellation);
                        markedRead = true;
                    }
                }
                catch (Exception error)
                {
                    // The move already succeeded. A later refresh can read the destination flags.
                    System.Diagnostics.Debug.WriteLine($"Could not confirm the destination read flag ({error.GetType().Name}).");
                }
            }
            var destinationIds = new Dictionary<Guid, Guid>();
            foreach (var pair in moved)
            {
                var uid = pair.Value;
                uint validity = uid.Validity == 0 ? destination.UidValidity : uid.Validity;
                if (validity == 0)
                    continue;
                var sourceId = MessageIdFor(source, pair.Key);
                var id = MessageIdFor(destination.FullName, validity, uid);
                destinationIds[sourceId] = id;
                messages.TryAdd(id, (destination.FullName, validity, uid));
                if (TryGetPreviewStructure(sourceId, out var structure) && structure is not null)
                    RememberPreviewStructure(id, structure);
            }
            return new MessageMoveResult(markedRead, destinationIds);
        }, cancellation => AreSourceMessagesAbsentAsync(source.FullName, sourceValidity, uids, cancellation), token);
        foreach (Guid id in ids)
            messages.TryRemove(id, out _);
        return result;
    }

    internal static async Task<MessageMoveResult> CompleteMessageRemovalAsync(
        Func<CancellationToken, Task<MessageMoveResult>> remove,
        Func<CancellationToken, Task<bool>> confirmAbsent, CancellationToken token)
    {
        try { return await remove(token); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"Message removal needs confirmation ({error.GetType().Name}).");
            using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(token);
            confirmation.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (await confirmAbsent(confirmation.Token))
                    return new(false); // Source removal confirmed; refresh destination counts and IDs normally.
            }
            catch (Exception confirmationError)
            {
                System.Diagnostics.Debug.WriteLine($"Could not confirm message removal ({confirmationError.GetType().Name}).");
            }
            throw; // Keep the original failure when the server cannot confirm removal.
        }
    }

    private async Task<bool> AreSourceMessagesAbsentAsync(string folderName, uint expectedValidity,
        IList<UniqueId> uids, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var source = await client.GetFolderAsync(folderName, token);
        await source.OpenAsync(FolderAccess.ReadOnly, token);
        if (source.UidValidity != expectedValidity || uids.Count == 0)
            return false;
        var remaining = await source.SearchAsync(SearchQuery.Uids(uids), token);
        return remaining.Count == 0;
    }

    private async Task<IList<UniqueId>> ResolveMessageUidsAsync(IMailFolder source, IReadOnlyCollection<Guid> ids,
        CancellationToken token)
    {
        var uids = new List<UniqueId>(ids.Count);
        foreach (Guid id in ids)
        {
            if (messages.TryGetValue(id, out var message) &&
                message.Folder == source.FullName && message.Validity == source.UidValidity)
                uids.Add(message.Uid);
        }

        if (uids.Count == ids.Count)
            return uids;

        // Cached rows carry stable IDs, while the UID map is populated by the live fetch.
        uids.Clear();
        var pending = ids.ToHashSet();
        var serverUids = await source.SearchAsync(SearchQuery.All, token);
        for (int i = serverUids.Count - 1; i >= 0 && pending.Count > 0; i--)
        {
            token.ThrowIfCancellationRequested();
            UniqueId uid = serverUids[i];
            if (pending.Remove(MessageIdFor(source, uid)))
                uids.Add(uid);
        }

        if (pending.Count > 0)
            throw new InvalidOperationException("Refresh the folder and select the messages again.");
        return uids;
    }

    public async Task<IReadOnlySet<Guid>> GetExportMessageIdsAsync(string folder, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var source = await ResolveFolderAsync(client, folder, token)
            ?? throw new InvalidOperationException("The folder is unavailable on the server.");
        await source.OpenAsync(FolderAccess.ReadOnly, token);
        var uids = await source.SearchAsync(SearchQuery.All, token);
        return uids.Select(uid => RegisterMessage(source, uid)).ToHashSet();
    }

    public async Task ExportMessageAsync(string folder, Guid id, Stream output, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var source = await ResolveFolderAsync(client, folder, token)
            ?? throw new InvalidOperationException("The folder is unavailable on the server.");
        await source.OpenAsync(FolderAccess.ReadOnly, token);
        var uids = await ResolveMessageUidsAsync(source, [id], token);
        using var original = await source.GetStreamAsync(uids.Single(), token);
        await original.CopyToAsync(output, token);
    }

    public async Task ExportAsync(string folder, IReadOnlySet<Guid>? ids, System.IO.Compression.ZipArchive archive,
        IProgress<(int Done, int Total)> progress, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        var source = await ResolveFolderAsync(client, folder, token)
            ?? throw new InvalidOperationException("The folder is unavailable on the server.");
        await source.OpenAsync(FolderAccess.ReadOnly, token);
        var uids = ids is null
            ? await source.SearchAsync(SearchQuery.All, token)
            : await ResolveMessageUidsAsync(source, ids, token);
        var names = new ExportFileNames();
        progress.Report((0, uids.Count));
        for (int i = 0; i < uids.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            using var message = await source.GetStreamAsync(uids[i], token);
            using var buffered = message.CanSeek ? null : new MemoryStream();
            var original = (Stream?)buffered ?? message;
            if (buffered is not null)
            {
                await message.CopyToAsync(buffered, token);
                buffered.Position = 0;
            }

            var parser = new MimeParser(original, MimeFormat.Entity);
            var headers = await parser.ParseHeadersAsync(token);
            DateTime? date = MimeKit.Utils.DateUtils.TryParse(headers[HeaderId.Date], out var sent)
                ? sent.LocalDateTime : null;
            if (date is null)
            {
                var summaries = await source.FetchAsync([uids[i]], MessageSummaryItems.InternalDate, token);
                date = summaries.FirstOrDefault()?.InternalDate?.LocalDateTime;
            }
            original.Position = 0;
            await using var output = archive.CreateEntry(names.Message(date, headers[HeaderId.Subject])).Open();
            await original.CopyToAsync(output, token);
            if (i == 0 || (i + 1) % 25 == 0 || i + 1 == uids.Count)
                progress.Report((i + 1, uids.Count));
        }
    }

    public async Task<DraftSaveResult> SaveDraftAsync(OutgoingMail mail, Guid? replacing, CancellationToken token)
    {
        string messageId = MimeKit.Utils.MimeUtils.GenerateMessageId();
        using var message = await Task.Run(() => CreateOutgoingMessage(mail, messageId, draft: true), token);
        Guid? pendingReplacement = replacing;
        return await CompleteDraftSaveAsync(async (allowAppend, cancellation) =>
        {
            var saved = await SaveDraftCopyAsync(message, messageId, mail, pendingReplacement, allowAppend, cancellation);
            if (saved.Replaced)
                pendingReplacement = null;
            return saved;
        }, token);
    }

    internal static async Task<DraftSaveResult> CompleteDraftSaveAsync(
        Func<bool, CancellationToken, Task<DraftSaveResult>> saveCopy, CancellationToken token)
    {
        DraftSaveResult? accepted = null;
        Exception? failure = null;
        using var saveTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        saveTimeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            accepted = await saveCopy(true, saveTimeout.Token);
            if (accepted.Summary is not null)
                return accepted;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            failure = error;
            System.Diagnostics.Debug.WriteLine($"Draft save confirmation needed ({error.GetType().Name}).");
        }

        if (!token.IsCancellationRequested)
        {
            using var confirmationTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            confirmationTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                // Reuse the same Message-ID and only search. An uncertain APPEND must not be repeated.
                var confirmed = await saveCopy(false, confirmationTimeout.Token);
                return accepted is { Replaced: true } ? confirmed with { Replaced = true } : confirmed;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                failure = error;
                System.Diagnostics.Debug.WriteLine($"Draft confirmation failed ({error.GetType().Name}).");
            }
        }
        // A successful APPEND remains a server save even if its UID cannot yet be found.
        if (accepted is not null)
            return accepted;
        token.ThrowIfCancellationRequested();
        throw new IOException("Could not confirm the draft on the mail server.", failure);
    }

    private async Task<DraftSaveResult> SaveDraftCopyAsync(MimeMessage message, string messageId, OutgoingMail mail,
        Guid? replacing, bool allowAppend, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token, timeoutMilliseconds: 45000);
        var drafts = (await FindFoldersAsync(client, token, "Drafts")).GetValueOrDefault("Drafts")
            ?? throw new InvalidOperationException("Lit3Mail could not find the server's Drafts folder.");
        await drafts.OpenAsync(FolderAccess.ReadWrite, token);

        var options = FormatOptions.Default.Clone();
        options.HiddenHeaders.Remove(HeaderId.Bcc);
        UniqueId? uid;
        if (allowAppend)
            uid = await drafts.AppendAsync(options, message, MessageFlags.Draft, token);
        else
        {
            uid = null;
            foreach (int delay in new[] { 0, 500, 1000, 2000 })
            {
                if (delay > 0)
                    await Task.Delay(delay, token);
                var matches = await drafts.SearchAsync(SearchQuery.HeaderContains("Message-ID", $"<{messageId}>"), token);
                if (matches.Count == 0)
                    continue;
                uid = matches[^1];
                break;
            }
            if (uid is null)
                throw new IOException("The server draft could not be found after reconnecting.");
        }
        bool replaced = false;
        string? warning = null;
        // The new copy is already saved. Failure to locate it or remove the previous copy is separate.
        try
        {
            if (uid is null)
            {
                var matches = await drafts.SearchAsync(SearchQuery.HeaderContains("Message-ID", $"<{messageId}>"), token);
                uid = matches.Count > 0 ? matches[^1] : null;
            }
            if (replacing is { } oldId)
            {
                if (!messages.TryGetValue(oldId, out var old) || old.Folder != drafts.FullName ||
                    old.Validity != drafts.UidValidity || !client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                    warning = "The new draft was saved. The previous copy is still in Drafts.";
                else
                {
                    await ExpungeDraftAsync(drafts, old.Uid, token);
                    messages.TryRemove(oldId, out _);
                    replaced = true;
                }
            }
        }
        catch (Exception)
        {
            warning = "The draft was saved, but Lit3Mail could not finish updating the Drafts folder.";
        }

        var summary = uid is { } id
            ? new MailSummary(RegisterMessage(drafts, id), "Drafts", false, false, mail.Files is { Count: > 0 }, mail.Subject, mail.To,
                message.Date.LocalDateTime, mail.From, Addresses(message.To), Addresses(message.Cc), mail.ReplyTo,
                BccAddresses: Addresses(message.Bcc), ExplicitReplyToAddresses: Addresses(message.ReplyTo),
                ReplyThread: CreateReplyHeaders(message.MessageId, string.Join(" ", message.References.Select(id => $"<{id}>")), message.InReplyTo),
                Contacts: MailContact.FromHeaders(message.From, message.To, message.Cc, message.Bcc, message.ReplyTo, message.Headers),
                Protocols: MessageProtocolDetails.FromHeaders(message.Headers))
            : null;
        if (summary is null)
            warning ??= "The server accepted the draft, but Lit3Mail could not locate it in Drafts yet.";
        return new(summary, replaced, warning);
    }

    public async Task<OutgoingMail> LoadDraftAsync(Guid id, CancellationToken token)
    {
        using var client = CreateImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadOnly, token);
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.Size, token);
        if (summaries.FirstOrDefault()?.Size is not { } size || size > ComposeAttachmentLimits.MaxDraftMessageBytes)
            throw new DraftSizeException("The draft size could not be verified or exceeds the 80 MiB download limit.");
        using var message = await folder.GetMessageAsync(uid, token);
        var content = await ReadMessageContentAsync(message, token);
        var files = new List<MailFileAttachment>();
        int totalBytes = 0;
        foreach (var part in FileAttachments(message))
        {
            using var data = new ComposeAttachmentLimits.DecodeBuffer(ComposeAttachmentLimits.RemainingFileBytes(totalBytes));
            await WriteAttachmentDataAsync(part, data, token);
            totalBytes += (int)data.Length;
            string fileName = part.ContentDisposition?.FileName ?? part.ContentType.Name ??
                (part is MessagePart ? "message.eml" : "attachment");
            files.Add(new(fileName, part.ContentType.MimeType, data.ToArray()));
        }
        return new(Addresses(message.From), message.ReplyTo.Mailboxes.FirstOrDefault()?.Address ?? "",
            Addresses(message.To), Addresses(message.Cc), message.Subject ?? "", content.Body, content.Html,
            content.InlineImages, Bcc: Addresses(message.Bcc), Files: files,
            Thread: message.InReplyTo is not null || message.References.Count > 0
                ? new(message.InReplyTo, message.References.ToArray()) : null,
            RequestDelivery: message.Headers["X-Lit3Mail-Request-Delivery"] == "yes",
            RequestReadReceipt: message.Headers["Disposition-Notification-To"] is not null);
    }

    public async Task RemoveDraftAsync(Guid id, CancellationToken token)
    {
        using var client = CreateImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, id, FolderAccess.ReadWrite, token);
        if (!client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
            throw new InvalidOperationException("The server does not support removing a single draft.");
        await ExpungeDraftAsync(folder, uid, token);
        messages.TryRemove(id, out _);
    }

    private static async Task ExpungeDraftAsync(IMailFolder folder, UniqueId uid, CancellationToken token)
    {
        await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, token);
        await folder.ExpungeAsync([uid], token);
    }

    public async Task<SentMailResult> SendAsync(OutgoingMail mail, CancellationToken token)
    {
        string messageId = mail.SubmissionId ?? MimeKit.Utils.MimeUtils.GenerateMessageId();
        using var message = await Task.Run(() => CreateOutgoingMessage(mail, messageId), token);
        if (mail.RetryUncertain)
        {
            var previous = await FindAcceptedSubmissionAsync(message, messageId, mail, token);
            if (previous is not null) return previous;
        }
        using (var client = new NotificationSmtpClient(mail.RequestDelivery))
        {
            if (mail.RequestDelivery) client.DeliveryStatusNotificationType = DeliveryStatusNotificationType.HeadersOnly;
            await ConnectAsync(client, outgoing, token);
            var options = MailProtocols.SubmissionFormat(message, client.Capabilities, mail.RequestDelivery);
            client.Timeout = 600_000; // RFC 5321 allows a slow final DATA acknowledgement.
            var progress = new SubmissionProgress();
            try { await client.SendAsync(options, message, token, progress); }
            catch (Exception error) when (IsUncertainSubmission(error, progress.Started || client.RecipientAccepted))
            {
                using var confirmation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    if (await FindAcceptedSubmissionAsync(message, messageId, mail, confirmation.Token) is { } found)
                        return found;
                }
                catch (Exception) { } // Absence or a failed search cannot prove non-delivery.
                throw new DeliveryUncertainException(messageId, error);
            }
        }

        // SMTP has accepted the message. A failure to file the copy must never cause a resend.
        return await CompleteSentCopyAsync((allowAppend, cancellation) =>
            FileSentCopyAsync(message, messageId, mail, allowAppend, cancellation), token);
    }

    internal static async Task<SentMailResult> CompleteSentCopyAsync(
        Func<bool, CancellationToken, Task<SentMailResult>> fileCopy, CancellationToken token)
    {
        using var filingTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        filingTimeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            return await fileCopy(true, filingTimeout.Token);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Sent-copy filing failed ({error.GetType().Name}): {error.Message}");
        }

        if (!token.IsCancellationRequested)
        {
            // APPEND may have succeeded before a connection dropped. Reconnect and only search;
            // repeating APPEND could create a duplicate copy, and SMTP must never run again here.
            using var confirmationTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            confirmationTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                return await fileCopy(false, confirmationTimeout.Token);
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"Sent-copy confirmation failed ({error.GetType().Name}): {error.Message}");
            }
        }
        return new(null, "Message sent successfully. The Sent copy could not be confirmed. Check Sent before saving another copy; do not resend the email.");
    }

    private static string CleanIdentityHeader(string value) =>
        string.Join(" ", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static MimeMessage CreateOutgoingMessage(OutgoingMail mail, string messageId, bool draft = false)
    {
        var message = new MimeMessage
        {
            MessageId = messageId,
            Subject = mail.Subject,
            Body = CreateMimeBody(mail)
        };
        if (mail.Thread is { } thread)
        {
            message.InReplyTo = thread.InReplyTo;
            message.References.AddRange(thread.References);
        }
        string senderName = CleanIdentityHeader(mail.SenderName);
        var from = MailboxAddress.Parse(mail.From);
        if (senderName.Length > 0) from.Name = senderName;
        message.From.Add(from);
        string organisation = CleanIdentityHeader(mail.Organisation);
        if (organisation.Length > 0) message.Headers.Add("Organization", organisation);
        if (draft && MailboxAddress.TryParse(mail.ReplyTo, out var replyTo))
            message.ReplyTo.Add(replyTo);
        else if (!draft && !string.IsNullOrWhiteSpace(mail.ReplyTo))
            message.ReplyTo.Add(MailboxAddress.Parse(mail.ReplyTo));
        foreach (var address in message.ReplyTo.Mailboxes)
            if (senderName.Length > 0 && string.IsNullOrEmpty(address.Name) &&
                address.Address.Equals(from.Address, StringComparison.OrdinalIgnoreCase))
                address.Name = senderName;
        AddRecipients(message.To, mail.To, draft);
        AddRecipients(message.Cc, mail.Cc, draft);
        AddRecipients(message.Bcc, mail.Bcc, draft);
        if (mail.RequestReadReceipt) message.Headers.Add("Disposition-Notification-To", message.From.ToString());
        if (draft && mail.RequestDelivery) message.Headers.Add("X-Lit3Mail-Request-Delivery", "yes");
        return message;
    }

    internal static FormatOptions CreateSmtpFormatOptions()
    {
        var options = FormatOptions.Default.Clone();
        options.HiddenHeaders.Add(HeaderId.Bcc);
        return options;
    }

    private async Task<SentMailResult> FileSentCopyAsync(MimeMessage message, string messageId, OutgoingMail mail, bool allowAppend, CancellationToken token)
    {
        using var imap = CreateImapClient();
        await ConnectAsync(imap, incoming, token);
        var sent = (await FindFoldersAsync(imap, token, "Sent")).GetValueOrDefault("Sent");
        if (sent is null)
            return new(null, "Message sent. The server has no Sent folder Lit3Mail can use.");

        await sent.OpenAsync(FolderAccess.ReadOnly, token);
        var criteria = SearchQuery.HeaderContains("Message-ID", $"<{messageId}>");
        var matches = await sent.SearchAsync(criteria, token);
        UniqueId? uid = matches.Count > 0 ? matches[^1] : null;
        bool gmailFilesCopy = string.Equals(incoming.Host, "imap.gmail.com", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(outgoing.Host, "smtp.gmail.com", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(incoming.User, outgoing.User, StringComparison.OrdinalIgnoreCase);
        if (uid is null)
        {
            // Allow server-filed copies and a previous uncertain APPEND to become searchable.
            foreach (int delay in new[] { 250, 750, 1500 })
            {
                await Task.Delay(delay, token);
                matches = await sent.SearchAsync(criteria, token);
                if (matches.Count == 0)
                    continue;
                uid = matches[^1];
                break;
            }

        }
        if (uid is null)
        {
            if (gmailFilesCopy)
                return new(null); // Gmail SMTP is responsible for filing its copy.
            if (!allowAppend)
                return new(null, "Message sent successfully. The Sent copy could not be confirmed. Check Sent before saving another copy; do not resend the email.");
            uid = await sent.AppendAsync(message, MessageFlags.Seen, token);
        }

        return uid is { } id
            ? new(new MailSummary(RegisterMessage(sent, id), "Sent", true, false, mail.Files is { Count: > 0 }, mail.Subject,
                mail.To, message.Date.LocalDateTime, mail.From, Addresses(message.To), Addresses(message.Cc),
                string.IsNullOrWhiteSpace(mail.ReplyTo) ? mail.From : mail.ReplyTo,
                BccAddresses: Addresses(message.Bcc), ExplicitReplyToAddresses: Addresses(message.ReplyTo),
                ReplyThread: CreateReplyHeaders(message.MessageId, string.Join(" ", message.References.Select(id => $"<{id}>")), message.InReplyTo),
                Contacts: MailContact.FromHeaders(message.From, message.To, message.Cc, message.Bcc, message.ReplyTo, message.Headers),
                Protocols: MessageProtocolDetails.FromHeaders(message.Headers)))
            : new(null);
    }

    internal static ReplyHeaders? CreateReplyHeaders(string? messageId, string? references, string? inReplyTo)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return null;
        var chain = MimeKit.Utils.MimeUtils.EnumerateReferences(references ?? "").ToList();
        if (chain.Count == 0 && !string.IsNullOrWhiteSpace(inReplyTo))
            chain.AddRange(MimeKit.Utils.MimeUtils.EnumerateReferences($"<{inReplyTo.Trim('<', '>')}>"));
        chain.Add(messageId);
        return new(messageId, chain.Distinct(StringComparer.Ordinal).ToArray());
    }

    internal static MimeEntity CreateMimeBody(OutgoingMail mail)
    {
        var builder = new BodyBuilder { TextBody = mail.Body, HtmlBody = mail.Html };
        foreach (var image in mail.InlineImages ?? [])
        {
            var part = builder.LinkedResources.Add("image.png", image.Bytes, ContentType.Parse(image.MediaType));
            part.ContentId = image.ContentId;
        }
        foreach (var file in mail.Files ?? [])
        {
            if (file.MediaType.Equals("message/rfc822", StringComparison.OrdinalIgnoreCase))
            {
                using var source = new MemoryStream(file.Bytes, writable: false);
                builder.Attachments.Add(new MessagePart
                {
                    Message = MimeMessage.Load(source),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = file.FileName }
                });
            }
            else
                builder.Attachments.Add(file.FileName, file.Bytes, ContentType.Parse(file.MediaType));
        }
        return builder.ToMessageBody();
    }

    internal static void AddRecipients(InternetAddressList recipients, string input, bool allowIncomplete = false)
    {
        foreach (string segment in RecipientSeparators.Split(input))
        {
            if (!allowIncomplete)
                recipients.AddRange(InternetAddressList.Parse(segment));
            else if (InternetAddressList.TryParse(segment, out var parsed))
                recipients.AddRange(parsed);
        }
    }
}
















