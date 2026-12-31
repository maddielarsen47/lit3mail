using MailKit;
using MailKit.Net.Imap;

namespace Lit3Mail;

internal sealed partial class ServerMailbox
{
    // IDLE owns a separate read-only connection. Sync and preview requests
    // never issue commands on a connection that is still waiting for DONE.
    internal async Task WatchInboxAsync(Action connected, Action changed, CancellationToken token)
    {
        using var client = CreateImapClient();
        await ConnectAsync(client, incoming, token);
        if (!client.Capabilities.HasFlag(ImapCapabilities.Idle))
            return;
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, token);
        connected();
        inbox.CountChanged += (_, _) => changed();
        while (!token.IsCancellationRequested)
        {
            using var done = new CancellationTokenSource(TimeSpan.FromMinutes(9));
            using var abort = new CancellationTokenSource();
            using var stop = token.Register(() =>
            {
                done.Cancel();
                abort.CancelAfter(TimeSpan.FromSeconds(5));
            });
            using var watchdog = done.Token.Register(() => abort.CancelAfter(TimeSpan.FromSeconds(10)));
            await client.IdleAsync(done.Token, abort.Token);
            if (!done.IsCancellationRequested)
                throw new IOException("The IMAP server ended IDLE early.");
        }
    }
}
