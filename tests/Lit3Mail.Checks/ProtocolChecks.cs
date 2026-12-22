using System.Text;
using System.Security.Cryptography;
using Lit3Mail;
using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;

internal static partial class Program
{
    private static void CheckSignedAttachments()
    {
        CheckSmimeVerification();
        foreach (string type in new[] { "pkcs7-signature", "x-pkcs7-signature", "octet-stream" })
        {
            var signature = new BodyPartBasic(new ContentType("application", type), "2")
            {
                ContentDisposition = new ContentDisposition("attachment") { FileName = "smime.p7s" }
            };
            var signed = new BodyPartMultipart(new ContentType("multipart", "signed"), "",
                [new BodyPartText(new ContentType("text", "plain"), "1"), signature]);
            var summary = new MessageSummary(0) { Body = signed };
            Check(SmimeVerification.HasSignature(summary), "Signed body detected from the signature part or its filename");
            Check(summary.Attachments.Any() && ServerMailbox.DescribeAttachments(summary).Count == 0,
                $"Detached {type} signature does not appear as a file");
            var mixed = new BodyPartMultipart(new ContentType("multipart", "mixed"), "",
                [signed, new BodyPartBasic(new ContentType("application", "pdf"), "3")
                {
                    ContentDisposition = new ContentDisposition("attachment") { FileName = "report.pdf" }
                }]);
            summary.Body = mixed;
            Check(SmimeVerification.HasSignature(summary), "Signature indicator recognizes signed content under a mixed wrapper");
            var endpoint = new MailEndpoint("mail.example.test", 993, "test", "", false);
            var mailbox = new ServerMailbox(endpoint, endpoint);
            Guid id = Guid.NewGuid();
            typeof(ServerMailbox).GetMethod("RememberPreviewStructure", Instance, [typeof(Guid), typeof(IMessageSummary)])!
                .Invoke(mailbox, [id, summary]);
            Check(mailbox.HasKnownSignature(id) && !mailbox.HasKnownSignature(Guid.NewGuid()),
                "Fresh preview metadata recovers a signature missing from an old cached summary");
            Check(ServerMailbox.DescribeAttachments(summary).Single().FileName == "report.pdf",
                "Nested signed message keeps ordinary files");
            signed.ContentType.MediaSubtype = "mixed";
            Check(!SmimeVerification.HasSignature(summary), "A standalone .p7s does not mark a message as signed");
            Check(ServerMailbox.DescribeAttachments(summary).Any(file => file.StandaloneSignature &&
                file.FileName == "smime.p7s"), "A separately attached signature stays available");
        }
        using var message = new MimeMessage
        {
            Body = new Multipart("signed")
            {
                new TextPart("plain") { Text = "Example" },
                new MimePart("application", "pkcs7-signature") { FileName = "smime.p7s", IsAttachment = true }
            }
        };
        Check(message.Attachments.Any() && !ServerMailbox.FileAttachments(message).Any(),
            "Full MIME messages exclude detached signatures from files");
    }

