namespace Lit3Mail;

public partial class MailForm
{
    private sealed record CacheWork(MailAccount Account, ServerMailbox Mailbox, string Folder,
        string ConnectionKey, IReadOnlyList<MailSummary>? Summaries, bool ListOnly = false,
        IReadOnlySet<Guid>? Arrivals = null);

    private readonly LinkedList<CacheWork> cacheQueue = new();
    private readonly HashSet<ServerMailbox> scheduledMailboxes = [];
    private CacheWork? activeCacheWork;
    private CancellationTokenSource? activeCacheCancellation;
    private bool processingCache;
    private readonly HashSet<(ServerMailbox Mailbox, string Folder)> listRefreshRetries = [];
    private readonly Dictionary<(ServerMailbox Mailbox, string Folder), FolderCount> pendingFolderCounts = [];

    private bool NeedsFolderListRetry(MailAccount account, string folder) =>
        account.Mailbox is ServerMailbox mailbox && listRefreshRetries.Contains((mailbox, folder));

    // STATUS is a hint. Keep the published count until the matching list
    // and its new previews have committed to the cache.
    private FolderCount StageFolderCount(MailAccount account, string folder, FolderCount reported)
    {
        if (account.Mailbox is not ServerMailbox mailbox || database is null || !reported.HasCounts)
            return reported;
        var previous = account.Counts.GetValueOrDefault(folder);
        if (previous == reported)
        {
            pendingFolderCounts.Remove((mailbox, folder));
            return reported;
        }
        if (pendingFolderCounts.GetValueOrDefault((mailbox, folder)) != reported)
            pendingFolderCounts[(mailbox, folder)] = reported;
        return previous is null ? new(0, 0, reported.LabelName, false) : previous with { LabelName = reported.LabelName };
    }

    private void PublishReadyCount(CacheWork work, IReadOnlyList<MailSummary> summaries, FolderCount? expected)
    {
        var key = (work.Mailbox, work.Folder);
        if (!pendingFolderCounts.TryGetValue(key, out var reported)) return;
        if (!ReferenceEquals(expected, reported))
        {
            // A second STATUS arrived during this load. Its messages may not
            // be in this snapshot, even if the folder is at the cache limit.
            cacheQueue.AddFirst(work with { Summaries = null });
            return;
        }
        pendingFolderCounts.Remove(key);
        var entry = new FolderEntry(work.Account, work.Folder);
        if (SelectedFolder == entry && string.IsNullOrWhiteSpace(search.Text))
        {
            var rows = summaries.AsEnumerable();
            if (summaries.Count == LocalDatabase.FolderCacheLimit)
                rows = rows.Concat(messages.Rows.Cast<DataGridViewRow>().Select(row => (MailSummary)row.Tag!))
                    .DistinctBy(mail => mail.Id);
            RenderFolder(rows.ToArray(), SelectedMessage);
        }
        bool complete = summaries.Count < LocalDatabase.FolderCacheLimit;
        int total = complete ? summaries.Count : reported.Total;
        int unread = complete ? summaries.Count(mail => !mail.Read) + PendingUnreadDelta(work.Account, work.Folder) : reported.Unread;
        SetFolderCount(work.Account, work.Folder, unread, total, listIsCurrent: true);
        _ = SavePublishedCountsAsync(work.Account);
    }

    private void QueueFolderListRefresh(MailAccount account, string folder)
    {
        if (backgroundShutdown || database is null || IsDisposed || account.Mailbox is not ServerMailbox mailbox)
            return;
        if (activeCacheWork is { ListOnly: true } active && active.Mailbox == mailbox && active.Folder == folder &&
            activeCacheCancellation?.IsCancellationRequested == false)
            return;
        var node = FindQueuedCacheWork(mailbox, folder, listOnly: true);
        if (node is not null)
            cacheQueue.Remove(node);
        cacheQueue.AddFirst(new CacheWork(account, mailbox, folder, account.ConnectionKey(), null, ListOnly: true));
        // Pause long body downloads once; header requests themselves run to completion.
        if (activeCacheWork is { ListOnly: false } && activeCacheCancellation?.IsCancellationRequested != true)
            PauseBackgroundCacheForFolderLoad();
        ResumeBackgroundCache();
    }

    private void QueueArrivalCache(MailAccount account, string folder, IReadOnlySet<Guid> arrivals)
    {
        if (backgroundShutdown || database is null || IsDisposed || account.Mailbox is not ServerMailbox)
            return;
        // New arrivals should not wait for the older folder currently being downloaded.
        PauseBackgroundCacheForFolderLoad();
        QueueBackgroundCache(new FolderEntry(account, folder), arrivals: arrivals);
    }

    private void PauseBackgroundCacheForFolderLoad()
    {
        if (activeCacheWork is not { } work)
            return;

        // Resume from saved data after the interactive load; supplied summaries may be stale by then.
        if (FindQueuedCacheWork(work.Mailbox, work.Folder, work.ListOnly) is null)
            cacheQueue.AddFirst(work with { Summaries = null });
        activeCacheCancellation?.Cancel();
    }

