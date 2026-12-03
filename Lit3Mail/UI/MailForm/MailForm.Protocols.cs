using System.Diagnostics;
using MimeKit;

namespace Lit3Mail;

public partial class MailForm
{
    private int pendingProtocolActions;
    private readonly Button messageDetails = new() { Text = "Details...", AutoSize = true, FlatStyle = FlatStyle.Flat };

    private async Task ShowMessageProtocolsAsync(MailSummary mail, MailAccount? account, IWin32Window owner)
    {
        var details = mail.Protocols ?? new MessageProtocolDetails(null, null, [], [], false, null, null, false);
        using var dialog = new Form { Text = "Message details", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(760, 590), MinimumSize = new Size(500, 400) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 0 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var information = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
            Dock = DockStyle.Fill, WordWrap = true, AccessibleName = "Message protocol details" };
        var trust = new TextBox { Dock = DockStyle.Fill, AccessibleName = "Trusted receiving server identifiers" };
        string key = account?.ConnectionKey() ?? "";
        if (database is not null && account is not null)
            try { trust.Text = database.LoadTrustedAuthServices(account.Id, key); } catch (Microsoft.Data.Sqlite.SqliteException) { }
        var explain = new Label { AutoSize = true, MaximumSize = new Size(700, 0), Text =
            "Trusted receiving-server identifiers (comma-separated). Configure only identifiers your provider documents and strips from incoming forged headers. Other reports remain unverified." };
        var controls = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        var refresh = new Button { Text = "Load full details", AutoSize = true, Enabled = account?.Mailbox is ServerMailbox };
        var saveTrust = new Button { Text = "Save trusted servers", AutoSize = true, Enabled = account is not null && database is not null };
        var unsubscribe = new Button { Text = "Unsubscribe...", AutoSize = true };
        var receipt = new Button { Text = "Send read receipt...", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        controls.Controls.AddRange([refresh, saveTrust, unsubscribe, receipt, close]);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.Controls.Add(information, 0, layout.RowCount++);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.Controls.Add(explain, 0, layout.RowCount++);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.Controls.Add(trust, 0, layout.RowCount++);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.Controls.Add(controls, 0, layout.RowCount++);
        dialog.Controls.Add(layout); dialog.CancelButton = close; ThemedPopup.ApplyTo(dialog);
        void Render()
        {
            var trusted = trust.Text.Split([',',';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string authentication = details.DescribeAuthentication(trusted);
            information.Text = "Message-ID: " + (details.MessageId ?? "Not supplied") + Environment.NewLine +
                "Return-Path: " + (details.ReturnPath ?? "Not supplied") + Environment.NewLine + Environment.NewLine +
                (authentication.Length == 0 ? "No authentication results supplied." : authentication) + Environment.NewLine + Environment.NewLine +
                "Unsubscribe: " + (details.UnsubscribeLinks.Length == 0 ? "Not offered" : string.Join(Environment.NewLine, details.UnsubscribeLinks)) +
                Environment.NewLine + "One-click advertised: " + (details.OneClick ? "Yes (DKIM verification required before sending)" : "No") +
                Environment.NewLine + "Read receipt requested: " + (details.ReceiptTo ?? "No") + Environment.NewLine +
                (details.DeliveryReport ?? "") + Environment.NewLine + Environment.NewLine +
                "Names and companies in contacts are sender-supplied header details, not verified identities.";
            unsubscribe.Enabled = details.UnsubscribeLinks.Length > 0;
            receipt.Enabled = details.ReadReceiptTarget() is not null && account?.Mailbox is ServerMailbox && database is not null;
            information.Select(0, 0);
        }
        Render();
        saveTrust.Click += (_, _) =>
        {
            try
            {
                database!.SaveTrustedAuthServices(account!.Id, key, trust.Text);
                Render();
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { ThemedPopup.Show(dialog, "Could not save trusted server settings.", Text); }
        };
        refresh.Click += async (_, _) =>
        {
            refresh.Enabled = false;
            try
            {
                details = await ((ServerMailbox)account!.Mailbox!).LoadProtocolDetailsAsync(mail.Id, mailboxLifetime.Token);
                if (!dialog.IsDisposed) Render();
            }
            catch (Exception error) { if (!dialog.IsDisposed) ThemedPopup.Show(dialog, error.Message, "Message details"); }
            finally { if (!dialog.IsDisposed) refresh.Enabled = true; }
        };
        unsubscribe.Click += async (_, _) =>
        {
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
                    if (!verified.OriginalString.Equals(target, StringComparison.Ordinal)) throw new InvalidOperationException("The unsubscribe address changed. Reload message details first.");
                    await ListUnsubscribe.SendOneClickAsync(verified, mailboxLifetime.Token);
                    if (!dialog.IsDisposed) ThemedPopup.Show(dialog, "The unsubscribe request was accepted.", "Unsubscribe");
                }
                else if (target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    dialog.Close(); OpenMailto(target);
                }
                else { using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            }
            catch (Exception error) { if (!dialog.IsDisposed) ThemedPopup.Show(dialog, error.Message, "Unsubscribe"); }
            finally { pendingProtocolActions--; if (!dialog.IsDisposed) unsubscribe.Enabled = true; }
        };
        receipt.Click += async (_, _) =>
        {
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
        await Task.Yield();
        if (!IsDisposed) dialog.ShowDialog(owner);
    }
}