    private static void CheckSmimeVerification()
    {
        using var key = RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Test, E=signer@example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var context = new TemporarySecureMimeContext { CheckCertificateRevocation = false };
        var signer = new CmsSigner(cert) { DigestAlgorithm = DigestAlgorithm.Sha256 };
        using var mail = new MimeMessage();
        mail.From.Add(new MailboxAddress("Test", "signer@example.test"));
        mail.Body = MultipartSigned.Create(context, signer, new TextPart("plain") { Text = "Original body" });
        SignatureResult Verify(bool changed = false)
        {
            using var bytes = new MemoryStream();
            var options = FormatOptions.Default.Clone();
            options.NewLineFormat = NewLineFormat.Dos;
            mail.WriteTo(options, bytes);
            var data = bytes.ToArray();
            if (changed)
                data[data.AsSpan().IndexOf("Original body"u8)] = (byte)'X';
            using var input = new MemoryStream(data);
            using var parsed = MimeMessage.Load(input);
            var content = ServerMailbox.ReadMessageContentAsync(parsed, default).GetAwaiter().GetResult();
            input.Position = 0;
            return Task.Run(() => SmimeVerification.CheckAsync(input, mail.From.ToString(), content, default)).GetAwaiter().GetResult();
        }
        var valid = Verify();
        Check(valid.State == SignatureState.TrustUnconfirmed && valid.Details.Contains("using local data") && valid.Details.Contains("signature matches"),
            "Intact signature with a self-signed certificate is untrusted");
        Check(Verify(changed: true).State == SignatureState.Invalid, "Modified signed body is invalid");
        var signedBody = mail.Body;
        mail.Body = new Multipart("mixed") { signedBody, new TextPart("plain") { Text = "Unsigned footer" } };
        var wrapped = Verify();
        Check(wrapped.State == SignatureState.Unverified && wrapped.Details.Contains("Only part") &&
            wrapped.Details.Contains("signature matches"), "Wrapped signature details identify the limited scope");
        mail.Body = signedBody;
        mail.From.Clear();
        mail.From.Add(MailboxAddress.Parse("other@example.test"));
        var mismatch = Verify();
        Check(mismatch.State == SignatureState.Unverified && mismatch.Details.Contains("From address"), "Signer and sender must match");
        mail.Body = ApplicationPkcs7Mime.Sign(context, signer, new TextPart("plain") { Text = "Enclosed body" });
        Check(Verify().Encapsulated?.Body.Contains("Enclosed body") == true, "Opaque signed mail exposes its enclosed body");
    }

