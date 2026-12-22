using System.Collections;
using System.Net;
using System.Net.Sockets;
using Lit3Mail;

internal static partial class Program
{
    private static void CheckDiagnostics(string folder)
    {
        const string original = "Thanks\r\n[cid:first] and [CID: second]\r\n[other] cid:untouched";
        Check(MailPreviewText.Format(original) ==
            "Thanks\r\n[Image unavailable in text preview] and [Image unavailable in text preview]\r\n[other] cid:untouched" &&
            original.Contains("[cid:first]"),
            "Plain-text previews replace bracketed CID placeholders while preserving other text and source content");
        Check(MailPreviewText.Format("[cid:unfinished\r\nnext line]") == "[cid:unfinished\r\nnext line]",
            "CID preview replacement does not consume unrelated lines");
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "support.db"));
        store.LoadAccounts();
        var identityId = Guid.NewGuid();
        var settings = new AccountSettings(identityId, "Local label", "reader@example.test", "", "Example Co", "",
            "imap.example.test", 993, "reader", false, "smtp.example.test", 465, "reader", false,
            true, 0, "Local profile", true, true, true, true, false, SenderName: "Public sender");
        store.SaveAccounts([settings], []);
        Check(store.LoadAccounts().Single(item => item.Id == identityId).SenderName == "Public sender",
            "Sender Name persists independently of local account and profile labels");
        store.SaveAccounts([settings with { SenderName = "Changed sender" }], []);
        Check(store.LoadAccounts().Single(item => item.Id == identityId).SenderName == "Changed sender", "Sender Name updates persist");
        store.SaveAccounts([], [identityId]);
        using var form = new MailForm(store);
        var pages = (Panel)typeof(MailForm).GetField("accountPages", Instance)!.GetValue(form)!;
        var labels = pages.Controls.OfType<Panel>().SelectMany(page => page.Controls.OfType<TableLayoutPanel>())
            .SelectMany(table => table.Controls.OfType<Label>());
        long fileBytes = new FileInfo(Path.Combine(folder, "support.db")).Length;
        Check(labels.Any(label => label.Text == $"support.db ({fileBytes / 1024d:N1} KiB)"),
            "General settings show the active database filename and size");
        var type = typeof(MailForm).GetNestedType("MailAccount", System.Reflection.BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(type, ["PRIVATE ACCOUNT", "private@example.test", null])!;
        void Set(string name, object value) => type.GetProperty(name)!.SetValue(account, value);
        var folderType = typeof(MailForm).GetNestedType("FolderEntry", System.Reflection.BindingFlags.NonPublic)!;
        bool OffersNotSpam(string folderName) => (bool)typeof(MailForm)
            .GetMethod("CanMarkNotSpam", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [Activator.CreateInstance(folderType, [account, folderName])])!;
        Set("Mailbox", new ServerMailbox(new("imap.gmail.com", 993, "", "", false), new("smtp.gmail.com", 465, "", "", false)));
        Check(OffersNotSpam("gmail-label:[Gmail]/Spam") && !OffersNotSpam("Inbox") && !OffersNotSpam("Sent"),
            "Not spam is offered for Gmail Spam and hidden in Inbox and Sent");
        Set("Mailbox", new ServerMailbox(new("imap.example.test", 993, "", "", false), new("smtp.example.test", 465, "", "", false)));
        Check(!OffersNotSpam("Spam"), "Gmail Not spam is not offered for other providers");
        Set("IncomingHost", "imap.example.test"); Set("OutgoingHost", "smtp.example.test");
        Set("Signature", "PRIVATE MESSAGE CONTENT");
        Set("IncomingUser", "PRIVATE USER");
        Set("SignIn", new SavedSignIn("key", "PRIVATE PASSWORD", "PRIVATE SMTP PASSWORD"));
        Set("ConnectionTests", new[] { new ConnectionTestResult("IMAP", false, "Authentication", "Sign-in rejected.") });
        Set("ConnectionTestKey", "old-settings");
        ((IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!).Add(account);
        var report = (string)typeof(MailForm).GetMethod("BuildDiagnostics", Instance)!.Invoke(form, [null])!;
        Check(!report.Contains("PRIVATE") && !report.Contains("private@example.test"),
            "Diagnostics exclude account names, addresses, usernames, passwords and signature content");
        Check(report.Contains("imap.example.test:993") && report.Contains("smtp.example.test:465") &&
            report.Contains("Settings have changed") && report.Contains("Sign-in rejected."),
            "Diagnostics include server configuration and test failures and flag stale results");
        Set("IncomingHost", "https://user:secret@example.test");
        report = (string)typeof(MailForm).GetMethod("BuildDiagnostics", Instance)!.Invoke(form, [account])!;
        Check(!report.Contains("secret") && report.Contains("[invalid hostname]"),
            "Malformed host settings cannot leak URL credentials into diagnostics");
    }

    private static async Task CheckConnectionDiagnostics()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var mailbox = new ServerMailbox(new("127.0.0.1", port, "private-user", "private-password", false),
            new("127.0.0.1", port, "private-user", "private-password", false));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var progress = new List<string>();
        var results = await mailbox.TestConnectionsAsync(timeout.Token, progress.Add);
        Check(results.Count == 2 && results.Select(result => result.Protocol).SequenceEqual(["IMAP", "SMTP"]) &&
            results.All(result => !result.Success) && progress.Any(value => value.StartsWith("SMTP")),
            "SMTP is tested independently even when the IMAP connection fails");
        Check(results.All(result => !result.Description.Contains("private")),
            "Connection failure reports do not expose credentials");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        results = await mailbox.TestConnectionsAsync(canceled.Token);
        Check(results.Count == 2 && results.All(result => !result.Success && result.Description == "Canceled."),
            "Canceling connection tests returns promptly for both protocols");
    }
}
