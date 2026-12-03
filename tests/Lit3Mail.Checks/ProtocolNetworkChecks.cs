using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Lit3Mail;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

internal static partial class Program
{
    private static async Task CheckProtocolNetwork()
    {
        await CheckSmtpWire(false);
        await CheckSmtpWire(true);
        await CheckSmtpWire(false, idnOnly: true);
        await CheckSmtpWire(false, receiptMode: true);
        await CheckCrossClientImap();
    }

    private static async Task CheckSmtpWire(bool disconnect, bool idnOnly = false, bool receiptMode = false)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var commands = new List<string>(); var data = new List<string>();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(lifetime.Token);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 localhost SMTP test");
            while (await reader.ReadLineAsync(lifetime.Token) is { } line)
            {
                commands.Add(line);
                if (line.StartsWith("EHLO")) await writer.WriteAsync("250-localhost\r\n250-8BITMIME\r\n" +
                    (idnOnly ? "" : "250-SMTPUTF8\r\n") + "250 DSN\r\n");
                else if (line.StartsWith("DATA"))
                {
                    await writer.WriteLineAsync("354 Send message");
                    while (await reader.ReadLineAsync(lifetime.Token) is { } body && body != ".") data.Add(body);
                    if (disconnect) return;
                    await writer.WriteLineAsync("250 Message accepted");
                }
                else if (line.StartsWith("QUIT")) { await writer.WriteLineAsync("221 Bye"); return; }
                else await writer.WriteLineAsync("250 OK");
            }
        });
        using var message = new MimeMessage { MessageId = "wire@example.test", Subject = "Wire test" };
        message.From.Add(MailboxAddress.Parse("sender@example.test"));
        message.To.Add(MailboxAddress.Parse(idnOnly ? "user@例え.テスト" : receiptMode ? "reader@example.test" : "üser@example.test"));
        message.Bcc.Add(MailboxAddress.Parse("hidden@example.test"));
        message.Body = new TextPart("plain") { Text = "Test body" };
        using var smtp = new NotificationSmtpClient(!receiptMode);
        if (!receiptMode) smtp.DeliveryStatusNotificationType = DeliveryStatusNotificationType.HeadersOnly;
        await smtp.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None, lifetime.Token);
        var progress = new ServerMailbox.SubmissionProgress();
        bool uncertain = false;
        try
        {
            var options = MailProtocols.SubmissionFormat(message, smtp.Capabilities, !receiptMode);
            if (receiptMode) await smtp.SendAsync(options, message, new MailboxAddress("", ""), message.To.Mailboxes, lifetime.Token, progress);
            else await smtp.SendAsync(options, message, lifetime.Token, progress);
        }
        catch (Exception error) when (ServerMailbox.IsUncertainSubmission(error, progress.Started || smtp.RecipientAccepted)) { uncertain = true; }
        if (!disconnect) await smtp.DisconnectAsync(true, lifetime.Token);
        await server;
        Check(commands.Count(command => command == "DATA") == 1 && uncertain == disconnect,
            disconnect ? "A disconnect after DATA is classified as delivery uncertain without a second submission" : "SMTP submits once and recognizes a positive delivery acknowledgement");
        string mail = commands.Single(command => command.StartsWith("MAIL FROM"));
        if (receiptMode)
            Check(mail.StartsWith("MAIL FROM:<>") && !mail.Contains("ENVID="),
                "Read receipts submit with an empty reverse path and do not request more delivery notifications");
        else
        {
            Check(mail.Contains("SMTPUTF8") != idnOnly && mail.Contains("ENVID=") && mail.Contains("RET=HDRS") &&
                commands.Where(command => command.StartsWith("RCPT TO")).All(command => command.Contains("NOTIFY=SUCCESS,FAILURE,DELAY")),
                "SMTPUTF8 and RFC 3461 envelope parameters are emitted according to server capabilities");
            if (idnOnly) Check(commands.Any(command => command.StartsWith("RCPT TO:<user@xn--")),
                "IDNA domain addresses are sent as ASCII without requiring SMTPUTF8");
        }
        Check(data.All(line => !line.StartsWith("Bcc:", StringComparison.OrdinalIgnoreCase)), "The transmitted MIME body excludes Bcc recipients");
    }

    private static async Task CheckCrossClientImap()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel needs a temporary imported key; this is never added to a trust store.
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.DefaultKeySet);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var commands = new List<string>();
        var server = Task.Run(async () =>
        {
            for (int pass = 0; pass < 3; pass++)
            {
                using var socket = await listener.AcceptTcpClientAsync(lifetime.Token);
                await using var stream = new SslStream(socket.GetStream(), false);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, lifetime.Token);
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("* OK [CAPABILITY IMAP4rev1] Test IMAP");
                while (await reader.ReadLineAsync(lifetime.Token) is { } line)
                {
                    commands.Add(line);
                    int space = line.IndexOf(' '); string tag = line[..space]; string command = line[(space + 1)..];
                    if (command.StartsWith("CAPABILITY")) await writer.WriteLineAsync("* CAPABILITY IMAP4rev1");
                    else if (command.StartsWith("LOGIN")) { }
                    else if (command.StartsWith("EXAMINE") || command.StartsWith("SELECT"))
                    {
                        await writer.WriteLineAsync("* FLAGS (\\Seen \\Flagged \\Answered \\Draft)");
                        await writer.WriteLineAsync($"* {(pass == 0 ? 2 : 1)} EXISTS");
                        await writer.WriteLineAsync($"* OK [UIDVALIDITY {(pass == 2 ? 2 : 1)}] Validity");
                        await writer.WriteLineAsync($"* OK [UIDNEXT {(pass == 0 ? 3 : 2)}] Next");
                        await writer.WriteLineAsync(tag + " OK [READ-ONLY] Examined");
                        continue;
                    }
                    else if (command.StartsWith("UID SEARCH")) await writer.WriteLineAsync(pass == 0 ? "* SEARCH 1 2" : "* SEARCH 1");
                    else if (command.StartsWith("UID FETCH"))
                    {
                        bool full = command.Contains("ENVELOPE");
                        int count = pass == 0 ? 2 : 1;
                        for (int uid = 1; uid <= count; uid++)
                        {
                            string flags = pass == 1 ? "\\Seen \\Flagged \\Answered $Forwarded" : "";
                            if (!full) await writer.WriteLineAsync($"* {uid} FETCH (UID {uid} FLAGS ({flags}))");
                            else
                            {
                                string title = pass == 2 ? "Replacement mailbox" : "Message " + uid;
                                string headers = "Message-ID: <" + uid + "@example.test>\r\n\r\n";
                                string envelope = $"(\"Thu, 03 Dec 2026 08:00:00 +0800\" \"{title}\" ((NIL NIL \"sender\" \"example.test\")) NIL NIL ((NIL NIL \"reader\" \"example.test\")) NIL NIL NIL \"<{uid}@example.test>\")";
                                await writer.WriteAsync($"* {uid} FETCH (UID {uid} FLAGS ({flags}) INTERNALDATE \"03-Dec-2026 08:00:00 +0800\" ENVELOPE {envelope} BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" 5 1) BODY[HEADER.FIELDS (MESSAGE-ID)] {{{headers.Length}}}\r\n{headers})\r\n");
                            }
                        }
                    }
                    else if (command.StartsWith("LOGOUT")) { await writer.WriteLineAsync("* BYE Closing"); await writer.WriteLineAsync(tag + " OK Logout"); break; }
                    else if (command.StartsWith("LIST")) await writer.WriteLineAsync("* LIST () \"/\" \"INBOX\"");
                    else if (command.StartsWith("CLOSE")) { }
                    else throw new Exception("Unexpected IMAP command: " + command);
                    await writer.WriteLineAsync(tag + " OK Done");
                }
            }
        });
        _ = server.ContinueWith(task => Console.Error.WriteLine(task.Exception), TaskContinuationOptions.OnlyOnFaulted);
        ImapClient Client() => new() { ServerCertificateValidationCallback = (_, cert, _, _) => cert?.GetCertHashString() == certificate.GetCertHashString() };
        var endpoint = new MailEndpoint("127.0.0.1", port, "test", "test", false);
        var mailbox = new ServerMailbox(endpoint, endpoint, Client);
        var first = await mailbox.ListAsync("Inbox", "", lifetime.Token);
        Check(first.Count == 2 && first.All(message => !message.Read), "IMAP initially lists both unread messages");
        var second = await mailbox.ListAsync("Inbox", "", lifetime.Token);
        Check(second.Count == 1 && second[0].Id == first.Single(message => message.Subject == "Message 1").Id &&
            second[0].Read && second[0].Star && second[0].Replied && second[0].Forwarded,
            "Changes from another IMAP client reconcile flags and remove a remotely deleted or moved message");
        var third = await mailbox.ListAsync("Inbox", "", lifetime.Token);
        Check(third.Count == 1 && third[0].Id != second[0].Id && third[0].Subject == "Replacement mailbox" && !third[0].Read,
            "A changed UIDVALIDITY invalidates old message identities rather than attaching old flags to new mail");
        await server;
        Check(commands.Where(command => command.Contains("HEADER.FIELDS")).All(command => command.Contains("BODY.PEEK[")),
            "Fetching protocol headers does not mark messages as read");
    }
}
