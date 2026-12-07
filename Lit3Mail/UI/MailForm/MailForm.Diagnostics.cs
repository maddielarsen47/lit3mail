using System.Runtime.InteropServices;
using System.Text;

namespace Lit3Mail;

public partial class MailForm
{
    private string BuildDiagnostics(MailAccount? selected = null)
    {
        var report = new StringBuilder();
        report.AppendLine("Lit3Mail diagnostics");
        report.AppendLine("Generated (UTC): " + DateTimeOffset.UtcNow.ToString("u"));
        report.AppendLine("App version: " + typeof(MailForm).Assembly.GetName().Version);
        report.AppendLine("OS: " + RuntimeInformation.OSDescription);
        report.AppendLine("Process architecture: " + RuntimeInformation.ProcessArchitecture);
        report.AppendLine("Runtime: " + RuntimeInformation.FrameworkDescription);
        report.AppendLine("Network available: " + System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable());
        report.AppendLine("Local database: " + (database is null ? "Unavailable" : "Available"));
        report.AppendLine();
        report.AppendLine("Passwords, usernames, email addresses, message content and raw server responses are excluded.");
        report.AppendLine("Server hostnames are included. Review before sharing.");
        int index = 0;
        foreach (var account in selected is null ? accounts : new[] { selected }.AsEnumerable())
        {
            report.AppendLine();
            report.AppendLine("Account " + ++index);
            report.AppendLine($"IMAP: {CleanDiagnosticValue(account.IncomingHost)}:{account.IncomingPort} ({(account.IncomingStartTls ? "STARTTLS" : "TLS on connect")})");
            report.AppendLine($"SMTP: {CleanDiagnosticValue(account.OutgoingHost)}:{account.OutgoingPort} ({(account.OutgoingStartTls ? "STARTTLS" : "TLS on connect")})");
            report.AppendLine("Session: " + (account.Mailbox is null ? "Not connected" : "Configured"));
            report.AppendLine("Connection failure recorded: " + account.ConnectionFailed);
            report.AppendLine("Saved sign-in: " + account.HasSavedSignIn);
            report.AppendLine("Last folder-count sync (UTC): " + (account.CountsUpdatedAt == default ? "Not available" : account.CountsUpdatedAt.UtcDateTime.ToString("u")));
            if (account.ConnectionTests is not { } results)
            {
                report.AppendLine("Connection tests: Not run this session");
                continue;
            }
            report.AppendLine("Tested (UTC): " + account.ConnectionTestTime?.UtcDateTime.ToString("u"));
            if (account.ConnectionTestKey != account.ConnectionKey())
                report.AppendLine("Settings have changed since these tests. Run them again for current results.");
            foreach (var result in results)
                report.AppendLine($"{result.Protocol}: {(result.Success ? "PASS" : "FAIL")} | {result.Stage} | {result.Description}");
        }
        return report.ToString();
    }

    private static string CleanDiagnosticValue(string value) =>
        Uri.CheckHostName(value.Trim()) == UriHostNameType.Unknown ? "[invalid hostname]" : value.Trim();

    private void ShowDiagnostics(MailAccount? account = null)
    {
        using var dialog = new Form
        {
            Text = "Support diagnostics", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(760, 540), MinimumSize = new Size(480, 320), Padding = new Padding(16)
        };
        var report = new TextBox
        {
            Text = BuildDiagnostics(account), Multiline = true, ReadOnly = true,
            Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false,
            AccessibleName = "Support diagnostics"
        };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(0, 10, 0, 0) };
        var copy = new Button { Text = "Copy diagnostics", AutoSize = true };
        var copied = new Label { AutoSize = true, Margin = new Padding(8) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(report.Text); copied.Text = "Copied"; }
            catch (ExternalException) { copied.Text = "Clipboard is busy. Try again or select and copy the text."; }
        };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        actions.Controls.AddRange([copy, close, copied]);
        dialog.Controls.Add(report);
        dialog.Controls.Add(actions);
        dialog.CancelButton = close;
        ThemedPopup.ApplyTo(dialog);
        dialog.Shown += (_, _) =>
        {
            report.Select(0, 0);
            report.ScrollToCaret();
            copy.Focus();
        };
        dialog.ShowDialog(ComposeDialogOwner);
    }
}
