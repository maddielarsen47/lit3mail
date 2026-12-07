using MailKit;
using MailKit.Net.Smtp;

namespace Lit3Mail;

internal sealed record ConnectionTestResult(string Protocol, bool Success, string Stage, string Description);

internal sealed partial class ServerMailbox
{
    internal async Task<IReadOnlyList<ConnectionTestResult>> TestConnectionsAsync(
        CancellationToken token, Action<string>? progress = null)
    {
        var results = new List<ConnectionTestResult>();
        using var imap = CreateImapClient();
        await Test("IMAP", imap, incoming);
        using var smtp = new SmtpClient();
        await Test("SMTP", smtp, outgoing);
        return results;

        async Task Test(string protocol, MailService client, MailEndpoint endpoint)
        {
            string stage = "Connecting / TLS";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                await ConnectAsync(client, endpoint, timeout.Token, progress: value =>
                {
                    stage = value;
                    progress?.Invoke(protocol + ": " + value);
                });
                results.Add(new(protocol, true, "Authentication", "Connected securely and signed in successfully."));
            }
            catch (Exception error)
            {
                // Never include server responses or exception messages in support reports.
                string description = error switch
                {
                    OperationCanceledException when token.IsCancellationRequested => "Canceled.",
                    OperationCanceledException or TimeoutException => "Timed out after 30 seconds.",
                    MailKit.Security.AuthenticationException => "Sign-in rejected. Check the username and password or app password.",
                    MailKit.Security.SslHandshakeException => "TLS failed. Check the hostname, port, security setting and certificate.",
                    System.Net.Sockets.SocketException => "Could not reach the server. Check DNS, network access and port.",
                    _ => "Connection failed (" + error.GetType().Name + ")."
                };
                results.Add(new(protocol, false, stage, description));
            }
        }
    }
}