    private static void CheckProtocolCompose(string folder)
    {
        CheckSignedAttachments();
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "ui.db"));
        using var form = new MailForm(store);
        var accountId = store.LoadAccounts().First().Id;
        var messageId = Guid.NewGuid();
        var signature = new MailAttachmentInfo("2", "smime.p7s", "application/pkcs7-signature");
        MailContent? RoundTrip(MailAttachmentInfo file)
        {
            store.SaveMessageBody(accountId, "Inbox", "test", messageId,
                new MailContent("Cached text", Html: "", InlineImages: [], AttachmentList: [file]), completePreview: true);
            return store.LoadMessageBody(accountId, "Inbox", "test", messageId);
        }
        Check(RoundTrip(signature) is { Body: "Cached text", AttachmentList: null },
            "Older cached signatures trigger a fresh attachment lookup while retaining the message body");
        Check(RoundTrip(signature with { StandaloneSignature = true })?.AttachmentList is [{ FileName: "smime.p7s" }],
            "Separately attached signatures survive preview caching");
        _ = form.Handle;
        object Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(form)!;
        var delivery = (CheckBox)Field("requestDelivery"); var read = (CheckBox)Field("requestReadReceipt");
        Check(!delivery.Checked && !read.Checked, "Delivery and read-receipt requests are off by default");
        delivery.Checked = read.Checked = true;
        var session = Field("composeSession");
        session.GetType().GetField("SubmissionId", Instance)!.SetValue(session, "uncertain-ui@example.test");
        session.GetType().GetField("DeliveryUncertain", Instance)!.SetValue(session, true);
        var snapshot = typeof(MailForm).GetMethod("CaptureDraft", Instance)!.Invoke(form, null)!;
        delivery.Checked = read.Checked = false;
        typeof(MailForm).GetMethod("RestoreDraft", Instance)!.Invoke(form, [snapshot]);
        typeof(MailForm).GetMethod("OpenCompose", Instance)!.Invoke(form, [Field("composeTo"), true]);
        Check(delivery.Checked && read.Checked && ((Label)Field("composeStatus")).Text.Contains("uncertain"),
            "Notification choices restore with the draft and uncertain delivery is visible in New Mail");
        var addressDetails = (CheckBox)Field("composeAddressDetails");
        var replyTo = (TextBox)Field("composeReplyTo");
        foreach (int width in new[] { 700, 450, 900 })
        {
            addressDetails.Checked = false;
            form.Width = width;
            replyTo.Text = "reader@example.test";
            addressDetails.Checked = true;
            Application.DoEvents();
            var frame = replyTo.Parent!;
            Check(replyTo.Bottom < frame.ClientSize.Height - 1 &&
                replyTo.Top >= frame.Padding.Top,
                "Reply-To editor stays inside its border after expanding and resizing address fields");
        }
        var headers = new MimeKit.HeaderList(); headers.Add("Authentication-Results", "mx.example.test; dkim=pass header.d=example.test");
        headers.Add("List-Unsubscribe", "<https://example.test/unsubscribe>");
        var mail = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, "Details", "", DateTime.Now,
            "sender@example.test", "reader@example.test", "", "", Protocols: MessageProtocolDetails.FromHeaders(headers));
        Exception? failure = null; bool inspected = false;
        using var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(window => window.Text == "Message details");
            if (dialog is null) return;
            timer.Stop();
            try
            {
                var layout = dialog.Controls.OfType<TableLayoutPanel>().Single();
                var information = layout.Controls.OfType<RichTextBox>().Single();
                var buttons = layout.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
                inspected = information.Text.Contains("Unverified report") &&
                    buttons.Single(button => button.Text == "Unsubscribe...").Enabled &&
                    !buttons.Single(button => button.Text == "Send read receipt...").Enabled;
            }
            catch (Exception error) { failure = error; }
            finally { dialog.Close(); }
        };
        timer.Start();
        var context = new WindowsFormsSynchronizationContext(); var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        var task = (Task)typeof(MailForm).GetMethod("ShowMessageProtocolsAsync", Instance)!.Invoke(form, [mail, null, form, null])!;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) Application.DoEvents();
        SynchronizationContext.SetSynchronizationContext(previous);
        Check(task.IsCompletedSuccessfully && failure is null && inspected,
            "Message details displays unverified authentication and exposes only applicable protocol actions");
    }

    private static async Task CheckProtocolStandards(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (bool draft in new[] { false, true })
        {
            var identity = new OutgoingMail("sender@example.test", "sender@example.test", "reader@example.test", "", "Identity", "Body",
                SenderName: "Mäddie, Example", Organisation: "Example & Co");
            MimeMessage Build(OutgoingMail mail) => (MimeMessage)typeof(ServerMailbox)
                .GetMethod("CreateOutgoingMessage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [mail, "identity@example.test", draft])!;
            using var named = Build(identity);
            using var identityWire = new MemoryStream();
            named.WriteTo(identityWire); identityWire.Position = 0;
            using var decoded = MimeMessage.Load(identityWire);
            Check(decoded.From.Mailboxes.Single().Name == identity.SenderName &&
                decoded.ReplyTo.Mailboxes.Single().Name == identity.SenderName &&
                decoded.Headers["Organization"] == identity.Organisation,
                "Sender names and Organization survive MIME encoding for sent messages and server drafts");
            using var different = Build(identity with { ReplyTo = "other@example.test" });
            Check(string.IsNullOrEmpty(different.ReplyTo.Mailboxes.Single().Name),
                "A different Reply-To address does not inherit the sender name");
            using var unnamed = Build(identity with { SenderName = "", Organisation = "" });
            Check(string.IsNullOrEmpty(unnamed.From.Mailboxes.Single().Name) && unnamed.Headers["Organization"] is null,
                "Blank identity settings preserve address-only sending and omit Organization");
            using var injected = Build(identity with { Organisation = "Example\r\nBcc: other@example.test" });
            Check(injected.Bcc.Count == 0 && !injected.Headers["Organization"]!.Contains('\n'),
                "Identity header values cannot inject additional headers");
        }
        using var outgoing = (MimeMessage)typeof(ServerMailbox).GetMethod("CreateOutgoingMessage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [new OutgoingMail("sender@example.test", "", "reader@example.test", "", "Receipt options", "Body",
                Bcc: "hidden@example.test", RequestDelivery: true, RequestReadReceipt: true), "submission@example.test", false])!;
        Check(outgoing.Headers["Disposition-Notification-To"] == "sender@example.test" &&
            outgoing.Headers["X-Lit3Mail-Request-Delivery"] is null,
            "Read receipts are requested with a standard header while delivery requests stay in the SMTP envelope");
        using var wire = new MemoryStream();
        await outgoing.WriteToAsync(MailProtocols.SubmissionFormat(outgoing, SmtpCapabilities.Dsn, true), wire);
        Check(!Encoding.UTF8.GetString(wire.ToArray()).Contains("Bcc:"), "Receipt options do not expose Bcc headers");
        try { _ = MailProtocols.SubmissionFormat(outgoing, SmtpCapabilities.None, true); throw new Exception("Missing DSN was accepted"); }
        catch (NotSupportedException error) { Check(error.Message.Contains("delivery"), "Unsupported delivery notification requests fail clearly before sending"); }
        outgoing.To.Clear(); outgoing.To.Add(MailboxAddress.Parse("üser@example.test"));
        Check(MailProtocols.SubmissionFormat(outgoing, SmtpCapabilities.UTF8 | SmtpCapabilities.Dsn, true).International,
            "International local-parts use SMTPUTF8 when advertised");
        try { _ = MailProtocols.SubmissionFormat(outgoing, SmtpCapabilities.None, false); throw new Exception("Missing UTF8 was accepted"); }
        catch (NotSupportedException error) { Check(error.Message.Contains("SMTPUTF8"), "An unsupported international local-part is rejected before SMTP submission"); }
        outgoing.To.Clear(); outgoing.To.Add(MailboxAddress.Parse("user@例え.テスト"));
        Check(!MailProtocols.SubmissionFormat(outgoing, SmtpCapabilities.None, false).International,
            "International domain names can use IDNA without requiring an international local-part");

        var headers = new HeaderList();
        headers.Add("Message-ID", "<original@example.test>");
        headers.Add("Disposition-Notification-To", "receipt@example.test");
        headers.Add("Return-Path", "<different@example.test>");
        headers.Add("Authentication-Results", "mx.example.test; spf=pass smtp.mailfrom=example.test; dkim=pass header.d=example.test; dmarc=pass header.from=example.test");
        headers.Add("List-Unsubscribe", "<https://example.test/unsubscribe?token=1>, <mailto:leave@example.test?subject=unsubscribe>");
        headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        var protocols = MessageProtocolDetails.FromHeaders(headers);
        Check(protocols.UnsubscribeLinks.Length == 2 && protocols.OneClick && protocols.ReadReceiptTarget()!.Address == "receipt@example.test",
            "List and receipt headers are parsed without triggering any external action");
        Check(protocols.DescribeAuthentication().Contains("Unverified") &&
            !protocols.DescribeAuthentication().Contains("Trusted receiving-server"),
            "Authentication reports are always labelled unverified");
        Check((protocols with { Automatic = true }).ReadReceiptTarget() is null &&
            (protocols with { ReceiptOptions = "signed-receipt-protocol = required, pkcs7-signature" }).ReadReceiptTarget() is null,
            "Automatic messages and unsupported mandatory receipt options do not offer a receipt action");
        var reportHeaders = new HeaderList();
        reportHeaders.Add("Content-Type", "multipart/report; report-type=disposition-notification; boundary=receipt");
        reportHeaders.Add("Disposition-Notification-To", "sender@example.test");
        Check(MessageProtocolDetails.FromHeaders(reportHeaders).ReadReceiptTarget() is null,
            "A read receipt cannot itself request another read receipt");
        var summary = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, "Original", "", DateTime.Now,
            "sender@example.test", "reader@example.test", "", "", Protocols: protocols);
        using var receipt = MailProtocols.CreateReadReceipt(summary, "reader@example.test", "receipt-id@example.test");
        Check(receipt.To.Mailboxes.Single().Address == "receipt@example.test" && receipt.Headers["Auto-Submitted"] == "auto-replied" &&
            receipt.Body is MultipartReport { ReportType: "disposition-notification" } &&
            MailProtocols.DescribeReport(receipt)!.Contains("manual-action/MDN-sent-manually; displayed"),
            "Read receipts are manual RFC 8098 multipart reports and suppress automatic-response loops");
        using var globalReceipt = MailProtocols.CreateReadReceipt(summary, "üser@example.test", "global-receipt@example.test");
        Check(globalReceipt.BodyParts.OfType<MessageDispositionNotification>().Single().ContentType.MediaSubtype == "global-disposition-notification",
            "International receipt recipients use the global disposition-notification MIME type");
        Check(new MailboxAddress("", "").Address.Length == 0, "Read receipts can use the required empty SMTP reverse path");
        Check(ServerMailbox.CoversUnsubscribeHeaders("v=1; h=From:List-Unsubscribe:List-Unsubscribe-Post; b=abc") &&
            !ServerMailbox.CoversUnsubscribeHeaders("v=1; h=From:List-Unsubscribe; b=abc"),
            "One-click unsubscribe requires DKIM coverage of both unsubscribe headers");
        await CheckUnsubscribeDkim();

        Check(ServerMailbox.IsUncertainSubmission(new IOException("Disconnected after DATA"), true) &&
            ServerMailbox.IsUncertainSubmission(new OperationCanceledException(), true) &&
            !ServerMailbox.IsUncertainSubmission(new IOException("Connect failed"), false) &&
            !ServerMailbox.IsUncertainSubmission(new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "Rejected"), true),
            "Ambiguous transport failures are separated from explicit SMTP rejection and pre-submission failures");
        using var store = new LocalDatabase(Path.Combine(folder, "protocol.db"));
        store.LoadAccounts();
        var account = Guid.NewGuid();
        store.SaveAccounts([new AccountSettings(account, "Reader", "reader@example.test", "", "", "",
            "imap.example.test", 993, "reader", false, "smtp.example.test", 465, "reader", false,
            true, 0, "Reader", true, true, true, true, false)], []);
        Check(store.ClaimProtocolAction(account, "connection", "original@example.test", "mdn") &&
            !store.ClaimProtocolAction(account, "connection", "original@example.test", "mdn"),
            "Concurrent receipt clicks are claimed once in the persistent database");
        store.FinishProtocolAction(account, "connection", "original@example.test", "mdn", "uncertain");
        Check(!store.ClaimProtocolAction(account, "connection", "original@example.test", "mdn") &&
            store.ProtocolActionState(account, "connection", "original@example.test", "mdn") == "uncertain",
            "Uncertain receipt delivery remains recorded and cannot silently send another receipt");
        store.SaveKnownContacts(account, "connection", [new MailContact("person@example.test", "Existing Name", "Existing Company")]);
        store.SaveKnownContacts(account, "connection", [new MailContact("person@example.test", "Updated Name", "Updated Company")]);
        var contact = store.FindKnownContacts(account, "connection", "Updated Name").Single();
        Check(contact.Name == "Updated Name" && contact.Company == "Updated Company" && contact.Source.Contains("unverified"),
            "New header names and companies update contacts while retaining their provenance");
        store.SaveKnownAddresses(account, "connection", ["person@example.test"]);
        contact = store.FindKnownContacts(account, "connection", "Updated Name").Single();
        Check(contact.Company == "Updated Company", "Bare addresses do not erase previously learned contact details");
        store.SaveKnownContacts(account, "connection", [new MailContact("person@example.test", "Replacement", "Other Company")], preserveExisting: true);
        Check(store.FindKnownContacts(account, "connection", "Updated Name").Single().Company == "Updated Company",
            "Overwrite protection remains available for future manually maintained contacts");
        long earlier = DateTimeOffset.UtcNow.AddDays(-2).UtcTicks;
        long later = DateTimeOffset.UtcNow.AddDays(-1).UtcTicks;
        store.SaveKnownContacts(account, "connection", [new MailContact("history@example.test", "Updated Person", "Updated Business", ObservedAt: later)]);
        store.SaveKnownContacts(account, "connection", [new MailContact("history@example.test", "Old Person", "Old Business", ObservedAt: earlier)]);
        Check(store.FindKnownContacts(account, "connection", "Updated Person").Single().Company == "Updated Business",
            "Refreshing an older message in another folder cannot undo newer contact details");
        store.SaveKnownContacts(account, "connection", [new MailContact("unicode@example.test", "Élodie Дмитрий", "Ångström")]);
        Check(store.FindKnownContacts(account, "connection", "ÉLODIE дмитрий").Single().Address == "unicode@example.test" &&
            store.FindKnownContacts(account, "connection", "ångström").Single().Address == "unicode@example.test",
            "Contact lookup matches Unicode names and companies without case sensitivity");
        store.SaveFolderCache(account, "Inbox", "connection", [summary]);
        var cached = store.LoadFolderCache(account, "Inbox", "connection").Single().Protocols!;
        Check(cached.OneClick && cached.AuthenticationResults.SequenceEqual(protocols.AuthenticationResults) && cached.ReceiptTo == protocols.ReceiptTo,
            "Protocol headers survive offline message cache round trips");
        var editor = new DraftEditorState("reader@example.test", "", "", "", "Uncertain", true, "{\rtf1 Body}", new(0,0),
            RequestDelivery: true, RequestReadReceipt: true, SubmissionId: "pending@example.test", DeliveryUncertain: true);
        var id = Guid.NewGuid(); store.SaveLocalDraft(id, "reader@example.test", new LocalDraft(account, editor, [], null, null));
        var saved = store.LoadLocalDraft(id)!.Editor;
        Check(saved.DeliveryUncertain && saved.SubmissionId == "pending@example.test" && saved.RequestDelivery && saved.RequestReadReceipt,
            "Pending send identities, uncertainty and notification choices survive a local draft restart");
    }

    private sealed class TestDkimKeys(string value) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector, CancellationToken cancellationToken = default) => GetPublicKey(value);
        public override Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector, CancellationToken cancellationToken = default) => Task.FromResult(GetPublicKey(value));
    }

    private static async Task CheckUnsubscribeDkim()
    {
        using var rsa = RSA.Create(2048);
        using var key = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        var signer = new DkimSigner(key, "example.test", "test") { HeaderCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed,
            BodyCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed };
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("sender@example.test"));
        message.To.Add(MailboxAddress.Parse("reader@example.test")); message.Subject = "Newsletter";
        message.Body = new TextPart("plain") { Text = "Newsletter body" };
        message.Headers.Add("List-Unsubscribe", "<https://example.test/unsubscribe>");
        message.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        message.Prepare(EncodingConstraint.SevenBit);
        signer.Sign(message, new[] { "From", "Subject", "List-Unsubscribe", "List-Unsubscribe-Post" });
        var keys = new TestDkimKeys("v=DKIM1; k=rsa; p=" + Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()));
        Check(await ServerMailbox.VerifyUnsubscribeSignatureAsync(message, keys, CancellationToken.None),
            "One-click unsubscribe accepts a cryptographically valid signature covering both headers");
        message.Headers.Replace("List-Unsubscribe", "<https://attacker.example/unsubscribe>");
        Check(!await ServerMailbox.VerifyUnsubscribeSignatureAsync(message, keys, CancellationToken.None),
            "Tampering with an unsubscribe URL invalidates verification and prevents the POST");
        message.Headers.Add("List-Unsubscribe", "<https://example.test/second>");
        try { _ = ServerMailbox.OneClickTarget(message); throw new Exception("Ambiguous unsubscribe accepted"); }
        catch (FormatException) { Check(true, "Duplicate unsubscribe headers are rejected rather than choosing an unsigned target"); }
    }
}
