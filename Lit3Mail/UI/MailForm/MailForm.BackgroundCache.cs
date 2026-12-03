namespace Lit3Mail;

public partial class MailForm
{
    private sealed record CacheWork(MailAccount Account, ServerMailbox Mailbox, string Folder,
        string ConnectionKey, IReadOnlyList<MailSummary>? Summaries, bool ListOnly = false);

    private readonly LinkedList<CacheWork> cacheQueue = new();
    private readonly HashSet<ServerMailbox> scheduledMailboxes = [];
    private CacheWork? activeCacheWork;
    private CancellationTokenSource? activeCacheCancellation;
    private bool processingCache;
    private readonly HashSet<(ServerMailbox Mailbox, string Folder)> listRefreshRetries = [];

    private bool NeedsFolderListRetry(MailAccount account, string folder) =>
        account.Mailbox is ServerMailbox mailbox && listRefreshRetries.Contains((mailbox, folder));

    private void QueueFolderListRefresh(MailAccount account, string folder)
    {
        if (backgroundShutdown || database is null || IsDisposed || account.Mailbox is not ServerMailbox mailbox)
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

    private void QueueArrivalCache(MailAccount account, string folder = "Inbox")
    {
        if (backgroundShutdown || database is null || IsDisposed || account.Mailbox is not ServerMailbox)
            return;
        // New arrivals should not wait for the older folder currently being downloaded.
        PauseBackgroundCacheForFolderLoad();
        QueueBackgroundCache(new FolderEntry(account, folder));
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

    private void ResumeBackgroundCache()
    {
        if (!backgroundShutdown && database is not null && !IsDisposed && folderLoad is null && !preparingMailReminders && !recoveringFromSleep && !updatingMessageFolders &&
            cacheQueue.Count > 0 && !processingCache)
            _ = ProcessCacheQueueAsync(database);
    }

    private void QueueBackgroundCache(FolderEntry? current = null, IReadOnlyList<MailSummary>? summaries = null)
    {
        if (backgroundShutdown || database is null || IsDisposed)
            return;

        if (current is { Account.Mailbox: ServerMailbox mailbox, Folder: { } folder })
        {
            var node = FindQueuedCacheWork(mailbox, folder);
            if (node is not null)
                cacheQueue.Remove(node);
            cacheQueue.AddFirst(new CacheWork(current.Account, mailbox, folder, current.Account.ConnectionKey(), summaries));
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

        ResumeBackgroundCache();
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
            cacheQueue.AddFirst(new CacheWork(account, mailbox, "Inbox", account.ConnectionKey(), null));
        }
        ResumeBackgroundCache();
    }

    private async Task ProcessCacheQueueAsync(LocalDatabase database)
    {
        processingCache = true;
        try
        {
            // Let startup and the first interactive preview finish before downloading more mail.
            await Task.Delay(750, mailboxLifetime.Token);
            while (cacheQueue.First is not null && !IsDisposed && folderLoad is null && !preparingMailReminders && !recoveringFromSleep && !updatingMessageFolders)
            {
                var node = cacheQueue.First!;
                // Header lists should not wait for a folder's body-prefetch backlog.
                for (var candidate = cacheQueue.First; candidate is not null; candidate = candidate.Next)
                    if (candidate.Value.ListOnly) { node = candidate; break; }
                var work = node.Value;
                cacheQueue.Remove(node);
                if (!accounts.Contains(work.Account) || !ReferenceEquals(work.Account.Mailbox, work.Mailbox))
                    continue;

                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
                activeCacheWork = work;
                activeCacheCancellation = cancellation;
                try
                {
                    var flags = flagUpdates.Where(pair => ReferenceEquals(pair.Key.Mailbox, work.Mailbox))
                        .Select(pair => pair.Value.Save).ToArray();
                    try { await Task.WhenAll(flags).WaitAsync(cancellation.Token); }
                    catch (Exception) when (!cancellation.IsCancellationRequested) { }
                    cancellation.Token.ThrowIfCancellationRequested();
                    var summaries = await Task.Run(() => CacheFolderAsync(database, work, cancellation.Token), cancellation.Token);
                    if (work.ListOnly)
                    {
                        listRefreshRetries.Remove((work.Mailbox, work.Folder));
                        var bodyWork = FindQueuedCacheWork(work.Mailbox, work.Folder);
                        if (bodyWork is not null)
                            bodyWork.Value = bodyWork.Value with { Summaries = summaries };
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
            summaries = await work.Mailbox.ListAsync(work.Folder, "", token, null, LocalDatabase.FolderCacheLimit);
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

        var missing = recent
            .Where(mail => !cachedBodies.Contains(mail.Id))
            .Select(mail => mail.Id).ToArray();
        var dates = recent.ToDictionary(mail => mail.Id, mail => mail.Date);

        await foreach (var body in work.Mailbox.PrefetchContentsAsync(missing, token))
        {
            token.ThrowIfCancellationRequested();
            // Persist each complete preview immediately, including embedded images and attachment metadata.
            database.SaveMessageBodies(account, work.Folder, work.ConnectionKey, [body],
                onlyIfMissing: true, completePreview: true,
                // Filling an older backlog must not evict the newly arrived mail downloaded first.
                cachePriority: new DateTimeOffset(dates[body.Id].ToUniversalTime()));
        }
        return summaries;
    }

    private void CancelBackgroundCache(MailAccount account)
    {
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



