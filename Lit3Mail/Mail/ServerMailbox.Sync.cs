using System.Collections.Concurrent;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

namespace Lit3Mail;

internal sealed partial class ServerMailbox
{
    private sealed class FolderSync
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public uint Validity;
        public ulong ModSeq;
        public Dictionary<UniqueId, MailSummary> Messages = new();
    }

    private readonly ConcurrentDictionary<string, FolderSync> folderSyncs = new(StringComparer.Ordinal);

    private async Task<IReadOnlyList<MailSummary>> ListIncrementallyAsync(string folder, CancellationToken token,
        Action<IReadOnlyList<MailSummary>>? publishBatch, int? limit, Guid? prioritizedMessage, Action<bool>? summaryLoadingChanged,
        Action<int>? summaryProgress, ArrivalDownloads? downloads, Action? syncProgress)
    {
        var state = folderSyncs.GetOrAdd(folder, _ => new FolderSync());
        await state.Gate.WaitAsync(token);
        try
        {
            using var client = CreateImapClient();
            await ConnectAsync(client, incoming, token);
            syncProgress?.Invoke();
            bool quick = false;
            if (state.ModSeq > 0 && client.Capabilities.HasFlag(ImapCapabilities.QuickResync))
            {
                try { await client.EnableQuickResyncAsync(token); quick = true; }
                catch (ImapCommandException) { } // Advertised extensions can still be rejected.
            }
            var remote = await ResolveFolderAsync(client, folder, token);
            if (remote is null)
                return [];

            // Preserve completed summary batches, but advance the mod-sequence only after a complete sync.
            var merged = new Dictionary<UniqueId, MailSummary>(state.Messages);
            void OnFlags(object? sender, MessageFlagsChangedEventArgs args)
            {
                if (args.UniqueId is { } uid && merged.TryGetValue(uid, out var summary))
                    merged[uid] = WithFlags(summary, args.Flags, args.Keywords);
            }
            void OnVanished(object? sender, MessagesVanishedEventArgs args)
            {
                foreach (var uid in args.UniqueIds)
                    merged.Remove(uid);
            }
            remote.MessageFlagsChanged += OnFlags;
            remote.MessagesVanished += OnVanished;
            try
            {
                if (quick)
                {
                    try
                    {
                        await remote.OpenAsync(FolderAccess.ReadOnly, state.Validity, state.ModSeq,
                            state.Messages.Keys.OrderBy(uid => uid.Id).ToArray(), token);
                    }
                    catch (Exception error) when (error is ImapCommandException or NotSupportedException or InvalidOperationException)
                    {
                        quick = false;
                        await remote.OpenAsync(FolderAccess.ReadOnly, token);
                    }
                }
                else
                    await remote.OpenAsync(FolderAccess.ReadOnly, token);

                syncProgress?.Invoke();
                bool sameValidity = state.Validity == remote.UidValidity;
                // Capture the checkpoint before FETCH: later changes are picked up next time.
                ulong checkpoint = remote.Supports(FolderFeature.ModSequences) ? remote.HighestModSeq : 0;
                var live = (await remote.SearchAsync(SearchQuery.All, token)).ToHashSet();
                syncProgress?.Invoke();
                ReconcileSyncMembership(merged, live, sameValidity);

                var existing = live.Where(merged.ContainsKey).OrderBy(uid => uid.Id).ToArray();
                if ((!quick || checkpoint == 0) && existing.Length > 0)
                {
                    bool changedSince = sameValidity && state.ModSeq > 0 && remote.Supports(FolderFeature.ModSequences);
                    var flags = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags);
                    if (changedSince)
                        flags.ChangedSince = state.ModSeq;
                    foreach (var batch in existing.Chunk(500))
                    {
                        var updates = await remote.FetchAsync(batch, flags, token);
                        syncProgress?.Invoke();
                        foreach (var update in updates)
                            if (update.Flags is { } value && merged.TryGetValue(update.UniqueId, out var summary))
                                merged[update.UniqueId] = WithFlags(summary, value, update.Keywords);
                    }
                }

                var newest = live.OrderByDescending(uid => uid.Id).Take(limit ?? int.MaxValue).ToArray();
                if (downloads is not null)
                    await Task.Run(() => downloads.Begin(newest.Take(LocalDatabase.FolderCacheLimit)
                        .Select(uid => MessageIdFor(remote, uid))), token);
                async Task PrepareAsync(IReadOnlyList<MailSummary> batch)
                {
                    if (downloads is { HasPending: true })
                        await Task.Run(() => downloads.PrepareAsync(batch, remote), token);
                }
                if ((publishBatch is not null || downloads is { HasPending: true }) && merged.Count > 0)
                {
                    var existingBatch = SelectSyncMessages(merged, limit);
                    await PrepareAsync(existingBatch);
                    publishBatch?.Invoke(existingBatch);
                }
                var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
                    MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure | MessageSummaryItems.Size,
                    MessageProtocolDetails.HeaderNames);
                var missing = newest
                    .Where(uid => !merged.TryGetValue(uid, out var cached) || cached.Contacts is null || cached.Protocols is null).ToArray();
                var remember = newest.Take(LocalDatabase.FolderCacheLimit).ToHashSet();
                if (missing.Length > 0)
                {
                    summaryProgress?.Invoke(merged.Count);
                    summaryLoadingChanged?.Invoke(true);
                }
                try
                {
                    var batches = missing.Chunk(100);
                    if (publishBatch is not null && prioritizedMessage is { } target)
                    {
                        // A notification may start a new process with no local UID mapping.
                        var priority = missing.FirstOrDefault(uid => MessageIdFor(remote, uid) == target);
                        if (priority.IsValid)
                            batches = missing.Where(uid => uid != priority).Chunk(100).Prepend([priority]);
                    }
                    foreach (var batch in batches)
                    {
                        var fetched = await remote.FetchAsync(batch, request, token);
                        syncProgress?.Invoke();
                        var loaded = new List<MailSummary>();
                        foreach (var item in fetched)
                        {
                            // Servers may include unsolicited flag-only responses in FETCH results.
                            if (item.Envelope is null)
                                continue;
                            var summary = ConvertSummaries(remote, folder, new[] { item },
                                remember.Contains(item.UniqueId) ? 1 : 0)[0];
                            merged[item.UniqueId] = summary;
                            loaded.Add(summary);
                        }
                        state.Validity = remote.UidValidity;
                        state.ModSeq = 0; // A retry must reconcile flags before reusing these summaries.
                        state.Messages = merged; // Gate protects the same dictionary through subsequent batches.
                        await PrepareAsync(loaded);
                        summaryLoadingChanged?.Invoke(true); // Receiving a batch resets the inactivity deadline.
                        summaryProgress?.Invoke(merged.Count);
                        if (publishBatch is not null && loaded.Count > 0)
                            publishBatch(loaded);
                    }
                }
                finally
                {
                    if (missing.Length > 0)
                        summaryLoadingChanged?.Invoke(false);
                }
                token.ThrowIfCancellationRequested();
                state.Validity = remote.UidValidity;
                state.ModSeq = checkpoint;
                state.Messages = merged;
                var result = SelectSyncMessages(merged, limit);
                return result;
            }
            finally
            {
                remote.MessageFlagsChanged -= OnFlags;
                remote.MessagesVanished -= OnVanished;
            }
        }
        finally { state.Gate.Release(); }
    }

    private static MailSummary[] SelectSyncMessages(Dictionary<UniqueId, MailSummary> messages, int? limit) =>
        messages.OrderByDescending(pair => pair.Key.Id).Take(limit ?? int.MaxValue).Select(pair => pair.Value).ToArray();

    internal static void ReconcileSyncMembership(Dictionary<UniqueId, MailSummary> messages,
        IReadOnlySet<UniqueId> live, bool sameValidity)
    {
        if (!sameValidity)
            messages.Clear();
        else
            foreach (var uid in messages.Keys.Where(uid => !live.Contains(uid)).ToArray())
                messages.Remove(uid);
    }

    internal static MailSummary WithFlags(MailSummary summary, MessageFlags flags, IEnumerable<string> keywords) =>
        summary with
        {
            Read = flags.HasFlag(MessageFlags.Seen), Star = flags.HasFlag(MessageFlags.Flagged),
            Replied = flags.HasFlag(MessageFlags.Answered),
            Forwarded = keywords.Contains(ForwardedKeyword, StringComparer.OrdinalIgnoreCase)
        };
}

