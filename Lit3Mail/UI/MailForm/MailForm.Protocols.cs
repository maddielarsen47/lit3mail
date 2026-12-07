using System.Diagnostics;
using MimeKit;

namespace Lit3Mail;

public partial class MailForm
{
    private int pendingProtocolActions;
    private readonly Button messageDetails = new() { Tag = ToolbarIcon.Info, AccessibleName = "Message details", AutoSize = true, FlatStyle = FlatStyle.Flat };

    private async Task ShowMessageProtocolsAsync(MailSummary mail, MailAccount? account, IWin32Window owner, MailContent? content)
    {
        var details = mail.Protocols ?? new MessageProtocolDetails(null, null, [], [], false, null, null, false);
        using var dialog = new Form { Text = "Message details", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(760, 590), MinimumSize = new Size(500, 400) };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 2
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var information = new RichTextBox
        {
            ReadOnly = true, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill,
            WordWrap = true, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical,
            AccessibleName = "Message protocol details", Font = new Font("Segoe UI", 10)
        };
        using var headingFont = new Font(information.Font, FontStyle.Bold);
        using var sectionFont = new Font(information.Font.FontFamily, 12, FontStyle.Bold);
        var controls = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Padding = new Padding(0, 12, 0, 0)
        };
        var unsubscribe = new Button { Text = "Unsubscribe...", AutoSize = true,
            Enabled = details.UnsubscribeLinks.Length > 0 };
        var receipt = new Button { Text = "Send read receipt...", AutoSize = true,
            Enabled = details.ReadReceiptTarget() is not null && account?.Mailbox is ServerMailbox && database is not null };
        var downloadHtml = new Button { Text = "Download HTML...", AutoSize = true,
            Enabled = !string.IsNullOrEmpty(content?.Html) };
        downloadHtml.Click += async (_, _) =>
        {
            if (content?.Html is not { Length: > 0 } html) return;
            using var picker = new SaveFileDialog
            {
                Title = "Save email HTML", Filter = "HTML files (*.html)|*.html",
                DefaultExt = "html", AddExtension = true, RestoreDirectory = true,
                FileName = SafeAttachmentName(mail.Subject + ".html")
            };
            if (picker.ShowDialog(dialog) != DialogResult.OK) return;
            downloadHtml.Enabled = false;
            try { await File.WriteAllTextAsync(picker.FileName, html, System.Text.Encoding.UTF8); }
            catch (Exception error)
            {
                if (!dialog.IsDisposed) ThemedPopup.Show(dialog, error.Message, "Could not save email HTML");
            }
            finally { if (!dialog.IsDisposed) downloadHtml.Enabled = true; }
        };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        controls.Controls.AddRange([unsubscribe, receipt, downloadHtml, close]);
        layout.Controls.Add(information, 0, 0);
        layout.Controls.Add(controls, 0, 1);
        dialog.Controls.Add(layout);
        dialog.CancelButton = close;
        ThemedPopup.ApplyTo(dialog);

        void Append(string text, Font font)
        {
            information.SelectionFont = font;
            information.AppendText(text + Environment.NewLine);
        }
        void Section(string title)
        {
            if (information.TextLength > 0) Append("", information.Font);
            Append(title, sectionFont);
            Append("", information.Font);
        }
        void Field(string label, string value)
        {
            Append(label, headingFont);
            Append(value, information.Font);
            Append("", information.Font);
        }