    private void ResumeBackgroundCache(CacheWork? readyInbox = null)
    {
        if (!backgroundShutdown && database is not null && !IsDisposed && (folderLoad is null || readyInbox is not null) && !preparingMailReminders && !recoveringFromSleep && !updatingMessageFolders &&
            cacheQueue.Count > 0 && !processingCache)
            _ = ProcessCacheQueueAsync(database, readyInbox);
    }

    private void QueueBackgroundCache(FolderEntry? current = null, IReadOnlyList<MailSummary>? summaries = null,
        IReadOnlySet<Guid>? arrivals = null)
    {
        if (backgroundShutdown || database is null || IsDisposed)
            return;

        CacheWork? readyInbox = null;
        if (current is { Account.Mailbox: ServerMailbox mailbox, Folder: { } folder })
        {
            var node = FindQueuedCacheWork(mailbox, folder);
            if (node?.Value.Arrivals is { } previous)
                arrivals = arrivals is null ? previous : previous.Concat(arrivals).ToHashSet();
            if (node is not null)
                cacheQueue.Remove(node);
            var work = new CacheWork(current.Account, mailbox, folder, current.Account.ConnectionKey(), summaries, Arrivals: arrivals);
            cacheQueue.AddFirst(work);
            // Once inbox headers are published we can warm bodies while counts and the first preview load.
            if (folder == "Inbox" && summaries is not null)
                readyInbox = work;
        }

        foreach (var account in accounts)
        {
            if (account.Mailbox is not ServerMailbox server || !scheduledMailboxes.Add(server))
                continue;
            string key = account.ConnectionKey();
            foreach (string name in DefaultFolders)
            {
                if (FindQueuedCacheWork(server, name) is null)
                    cacheQueue.AddLast(new CacheWork(account, server, name, key, null));
            }
        }

        ResumeBackgroundCache(readyInbox);
    }

    private LinkedListNode<CacheWork>? FindQueuedCacheWork(ServerMailbox mailbox, string folder, bool listOnly = false)
    {
        for (var node = cacheQueue.First; node is not null; node = node.Next)
        {
            if (ReferenceEquals(node.Value.Mailbox, mailbox) && node.Value.Folder == folder && node.Value.ListOnly == listOnly)
                return node;
        }
        return null;
    }

    private void QueueInboxRefresh(MailAccount? refreshingInbox)
    {
        if (backgroundShutdown || database is null || IsDisposed)
            return;
        foreach (var account in accounts)
        {
            if (account == refreshingInbox || account.Mailbox is not ServerMailbox mailbox)
                continue;
            var queued = FindQueuedCacheWork(mailbox, "Inbox");
            if (queued is not null)
                cacheQueue.Remove(queued);
            cacheQueue.AddFirst(new CacheWork(account, mailbox, "Inbox", account.ConnectionKey(), null, Arrivals: queued?.Value.Arrivals));
        }
        ResumeBackgroundCache();
    }

