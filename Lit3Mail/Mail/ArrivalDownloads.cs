namespace Lit3Mail;

// One plan per unfiltered folder load. IMAP UIDs are ordered by arrival,
// unlike Date headers which may be old, missing or in a different time zone.
internal sealed class ArrivalDownloads(LocalDatabase store, Guid account, string folder, string key,
    ServerMailbox mailbox, CancellationToken token, IReadOnlySet<Guid>? required = null, Action? progress = null)
{
    private HashSet<Guid>? pending;
    internal bool HasPending => pending is { Count: > 0 };

    internal static HashSet<Guid> SelectArrivals(IEnumerable<Guid> newestFirst, IReadOnlySet<Guid>? previous,
        IReadOnlySet<Guid>? required)
    {
        // On first connection there is no arrival boundary. Warm the first
        // batch and leave historical backfill to the background cache.
        var recent = newestFirst.Take(LocalDatabase.FolderCacheLimit);
        var ids = (previous is null ? recent.Take(6) : recent.TakeWhile(id => !previous.Contains(id))).ToHashSet();
        if (required is not null)
            ids.UnionWith(required);
        return ids;
    }

    internal void Begin(IEnumerable<Guid> newestFirst)
    {
        pending = SelectArrivals(newestFirst, store.CachedFolderIds(account, folder, key), required);
    }

    internal async Task PrepareAsync(IReadOnlyList<MailSummary> batch, MailKit.IMailFolder opened)
    {
        if (pending is not { Count: > 0 }) return;
        var ids = batch.Where(mail => pending.Contains(mail.Id)).Select(mail => mail.Id).ToArray();
        if (ids.Length == 0) return;

        await mailbox.ArrivalGate.WaitAsync(token);
        try
        {
            var cached = store.GetCachedMessageBodies(account, folder, key);
            var missing = ids.Where(id => !cached.Contains(id)).ToArray();
            var remaining = missing.ToHashSet();
            var bodies = new List<(Guid Id, MailContent Content)>();
            void Flush()
            {
                token.ThrowIfCancellationRequested();
                if (bodies.Count == 0) return;
                store.SaveMessageBodies(account, folder, key, bodies, onlyIfMissing: false, completePreview: true);
                bodies.Clear();
                progress?.Invoke();
            }
            await foreach (var body in mailbox.PrefetchContentsAsync(missing, token, includeOversized: true, opened: opened))
            {
                progress?.Invoke();
                remaining.Remove(body.Id);
                // Oversized messages retain the normal Save Original action.
                if (body.Content.PreviewTooLarge) continue;
                bodies.Add(body);
                if (bodies.Count == 6 || body.Content.InlineImages is { Count: > 0 })
                    Flush();
            }
            Flush();
            if (remaining.Count > 0)
                throw new IOException("An arrival disappeared during download. Refresh the folder to reconcile it.");
            pending.ExceptWith(ids);
        }
        finally { mailbox.ArrivalGate.Release(); }
    }
}