        Section("Message information");
        Field("Message ID", details.MessageId ?? "Not supplied");
        Field("Return address (Return-Path)", details.ReturnPath ?? "Not supplied");
        Section("Authentication");
        Append("These results are reported by email headers and have not been verified by Lit3Mail.", information.Font);
        Append("", information.Font);
        foreach (string report in details.AuthenticationResults)
        {
            if (MessageProtocolDetails.TryParseAuthentication(report, out var parsed))
            {
                Append("Unverified report · " + parsed!.AuthenticationServiceIdentifier, headingFont);
                foreach (var result in parsed.Results)
                    Append($"    {result.Method.ToUpperInvariant()}: {result.Result}", information.Font);
            }
            else Field("Unverified report (malformed header)", report);
            Append("", information.Font);
        }
        if (details.AuthenticationResults.Length == 0)
            Append("No authentication results supplied.", information.Font);
        Section("Subscriptions & receipts");
        Field("Unsubscribe", details.UnsubscribeLinks.Length == 0 ? "Not offered" :
            string.Join(Environment.NewLine, details.UnsubscribeLinks));
        Field("One-click unsubscribe advertised", details.OneClick ? "Yes — DKIM verification is required before sending." : "No");
        Field("Read receipt requested", details.ReceiptTo ?? "No");
        if (!string.IsNullOrWhiteSpace(details.DeliveryReport))
        {
            Section("Delivery & receipt report");
            Append(details.DeliveryReport, information.Font);
        }
        Section("About sender information");
        Append("Names and companies in contacts are supplied by the sender and are not verified identities.", information.Font);
        information.Select(0, 0);
        information.ScrollToCaret();
        BindMessageProtocolActions(dialog, mail, account, () => details, unsubscribe, receipt);
        await Task.Yield();
        if (!IsDisposed) dialog.ShowDialog(owner);
    }

    private void BindMessageProtocolActions(Form dialog, MailSummary mail, MailAccount? account,
        Func<MessageProtocolDetails> getDetails, Button unsubscribe, Button receipt, bool closeOnMailto = true)
    {
        string key = account?.ConnectionKey() ?? "";
        unsubscribe.Click += async (_, _) =>
        {
            var details = getDetails();
            string? target = details.UnsubscribeLinks.FirstOrDefault(link => link.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                ?? details.UnsubscribeLinks.FirstOrDefault();
            if (target is null) return;
            if (ThemedPopup.Show(dialog, "Request unsubscribe using this address?\n\n" + target,
                "Unsubscribe", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            unsubscribe.Enabled = false;
            pendingProtocolActions++;
            try
            {
                if (details.OneClick && target.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                {
                    if (account?.Mailbox is not ServerMailbox server) throw new InvalidOperationException("One-click verification requires the original message on its server.");
                    var verified = await server.VerifyOneClickUnsubscribeAsync(mail.Id, mailboxLifetime.Token);
                    if (!verified.OriginalString.Equals(target, StringComparison.Ordinal)) throw new InvalidOperationException("The unsubscribe address changed. Close and reopen the message before trying again.");
                    await ListUnsubscribe.SendOneClickAsync(verified, mailboxLifetime.Token);
                    if (!dialog.IsDisposed) ThemedPopup.Show(dialog, "The unsubscribe request was accepted.", "Unsubscribe");
                }
                else if (target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    if (closeOnMailto) dialog.Close();
                    OpenMailto(target);
                }
                else { using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            }
            catch (Exception error) { if (!dialog.IsDisposed) ThemedPopup.Show(dialog, error.Message, "Unsubscribe"); }
            finally { pendingProtocolActions--; if (!dialog.IsDisposed) unsubscribe.Enabled = true; }
        };
        receipt.Click += async (_, _) =>
        {
            var details = getDetails();
            if (account?.Mailbox is not ServerMailbox server || database is null || details.ReadReceiptTarget() is not { } target) return;
            string identity = details.MessageId ?? mail.Id.ToString();
            bool claimed = false, handedOff = false, uncertain = false;
            void RecordState(string? state)
            {
                try { database.FinishProtocolAction(account.Id, key, identity, "mdn", state); }
                catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
                {
                    // Keep the durable pending claim if a post-send status write is unavailable.
                    System.Diagnostics.Debug.WriteLine("Could not update receipt status: " + error.GetType().Name);
                }
            }
            try
            {
                if (database.ProtocolActionState(account.Id, key, identity, "mdn") is not null)
                {
                    ThemedPopup.Show(dialog, "A receipt was already sent or its delivery is uncertain. Another receipt will not be sent.", "Read receipt");
                    return;
                }
                if (ThemedPopup.Show(dialog, "Send a read receipt to " + target.Address + "?\n\nThis confirms that you displayed the message. The requested address may differ from its sender.",
                    "Read receipt", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                receipt.Enabled = false;
                claimed = database.ClaimProtocolAction(account.Id, key, identity, "mdn");
                if (!claimed) return;
                pendingProtocolActions++;
                await server.SendReadReceiptAsync(mail with { Protocols = details }, account.Email.Trim(), MimeKit.Utils.MimeUtils.GenerateMessageId(), mailboxLifetime.Token);
                handedOff = true;
                RecordState("sent");
                if (!dialog.IsDisposed) ThemedPopup.Show(dialog, "Read receipt sent.", "Read receipt");
            }
            catch (DeliveryUncertainException error)
            {
                uncertain = true;
                if (claimed) RecordState("uncertain");
                if (!dialog.IsDisposed) ThemedPopup.Show(dialog, error.Message, "Read receipt");
            }
            catch (Exception error)
            {
                if (claimed && !handedOff) RecordState(null);
                if (!dialog.IsDisposed) ThemedPopup.Show(dialog, error.Message, "Read receipt");
            }
            finally
            {
                if (claimed) pendingProtocolActions--;
                if (!dialog.IsDisposed && !handedOff && !uncertain) receipt.Enabled = true;
            }
        };
    }
}