    private async Task ProcessCacheQueueAsync(LocalDatabase database, CacheWork? readyInbox)
    {
        processingCache = true;
        try
        {
            // Let startup and the first interactive preview finish before downloading more mail.
            if (cacheQueue.First?.Value is not { Folder: "Inbox" } && cacheQueue.First?.Value.Arrivals is null)
                await Task.Delay(750, mailboxLifetime.Token);
            while (cacheQueue.First is not null && !IsDisposed && !preparingMailReminders && !recoveringFromSleep && !updatingMessageFolders)
            {
                var node = cacheQueue.First!;
                if (folderLoad is not null && !ReferenceEquals(node.Value, readyInbox))
                    break;
                if (folderLoad is null)
                {
                    for (var candidate = cacheQueue.First; candidate is not null; candidate = candidate.Next)
                        if (candidate.Value.Arrivals is { Count: > 0 }) { node = candidate; break; }
                    // Header lists should not wait for a folder's body-prefetch backlog.
                    for (var candidate = cacheQueue.First; candidate is not null; candidate = candidate.Next)
                        if (candidate.Value.ListOnly) { node = candidate; break; }
                }
                readyInbox = null;
                var work = node.Value;
                cacheQueue.Remove(node);
                if (!accounts.Contains(work.Account) || !ReferenceEquals(work.Account.Mailbox, work.Mailbox))
                    continue;

                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
                activeCacheWork = work;
                activeCacheCancellation = cancellation;
                try
                {
                    if (work.Summaries is null)
                    {
                        var flags = flagUpdates.Where(pair => ReferenceEquals(pair.Key.Mailbox, work.Mailbox))
                            .Select(pair => pair.Value.Save).ToArray();
                        try { await Task.WhenAll(flags).WaitAsync(cancellation.Token); }
                        catch (Exception) when (!cancellation.IsCancellationRequested) { }
                    }
                    cancellation.Token.ThrowIfCancellationRequested();
                    var expected = pendingFolderCounts.GetValueOrDefault((work.Mailbox, work.Folder));
                    var summaries = await Task.Run(() => CacheFolderAsync(database, work, cancellation.Token), cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (!accounts.Contains(work.Account) || !ReferenceEquals(work.Account.Mailbox, work.Mailbox))
                        continue;
                    if (work.ListOnly)
                    {
                        listRefreshRetries.Remove((work.Mailbox, work.Folder));
                        PublishReadyCount(work, summaries, expected);
                        var bodyWork = FindQueuedCacheWork(work.Mailbox, work.Folder);
                        if (bodyWork is not null)
                            bodyWork.Value = bodyWork.Value with { Summaries = summaries };
                        else if (work.Folder == "Inbox")
                            cacheQueue.AddFirst(work with { ListOnly = false, Summaries = summaries });
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (work.ListOnly)
                        listRefreshRetries.Add((work.Mailbox, work.Folder));
                    System.Diagnostics.Debug.WriteLine($"Background mail cache failed ({error.GetType().Name}).");
                }
                finally
                {
                    activeCacheWork = null;
                    activeCacheCancellation = null;
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            processingCache = false;
        }
    }

    private static async Task<IReadOnlyList<MailSummary>> CacheFolderAsync(LocalDatabase database, CacheWork work, CancellationToken token)
    {
        Guid account = work.Account.Id;
        var summaries = work.Summaries;
        if (summaries is null)
        {
            string? revision = database.GetFolderCacheRevision(account, work.Folder);
            summaries = await work.Mailbox.ListAsync(work.Folder, "", token, null, LocalDatabase.FolderCacheLimit,
                downloads: new ArrivalDownloads(database, account, work.Folder, work.ConnectionKey, work.Mailbox, token, work.Arrivals));
            token.ThrowIfCancellationRequested();
            bool saved = database.SaveFolderCache(account, work.Folder, work.ConnectionKey, summaries,
                onlyIfUnchanged: true, expectedRevision: revision);
            if (!saved && work.ListOnly)
                throw new InvalidOperationException("The folder cache changed while its list was being refreshed. Retry on the next count poll.");
        }

        if (work.ListOnly)
            return summaries;
        var cachedBodies = database.GetCachedMessageBodies(account, work.Folder, work.ConnectionKey);

        var recent = summaries.OrderByDescending(mail => mail.Date).Take(LocalDatabase.FolderCacheLimit).ToArray();
        token.ThrowIfCancellationRequested();
        database.SaveKnownAddresses(account, work.ConnectionKey,
            recent.SelectMany(mail => new[] { mail.FromAddress, mail.ToAddresses, mail.CcAddresses, mail.ReplyToAddress }),
            source: "Email header (unverified)");

        var missing = PrioritizePreviews(recent, cachedBodies, work.Arrivals, work.Folder == "Inbox");
        var dates = recent.ToDictionary(mail => mail.Id, mail => mail.Date);

        var batch = new List<(Guid Id, MailContent Content)>(8);
        void Flush()
        {
            if (batch.Count == 0) return;
            database.SaveMessageBodies(account, work.Folder, work.ConnectionKey, batch,
                onlyIfMissing: true, completePreview: true, messageDates: dates);
            batch.Clear();
        }
        int immediate = work.Folder == "Inbox" ? 6 : 0;
        await foreach (var body in work.Mailbox.PrefetchContentsAsync(missing, token))
        {
            token.ThrowIfCancellationRequested();
            batch.Add(body);
            if (immediate-- > 0 || work.Arrivals?.Contains(body.Id) == true || batch.Count == 8 ||
                body.Content.InlineImages is { Count: > 0 } || body.Content.Body.Length + (body.Content.Html?.Length ?? 0) > 256 * 1024)
                Flush();
        }
        Flush();
        return summaries;
    }

    internal static Guid[] PrioritizePreviews(IReadOnlyList<MailSummary> newestFirst, IReadOnlySet<Guid> cached,
        IReadOnlySet<Guid>? arrivals, bool inbox) =>
        newestFirst.Where(mail => !cached.Contains(mail.Id))
            .OrderByDescending(mail => arrivals?.Contains(mail.Id) == true)
            .ThenByDescending(mail => inbox && !mail.Read)
            .Select(mail => mail.Id).ToArray();

    private void CancelBackgroundCache(MailAccount account)
    {
        foreach (var key in pendingFolderCounts.Keys.Where(key => key.Mailbox == account.Mailbox).ToArray())
            pendingFolderCounts.Remove(key);
        listRefreshRetries.RemoveWhere(item => ReferenceEquals(item.Mailbox, account.Mailbox));
        if (account.Mailbox is ServerMailbox mailbox)
            scheduledMailboxes.Remove(mailbox);
        for (var node = cacheQueue.First; node is not null;)
        {
            var next = node.Next;
            if (ReferenceEquals(node.Value.Account, account))
                cacheQueue.Remove(node);
            node = next;
        }

        if (ReferenceEquals(activeCacheWork?.Account, account))
            activeCacheCancellation?.Cancel();
    }
}



