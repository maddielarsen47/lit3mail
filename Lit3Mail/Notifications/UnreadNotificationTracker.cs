namespace Lit3Mail;

internal sealed class UnreadNotificationTracker
{
    private readonly HashSet<(Guid Account, string Connection, string Folder, Guid Message)> unread = [];
    private readonly HashSet<(Guid Account, string Connection, string Folder, Guid Message)> read = [];

    internal bool Record(Guid account, string connection, string folder, IEnumerable<Guid> messages)
    {
        foreach (Guid message in messages)
        {
            var key = (account, connection, folder, message);
            if (!read.Contains(key))
                unread.Add(key);
        }
        return HasUnread(account, connection);
    }

    internal void MarkRead(Guid account, string connection, string folder, Guid message)
    {
        var key = (account, connection, folder, message);
        unread.Remove(key);
        read.Add(key); // An in-flight reminder check must not restore a message just marked read.
    }

    internal bool HasUnread(Guid account, string connection) =>
        unread.Any(item => item.Account == account && item.Connection == connection);

    internal bool IsRead(Guid account, string connection, string folder, Guid message) =>
        read.Contains((account, connection, folder, message));

    internal IReadOnlyDictionary<string, IReadOnlySet<Guid>> Snapshot(Guid account, string connection) => unread
        .Where(item => item.Account == account && item.Connection == connection).GroupBy(item => item.Folder)
        .ToDictionary(group => group.Key, group => (IReadOnlySet<Guid>)group.Select(item => item.Message).ToHashSet());

    internal void Reconcile(Guid account, string connection, string folder,
        IReadOnlySet<Guid> checkedIds, IReadOnlySet<Guid> stillUnread)
    {
        foreach (Guid id in checkedIds.Where(id => !stillUnread.Contains(id)))
            MarkRead(account, connection, folder, id);
    }

    internal void Clear() { unread.Clear(); read.Clear(); }
}
