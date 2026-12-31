namespace Lit3Mail;

public partial class MailForm
{
    private readonly Panel composePage = new() { Dock = DockStyle.Fill, Padding = new Padding(24), Visible = false };
    private RecipientAutocomplete? recipientAutocomplete;
    private readonly WrappingAddressSelector composeFrom = new()
    {
        AccessibleName = "From", Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat
    };
    private readonly EmailAddressTextBox composeTo = new() { AccessibleName = "To", Dock = DockStyle.Fill };
    private readonly EmailAddressTextBox composeCc = new() { AccessibleName = "Cc", Dock = DockStyle.Fill };
    private readonly EmailAddressTextBox composeBcc = new() { AccessibleName = "Bcc", Dock = DockStyle.Fill };
    private readonly EmailAddressTextBox composeReplyTo = new() { AccessibleName = "Reply-To", Dock = DockStyle.Fill };
    private readonly TextBox composeSubject = new() { AccessibleName = "Subject", Dock = DockStyle.Fill };
    private readonly CheckBox requestDelivery = new() { Text = "Request delivery notification", AutoSize = true };
    private readonly CheckBox requestReadReceipt = new() { Text = "Request read receipt", AutoSize = true };
    private readonly CheckBox composeAddressDetails = new()
    {
        Text = "More", Appearance = Appearance.Button,
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 3, 3)
    };
    private sealed record SenderOption(MailAccount Account)
    {
        public override string ToString() => Account.Email.Trim();
    }
    private MailAccount? ComposeSender => (composeFrom.SelectedItem as SenderOption)?.Account;
    private sealed record ComposeDraft(MailAccount? Sender, string To, string Cc, string Bcc, string ReplyTo,
        bool UsesDefaultReplyTo, string Subject, string BodyRtf, ComposeSignatureRange Signature,
        IReadOnlyList<MailFileAttachment> Files, ComposeHtmlQuote? HtmlQuote = null,
        ResponseOrigin? Response = null, bool RequestDelivery = false, bool RequestReadReceipt = false,
        string? SubmissionId = null, bool DeliveryUncertain = false);
    private sealed record EditingDraft(MailAccount Account, IMailbox Mailbox, Guid Id, MailSummary? Summary = null);
    private readonly MailBodyEditor composeBody = new()
    {
        AccessibleName = "Message", Dock = DockStyle.Fill, Multiline = true, AcceptsTab = false,
        ScrollBars = RichTextBoxScrollBars.Vertical, HideSelection = false, DetectUrls = true,
        Font = new Font("Segoe UI", 12), ForeColor = Color.Black, BackColor = Color.White, BulletIndent = 16
    };
    private readonly FlowLayoutPanel composeFormatting = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty, AccessibleName = "Message formatting"
    };
    private const int ComposePaneHeight = 500;
    private const string SavingDraftStatus = "Saving draft...";
    private const string SendingMailStatus = "Sending mail...";
    private readonly EntryFieldPanel composeQuoteHost = new()
    {
        Dock = DockStyle.Fill, Visible = false, Padding = new Padding(1)
    };
    private readonly RowStyle composeQuoteRow = new(SizeType.Absolute, 0);
    private readonly Label composeQuoteLabel = new() { Text = "Quote (read-only)", AutoSize = true, Visible = false };
    private readonly List<Button> composeActionCopies = [];
    private readonly List<Button> discardQuoteButtons = [];
    private readonly PaddedMailBody composeQuoteFallback = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = RichTextBoxScrollBars.Vertical, DetectUrls = true,
        AccessibleName = "Original message", BorderStyle = BorderStyle.None
    };
    private readonly Button showComposeQuoteImages = new()
    {
        Text = "⚠ Load remote content", AccessibleName = "Load remote content in quoted message",
        AccessibleDescription = "Load external images, stylesheets and fonts in the quoted message. This may reveal your IP address and confirm that you opened the email.", AutoSize = true,
        Margin = new Padding(0, 3, 3, 9), FlatStyle = FlatStyle.Flat, Visible = false
    };
    private HtmlMailPreview? composeQuotePreview;
    private (MailContent Content, bool Remote, bool Inline)? renderedComposeQuote;
    private int composeQuoteDisplayAttempt;
    private Form? composeWindow;
    internal Form ComposeDialogOwner => composeWindow is { Visible: true, WindowState: not FormWindowState.Minimized } window
        ? window : this;
    private readonly Button backFromCompose = new()
    {
        Text = "Back to Mail", AutoSize = true, FlatStyle = FlatStyle.Flat,
        Tag = ToolbarIcon.Back, Padding = new Padding(22, 0, 0, 0)
    };
    private readonly Button sendMail = new()
    {
        Text = "Send Mail", AutoSize = true, FlatStyle = FlatStyle.Flat,
        Tag = ToolbarIcon.Send, Padding = new Padding(22, 0, 0, 0)
    };
    private readonly Button saveDraft = new()
    {
        Text = "Save Draft", AutoSize = true, FlatStyle = FlatStyle.Flat,
        Tag = ToolbarIcon.Save, Padding = new Padding(22, 0, 0, 0)
    };
    private readonly Label composeStatus = new()
    {
        AutoSize = true, Dock = DockStyle.Top, Visible = false, Padding = new Padding(0, 0, 0, 8)
    };

    private sealed class ComposeSession
    {
        public ComposeDraft? Baseline;
        public ComposeDraft? CloseBaseline;
        public Task<bool>? AutomaticSave;
        public readonly SemaphoreSlim LocalDraftGate = new(1, 1);
        public ResponseOrigin? Response;
        public EditingDraft? EditingServerDraft;
        public bool HideSendingDraft;
        public Guid? EditingLocalDraft;
        public (Guid SenderId, Guid DraftId, string ConnectionKey)? LocalDraftServerLink;
        public string? SubmissionId;
        public bool DeliveryUncertain;
        public bool LoadingDraft;
        public bool OperationPending;
        public string? OperationFailure;
        public ComposeSignatureRange Signature;
        public string PreviousBody = "";
        public bool UpdatingBody;
        public bool ChangingSender;
        public bool ChangingReplyTo;
        public bool UsesDefaultReplyTo = true;
        public ComposeHtmlQuote? HtmlQuote;
        public ComposeSignatureRange PlainQuote;
        public (string Header, MailContent Message)? QuoteImageSource;
        public bool ShowQuoteImages;
    }

    private ComposeSession composeSession = new();
    private readonly HashSet<ComposeSession> sendingSessions = [];
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly Queue<(ComposeDraft Draft, ComposeSession Session, string Failure)> failedSends = new();

    private void InitializeCompose(Font headingFont, ToolTip hints)
    {
        hints.SetToolTip(showComposeQuoteImages, showComposeQuoteImages.AccessibleDescription);
        InitializeComposePage(headingFont, hints);
        InitializeAutomaticDraftSaving();
        EnableComposeFileDrop(composePage);
        Controls.Add(composePage);
        composeSubject.TextChanged += (_, _) => UpdateComposeWindowTitle();

        composeBody.LinkClicked += (_, e) =>
        {
            if (ModifierKeys != Keys.Control || e.LinkStart < 0) return;
            int start = composeBody.SelectionStart, length = composeBody.SelectionLength;
            composeBody.Select(e.LinkStart, 0);
            var link = composeBody.SelectLink();
            composeBody.Select(start, length);
            if (link is { } clicked && MailBodyEditor.LinkTarget(clicked.Target) is { } address)
                HtmlMailPreview.OpenClickedLink(composeBody, address, true, OpenMailto);
        };
        composeBody.TextChanged += (_, _) =>
        {
            if (composeSession.UpdatingBody)
                return;
            string body = composeBody.Text;
            composeSession.Signature = composeSession.Signature.TrackEdit(composeSession.PreviousBody, body, composeBody.SelectionStart);
            TrackPlainQuote(body);
            composeSession.PreviousBody = body;
        };
        composeReplyTo.TextChanged += (_, _) =>
        {
            if (!composeSession.ChangingReplyTo)
                composeSession.UsesDefaultReplyTo = false;
        };
        composeFrom.SelectedIndexChanged += (_, _) =>
        {
            if (composeSession.ChangingSender || ComposeSender is not { } sender)
                return;
            sendMail.Enabled = !loadingComposeFiles && sender.Mailbox is not null;
            ReplaceSignature(sender);
            if (composeSession.UsesDefaultReplyTo)
                SetReplyTo(DefaultReplyTo(sender));
            UpdateRecipientAccount();
        };

        newEmail.Click += (_, _) => OpenNewCompose();
        reply.Click += async (_, _) => await OpenResponseAsync(isReply: true);
        replyAll.Click += async (_, _) => await OpenResponseAsync(isReply: true, includeOtherRecipients: true);
        forward.Click += async (_, _) => await OpenResponseAsync(isReply: false);
        backFromCompose.Click += async (_, _) => await LeaveComposeAsync();
        localDrafts.Click += async (_, _) => await OpenLocalDraftAsync();
        Shown += async (_, _) => await RefreshLocalDraftCountAsync();

        editDraft.Click += async (_, _) => await OpenServerDraftAsync();
        saveDraft.Click += async (_, _) => await SaveComposeDraftAsync();

        sendMail.Click += async (_, _) => await SendComposeAsync();
    }

    private void PopulateSenders(MailAccount? preferred)
    {
        composeSession.ChangingSender = true;
        composeFrom.BeginUpdate();
        try
        {
            composeFrom.Items.Clear();
            foreach (var account in accounts.Where(account => !string.IsNullOrWhiteSpace(account.Email)))
                composeFrom.Items.Add(new SenderOption(account));
            if (composeFrom.Items.Count > 0)
            {
                int index = preferred is null ? -1 : composeFrom.Items.IndexOf(new SenderOption(preferred));
                composeFrom.SelectedIndex = Math.Max(0, index);
            }
        }
        finally
        {
            composeFrom.EndUpdate();
            composeSession.ChangingSender = false;
        }
    }

    private static string DefaultReplyTo(MailAccount account) =>
        string.IsNullOrWhiteSpace(account.ReplyTo) ? account.Email.Trim() : account.ReplyTo.Trim();

    private void SetReplyTo(string value)
    {
        composeSession.ChangingReplyTo = true;
        composeReplyTo.Text = value;
        composeSession.ChangingReplyTo = false;
    }

    private void UpdateRecipientAccount()
    {
        var account = ComposeSender;
        recipientAutocomplete?.SetAccount(account?.Id, account?.ConnectionKey());
    }

    private void OpenCompose(Control focus, bool resetBaseline = true)
    {
        composeStatus.Text = composeSession.DeliveryUncertain
            ? "Delivery of the previous send is uncertain. Check Sent before retrying; a retry could send a duplicate." : "";
        composeAutoSaveStatus.Text = database is null ? "" : "Drafts save automatically on this computer.";
        sendMail.Enabled = ComposeSender?.Mailbox is not null;
        saveDraft.Enabled = database is not null || sendMail.Enabled;
        string body = composeBody.Text;
        int header = composeSession.HtmlQuote is null && composeSession.Response is not null
            ? ComposeHtmlQuote.FindHeader(body) : -1;
        composeSession.PlainQuote = header < 0 ? default : new(header, body.Length - header);
        UpdateDiscardQuoteButtons();
        composeAddressDetails.Checked = HasComposeAddressDetails();
        var window = composeWindow ?? CreateComposeWindow();
        composePage.Show();
        window.Show();
        if (resetBaseline)
            composeSession.CloseBaseline = composeSession.Baseline = CaptureDraft();
        DisplayComposeQuote();
        UpdateRecipientAccount();
        focus.Focus();
    }

    private bool HasComposeAddressDetails() =>
        !string.IsNullOrWhiteSpace(composeBcc.Text) || requestDelivery.Checked || requestReadReceipt.Checked ||
        !string.IsNullOrWhiteSpace(composeReplyTo.Text) &&
        !string.Equals(composeReplyTo.Text.Trim(), ComposeSender?.Email.Trim(), StringComparison.OrdinalIgnoreCase);

    private bool FocusComposeWindow()
    {
        if (composeWindow is not { Visible: true } window)
            return false;
        if (window.WindowState == FormWindowState.Minimized)
            window.WindowState = FormWindowState.Normal;
        window.Activate();
        return true;
    }

    private Form CreateComposeWindow()
    {
        var window = new Form
        {
            Text = "New Mail", Font = Font, AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = FormStartPosition.CenterScreen, MinimumSize = MinimumSize,
            Size = WindowState == FormWindowState.Normal ? Size : RestoreBounds.Size,
            WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Maximized : FormWindowState.Normal,
            Icon = Icon
        };
        window.Activated += async (_, _) =>
        {
            var owner = composeOwner ?? this;
            owner.OnMailWindowActivated();
            await owner.DismissMailRemindersAsync();
        };
        window.Deactivate += (_, _) => (composeOwner ?? this).CheckMailWindowFocus();
        window.FormClosing += (_, args) =>
        {
            if (args.CloseReason != CloseReason.UserClosing)
                return;
            args.Cancel = true;
            this.PostIfHandleAvailable(() =>
            {
                if (ReferenceEquals(composeWindow, window))
                    _ = LeaveComposeAsync();
            });
        };
        composeWindow = window;
        InitializeComposeWindowSize(window);
        UpdateComposeWindowTitle();
        window.Controls.Add(composePage);
        EnableComposeFileDrop(window, includeChildren: false);
        WindowChromeTheme.Apply(window, darkTitleBar);
        return window;
    }

    private void DisposeComposeWindow()
    {
        CollapseComposeEditor();
        if (composeWindow is not { } window)
            return;
        RememberComposeWindowSize(window);
        composeBody.ClearIgnoredIssues();
        composeWindow = null;
        Controls.Add(composePage);
        window.Dispose();
    }

    private void UpdateComposeWindowTitle()
    {
        if (composeWindow is { } window)
            window.Text = string.IsNullOrWhiteSpace(composeSubject.Text)
                ? "New Mail" : $"New Mail - {composeSubject.Text}";
    }

    private ComposeDraft CaptureDraft()
    {
        return new(ComposeSender, composeTo.Text, composeCc.Text, composeBcc.Text, composeReplyTo.Text,
            composeSession.UsesDefaultReplyTo, composeSubject.Text, composeBody.Rtf ?? "", composeSession.Signature, composeFiles.ToArray(),
            composeSession.HtmlQuote, composeSession.Response, requestDelivery.Checked, requestReadReceipt.Checked,
            composeSession.SubmissionId, composeSession.DeliveryUncertain);
    }

    // Persist the warning across restarts, but never associate edited content with an earlier Sent copy.
    private ComposeDraft DraftForSave(ComposeDraft draft)
    {
        return draft.DeliveryUncertain && composeSession.CloseBaseline is { } original && !SameDraft(draft, original)
            ? draft with { SubmissionId = null } : draft;
    }

    private static bool SameDraft(ComposeDraft draft, ComposeDraft baseline) =>
        (draft with { Files = baseline.Files }) == baseline && draft.Files.SequenceEqual(baseline.Files);

    private bool HasUnsavedDrafts() =>
        failedSends.Count > 0 || composeSession.Baseline is { } baseline && !SameDraft(CaptureDraft(), baseline);

    private bool ConfirmDiscardDrafts()
    {
        string question = failedSends.Count > 0
            ? $"Discard unsaved draft changes and {failedSends.Count} unsaved {(failedSends.Count == 1 ? "draft from a failed send" : "drafts from failed sends")}?"
            : "Discard unsaved draft changes?";
        if (ThemedPopup.Show(ComposeDialogOwner, question, "Unsaved drafts", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        failedSends.Clear();
        return true;
    }

    private void RestoreDraft(ComposeDraft draft)
    {
        PopulateSenders(draft.Sender ?? SelectedFolder?.Account);
        (composeTo.Text, composeCc.Text, composeBcc.Text, composeSubject.Text) =
            (draft.To, draft.Cc, draft.Bcc, draft.Subject);
        SetComposeAttachments(draft.Files);
        requestDelivery.Checked = draft.RequestDelivery;
        requestReadReceipt.Checked = draft.RequestReadReceipt;
        composeSession.SubmissionId = draft.SubmissionId;
        composeSession.DeliveryUncertain = draft.DeliveryUncertain;
        composeSession.UsesDefaultReplyTo = draft.UsesDefaultReplyTo;
        SetReplyTo(composeSession.UsesDefaultReplyTo && ComposeSender is { } sender ? DefaultReplyTo(sender) : draft.ReplyTo);
        composeSession.UpdatingBody = true;
        try
        {
            composeBody.Rtf = draft.BodyRtf;
            composeSession.HtmlQuote = draft.HtmlQuote;
            composeSession.Response = draft.Response;
            composeSession.Signature = draft.Signature;
            composeSession.PreviousBody = composeBody.Text;
        }
        finally
        {
            composeSession.UpdatingBody = false;
        }
        RemoveLegacyQuotedBcc();
        if (ComposeSender is { } replacement && !ReferenceEquals(replacement, draft.Sender))
            ReplaceSignature(replacement);
    }

    // Plain-text quotes share the editor with the reply. Keep text typed on
    // either side of the quote outside the range removed by Discard Quote.
    private void TrackPlainQuote(string body)
    {
        if (composeSession.PlainQuote.Length == 0)
            return;
        composeSession.PlainQuote = composeSession.PlainQuote.TrackEdit(
            composeSession.PreviousBody, body, composeBody.SelectionStart);
        if (composeSession.PlainQuote.Length == 0)
            UpdateDiscardQuoteButtons();
    }

    private void UpdateDiscardQuoteButtons()
    {
        foreach (var button in discardQuoteButtons)
            button.Visible = composeSession.HtmlQuote is not null || composeSession.PlainQuote.Length > 0;
    }

    private void DiscardComposeQuote()
    {
        if (composeSession.PlainQuote is { Length: > 0 } quote)
        {
            int start = quote.Start;
            if (start >= 2 && composeBody.Text.AsSpan(start - 2, 2).SequenceEqual("\n\n"))
                start -= 2;
            composeBody.Select(start, quote.End - start);
            composeBody.SelectedText = "";
        }
        ClearComposeQuote();
        composeBody.Focus();
    }

    private void ClearComposeQuote()
    {
        ++composeQuoteDisplayAttempt;
        composeSession.PlainQuote = default;
        composeQuotePreview?.ClearDisplay();
        renderedComposeQuote = null;
        composeQuoteFallback.Clear();
        SetComposeQuoteVisible(false);
        composeSession.HtmlQuote = null;
        composeSession.QuoteImageSource = null;
        composeSession.ShowQuoteImages = false;
        UpdateDiscardQuoteButtons();
    }

    private void CloseCompose()
    {
        bool wasVisible = composePage.Visible;
        recipientAutocomplete?.SetAccount(null, null);
        composePage.Hide();
        DisposeComposeWindow();
        ClearComposeQuote();
        composeSession.Response = null;
        composeSession.CloseBaseline = composeSession.Baseline = null;
        composeAutoSaveStatus.Text = "";
        composeSession.EditingServerDraft = null;
        composeSession.EditingLocalDraft = null;
        composeSession.LocalDraftServerLink = null;
        if (!settingsPage.Visible)
        {
            mailLayout.Show();
            if (wasVisible)
                newEmail.Focus();
        }
        if (failedSends.Count > 0)
            this.PostIfHandleAvailable(ReopenFailedCompose);
    }

    private void ReplaceSignature(MailAccount sender)
    {
        string signature = sender.Signature;
        bool signatureIsHtml = sender.EnableHtmlSignature;
        if (!string.IsNullOrWhiteSpace(sender.SignatureFilePath))
        {
            try
            {
                signature = SignatureFile.Read(sender.SignatureFilePath);
                signatureIsHtml = SignatureFile.IsHtml(sender.SignatureFilePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ThemedPopup.Show(this, $"Could not read the linked signature file. The typed signature will be used instead.\n\n{error.Message}",
                    "Signature file", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        var oldRange = composeSession.Signature;
        int selectionStart = composeBody.SelectionStart;
        int selectionEnd = selectionStart + composeBody.SelectionLength;
        int originalLength = composeBody.TextLength;
        composeSession.UpdatingBody = true;
        try
        {
            composeBody.Select(oldRange.Start, oldRange.Length);
            composeBody.SelectedText = "";
            if (!string.IsNullOrWhiteSpace(signature))
            {
                composeBody.SelectedText = "\r\n\r\n";
                if (signatureIsHtml)
                    composeBody.InsertHtmlOrText(signature);
                else
                    composeBody.AppendPlainText(signature);
            }

            composeSession.Signature = new(oldRange.Start, composeBody.TextLength - originalLength + oldRange.Length);
            TrackPlainQuote(composeBody.Text);
            composeSession.PreviousBody = composeBody.Text;
            int start = AdjustPosition(selectionStart);
            composeBody.Select(start, AdjustPosition(selectionEnd) - start);
        }
        finally
        {
            composeSession.UpdatingBody = false;
        }

        int AdjustPosition(int position) => position <= oldRange.Start ? position :
            position >= oldRange.End ? position + composeSession.Signature.Length - oldRange.Length : composeSession.Signature.End;
    }

    private void SetComposeBody(MailAccount account, string? quoteHeader = null, MailContent? quotedMessage = null,
        bool includeQuotedImages = false)
    {
        composeSession.Response = null;
        SetComposeAttachments(null);
        PopulateSenders(account);
        requestDelivery.Checked = requestReadReceipt.Checked = false;
        composeSession.SubmissionId = null;
        composeSession.DeliveryUncertain = false;
        var sender = ComposeSender ?? account;
        composeSession.UsesDefaultReplyTo = true;
        SetReplyTo(DefaultReplyTo(sender));
        composeSession.UpdatingBody = true;
        try
        {
            composeSession.HtmlQuote = quoteHeader is not null && quotedMessage?.Html is { Length: > 0 }
                ? ComposeHtmlQuote.Create(quoteHeader, quotedMessage,
                    includeQuotedImages, includeQuotedImages ? source => htmlPreview?.GetInlineQuoteImage(source) : null)
                : null;
            composeSession.ShowQuoteImages = false;
            composeSession.QuoteImageSource = composeSession.HtmlQuote is not null && quoteHeader is not null && quotedMessage is not null
                ? (quoteHeader, quotedMessage)
                : null;
            composeBody.SetPlainText(quoteHeader is null || composeSession.HtmlQuote is not null ? "" : "\r\n\r\n" + quoteHeader);
            if (quotedMessage is not null && composeSession.HtmlQuote is null)
            {
                composeBody.Select(composeBody.TextLength, 0);
                composeBody.AppendPlainText(quotedMessage.Body);
            }
            composeSession.Signature = default;
            composeSession.PreviousBody = composeBody.Text;
        }
        finally
        {
            composeSession.UpdatingBody = false;
        }
        ReplaceSignature(sender);
        composeBody.Select(0, 0);
    }

    private void FinishCompose()
    {
        composeTo.Clear();
        composeCc.Clear();
        composeBcc.Clear();
        SetReplyTo("");
        composeSubject.Clear();
        composeBody.Clear();
        SetComposeAttachments(null);
        CloseCompose();
    }

    private void RestoreServerDraft(MailAccount account, OutgoingMail mail)
    {
        PopulateSenders(account);
        requestDelivery.Checked = requestReadReceipt.Checked = false;
        composeSession.SubmissionId = null;
        composeSession.DeliveryUncertain = false;
        (composeTo.Text, composeCc.Text, composeBcc.Text, composeSubject.Text) =
            (mail.To, mail.Cc, mail.Bcc, mail.Subject);
        SetComposeAttachments(mail.Files);
        requestDelivery.Checked = mail.RequestDelivery;
        requestReadReceipt.Checked = mail.RequestReadReceipt;
        composeSession.SubmissionId = null;
        composeSession.DeliveryUncertain = false;
        composeSession.UsesDefaultReplyTo = mail.ReplyTo == DefaultReplyTo(account);
        SetReplyTo(mail.ReplyTo);
        composeSession.UpdatingBody = true;
        try
        {
            // Server drafts retain threading even when the original mailbox location is unknown.
            composeSession.Response = mail.Thread is { } thread
                ? new(Guid.Empty, "", "", Guid.Empty, true, thread) : null;
            var body = new MailContent(mail.Body, Html: mail.Html, InlineImages: mail.InlineImages);
            composeSession.HtmlQuote = ComposeHtmlQuote.RestoreDraftQuote(body, out var editableBody);
            string? html = editableBody.HtmlForPreview();
            if (string.IsNullOrEmpty(html))
                composeBody.SetPlainText(editableBody.Body);
            else
            {
                composeBody.SetPlainText("");
                composeBody.InsertHtmlOrText(html);
            }
            composeSession.Signature = new(composeBody.TextLength, 0);
            composeSession.PreviousBody = composeBody.Text;
        }
        finally
        {
            composeSession.UpdatingBody = false;
        }
        RemoveLegacyQuotedBcc();
    }

    private void RemoveLegacyQuotedBcc()
    {
        if (composeSession.HtmlQuote is not null || ComposeHtmlQuote.FindQuotedBcc(composeBody.Text) is not { } bcc)
            return;
        composeBody.Select(bcc.Index, bcc.Length);
        composeBody.SelectedText = "";
        composeBody.Select(0, 0);
    }

    private async Task OpenResponseAsync(bool isReply, bool includeOtherRecipients = false,
        FolderEntry? originFolder = null, MailSummary? originMail = null, MailContent? originContent = null,
        bool? allowImages = null)
    {
        var folder = originFolder ?? SelectedFolder;
        var mail = originMail ?? SelectedMessage;
        var content = originContent ?? previewContent;
        if (folder is null || mail is null || content is null)
            return;
        if (composeOwner is null)
        {
            var editor = CreateReplyEditor();
            await editor.OpenResponseAsync(isReply, includeOtherRecipients, folder, mail, content,
                allowImages ?? ShouldShowRemoteContent(mail.Id));
            return;
        }
        if (loadingComposeFiles || composeSession.OperationPending)
            return;

        MailFileAttachment? originalFile = null;
        if (!isReply && content.PreviewTooLarge)
        {
            try
            {
                if (folder.Account.Mailbox is not { } sourceMailbox || folder.Folder is not { } originalFolder)
                    throw new IOException("The original message is unavailable.");
                using var output = new ComposeAttachmentLimits.DecodeBuffer(ComposeAttachmentLimits.RemainingFileBytes(0));
                await sourceMailbox.ExportMessageAsync(originalFolder, mail.Id, output, mailboxLifetime.Token);
                if (IsDisposed) return;
                originalFile = new("original-message.eml", "message/rfc822", output.ToArray());
            }
            catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                ThemedPopup.Show(ComposeDialogOwner,
                    MailOperationError(error, "Could not attach the complete original email. The forward was not opened."), Text);
                return;
            }
        }

        (composeTo.Text, composeCc.Text) = includeOtherRecipients
            ? ReplyRecipients.ReplyAll(mail, accounts.Select(account => account.Email))
            : (isReply ? ReplyRecipients.ReplyTarget(mail) : "", "");
        composeBcc.Text = isReply && folder.Folder == "Sent" ? mail.BccAddresses : "";
        string prefix = isReply ? "Re: " : "Fwd: ";
        composeSubject.Text = mail.Subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? mail.Subject : prefix + mail.Subject;
        var quotedContent = originalFile is not null
            ? new MailContent("The complete original email, including its attachments, is attached as original-message.eml.")
            : content.PreviewTooLarge
                ? content with { Body = "[Original message body omitted because it is too large to preview.]" }
                : content;
        var originalAddresses = new (string Label, string Value)[]
        {
            ("From", mail.FromAddress), ("To", mail.ToAddresses), ("CC", mail.CcAddresses),
            ("Reply-To", mail.ExplicitReplyToAddresses)
        };
        string addressLines = string.Concat(originalAddresses
            .Where(field => !string.IsNullOrWhiteSpace(field.Value))
            .Select(field => $"{field.Label}: {mail.QuoteAddresses(field.Value)}\r\n"));
        string quotedDate = mail.Date.ToString("ddd, dd MMM yyyy HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture);
        SetComposeBody(folder.Account,
            $"{(isReply ? ComposeHtmlQuote.OriginalHeader : ComposeHtmlQuote.ForwardHeader)}\r\n{addressLines}"
            + $"Date: {quotedDate}\r\nSubject: {mail.Subject}\r\n\r\n", quotedContent with { AttachmentList = null },
            includeQuotedImages: allowImages ?? ShouldShowRemoteContent(mail.Id));
        composeSession.ShowQuoteImages = allowImages ?? (imagePermission == mail.Id);
        if (folder.Folder is { } sourceFolder)
            composeSession.Response = new(folder.Account.Id, folder.Account.ConnectionKey(), sourceFolder, mail.Id, isReply, isReply ? mail.ReplyThread : null);

        OpenCompose(isReply ? composeBody : composeTo);
        if (isReply && content.PreviewTooLarge)
        {
            ThemedPopup.Show(ComposeDialogOwner,
                "The original message is too large to quote. Your reply will include an omission notice instead of the original message body. You can still write and send your reply normally.",
                "Original message omitted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        if (originalFile is not null)
        {
            SetComposeAttachments([originalFile]);
        }
        else if ((content.AttachmentList is { } list ? list.Count > 0 : mail.Attachments) &&
            folder.Account.Mailbox is { } mailbox)
        {
            await IncludeOriginalAttachmentsAsync(mailbox, mail.Id, content.AttachmentList, isReply);
        }
    }

    private bool NeedsComposeCloseDecision() => composeSession.EditingLocalDraft is not null ||
        composeSession.EditingServerDraft is not null || composeSession.CloseBaseline is { } original &&
        !SameDraft(CaptureDraft(), original);

    private async Task LeaveComposeAsync()
    {
        if (!composePage.Enabled || loadingComposeFiles || composeSession.OperationPending || closingComposeDraft)
            return;
        closingComposeDraft = true;
        composePage.Enabled = false;
        try
        {
            if (composeAutoSaveTask is { } pending)
                await pending;
            if (IsDisposed)
                return;
            // Disabled RichEdit controls flatten formatted text and expose hyperlink fields.
            // The modal close prompt blocks editing without disabling the compose controls.
            composePage.Enabled = true;
            if (!NeedsComposeCloseDecision())
            {
                CloseCompose();
                return;
            }
            var choice = ThemedPopup.Show(ComposeDialogOwner,
                "Save this draft to the mail server before closing?\n\nDiscard removes the draft saved on this computer.",
                "Close draft", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1, new Dictionary<DialogResult, string>
                {
                    [DialogResult.Yes] = "Save Draft", [DialogResult.No] = "Discard", [DialogResult.Cancel] = "Keep Editing"
                });
            composePage.Enabled = false;
            if (choice == DialogResult.Yes)
                await SaveComposeDraftAsync(closeOnLocalFallback: false);
            else if (choice == DialogResult.No && await DiscardLocalComposeDraftAsync(composeSession))
                FinishCompose();
        }
        finally
        {
            closingComposeDraft = false;
            if (!IsDisposed)
                composePage.Enabled = true;
        }
    }

    private async Task<bool> DiscardLocalComposeDraftAsync(ComposeSession session)
    {
        if (session.AutomaticSave is { } pending)
            await pending;
        await session.LocalDraftGate.WaitAsync();
        try
        {
            if (session.EditingLocalDraft is not { } id || database is null)
                return true;
            try
            {
                await Task.Run(() => database.DeleteLocalDraft(id));
                session.EditingLocalDraft = null;
                await RefreshLocalDraftCountAsync();
                return true;
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                if (!IsDisposed)
                    ThemedPopup.Show(ComposeDialogOwner, "Could not discard the local draft. Your draft is still open; please try again.", "Discard draft");
                return false;
            }
        }
        finally { session.LocalDraftGate.Release(); }
    }

    private async Task<bool> SaveDraftLocallyAsync(ComposeDraft snapshot, ComposeSession? session = null, bool automatic = false)
    {
        if (database is null)
            return false;

        session ??= composeSession;
        if (!automatic && session.AutomaticSave is { } pending)
            await pending;
        await session.LocalDraftGate.WaitAsync();
        try
        {
            var id = session.EditingLocalDraft ?? Guid.NewGuid();
            var editor = new DraftEditorState(snapshot.To, snapshot.Cc, snapshot.Bcc, snapshot.ReplyTo,
                snapshot.Subject, snapshot.UsesDefaultReplyTo, snapshot.BodyRtf, snapshot.Signature, snapshot.HtmlQuote,
                snapshot.Response, snapshot.RequestDelivery, snapshot.RequestReadReceipt, snapshot.SubmissionId, snapshot.DeliveryUncertain);
            var sender = snapshot.Sender;
            var link = session.LocalDraftServerLink;
            if (sender is not null && session.EditingServerDraft is { } serverDraft && ReferenceEquals(serverDraft.Account, sender))
                link = (sender.Id, serverDraft.Id, sender.ConnectionKey());
            if (link is { } previous && (sender?.Id != previous.SenderId || sender.ConnectionKey() != previous.ConnectionKey))
                link = null;
            var draft = new LocalDraft(snapshot.Sender?.Id, editor, snapshot.Files.ToArray(),
                link?.DraftId, link?.ConnectionKey);
            try
            {
                await Task.Run(() => database.SaveLocalDraft(id, snapshot.Sender?.Email.Trim() ?? "", draft));
                session.EditingLocalDraft = id;
                await RefreshLocalDraftCountAsync();
                return true;
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                return false;
            }
        }
        finally { session.LocalDraftGate.Release(); }
    }

    private async Task RemoveLocalDraftAfterServerSuccessAsync(ComposeSession? session = null)
    {
        session ??= composeSession;
        if (database is null)
            return;
        if (session.AutomaticSave is { } pending)
            await pending;
        await session.LocalDraftGate.WaitAsync();
        try
        {
            if (session.EditingLocalDraft is not { } id)
                return;
            try
            {
                await Task.Run(() => database.DeleteLocalDraft(id));
                session.EditingLocalDraft = null;
                await RefreshLocalDraftCountAsync();
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                if (!IsDisposed && !backgroundShutdown)
                    ThemedPopup.Show(this, "The server operation succeeded. A copy remains in Local Drafts.", Text);
            }
        }
        finally { session.LocalDraftGate.Release(); }
    }

    private void BeginComposeOperation(string status)
    {
        composeSession.OperationPending = true;
        recipientAutocomplete?.SetAccount(null, null);
        composePage.Hide();
        composeWindow?.Hide();
        composeQuotePreview?.ClearDisplay();
        if (!settingsPage.Visible)
            mailLayout.Show();
        ShowComposeOperationStatus(status, inProgress: true);
    }

    private void ReopenFailedCompose()
    {
        if (backgroundShutdown || settingsPage.Visible || composeWindow is { Visible: true } || composeSession.OperationPending)
            return;
        if (composeSession.OperationFailure is null && failedSends.TryDequeue(out var failed))
        {
            composeSession = failed.Session;
            RestoreDraft(failed.Draft);
            if (failed.Draft.DeliveryUncertain)
                composeSession.CloseBaseline = CaptureDraft();
            composeSession.OperationFailure = failed.Failure;
        }
        if (backgroundShutdown || composeSession.OperationFailure is not { } failure)
            return;
        composeSession.OperationFailure = null;
        OpenCompose(composeBody, resetBaseline: false);
        composeStatus.Text = failure;
    }

    private bool NewMessageMentionsAttachments()
    {
        string body = composeBody.GetVisibleText();
        if (composeSession.HtmlQuote is null)
        {
            string header = ComposeHtmlQuote.OriginalHeader;
            if (body.StartsWith(header + "\n", StringComparison.Ordinal))
                return false;

            int quoteStart = body.IndexOf("\n" + header + "\n", StringComparison.Ordinal);
            if (quoteStart >= 0)
                body = body[..quoteStart];
        }
        return body.Contains("attach", StringComparison.OrdinalIgnoreCase);
    }

    private async Task SendComposeAsync()
    {
        if (loadingComposeFiles || composeSession.OperationPending)
            return;

        string recipient = composeTo.Text.Trim();
        string cc = composeCc.Text.Trim();
        string bcc = composeBcc.Text.Trim();
        bool hasRecipient = false;
        foreach (var (input, field, label) in new[]
                 {
                     (recipient, composeTo, "To"), (cc, composeCc, "CC"), (bcc, composeBcc, "BCC")
                 })
        {
            if (!RecipientSeparators.TryValidate(input, out bool hasAddress))
            {
                composeStatus.Text = $"Enter a valid email address in {label}.";
                if (field != composeTo)
                    composeAddressDetails.Checked = true;
                field.Focus();
                return;
            }
            hasRecipient |= hasAddress;
        }

        if (!hasRecipient)
        {
            composeStatus.Text = "Enter a recipient.";
            composeTo.Focus();
            return;
        }

        if (ComposeSender is not { Mailbox: { } mailbox } sender)
        {
            composeStatus.Text = "Choose a connected sending account.";
            return;
        }
        if (NetworkUnavailable())
        {
            composeStatus.Text = "The computer appears to be offline. Use Save Draft to keep this message on this computer.";
            return;
        }
        string replyTo = composeReplyTo.Text.Trim();
        if (replyTo.Length > 0 && (!MimeKit.MailboxAddress.TryParse(replyTo, out var replyAddress) ||
            !replyAddress.Address.Contains('@')))
        {
            composeStatus.Text = "Enter a valid Reply-To address.";
            composeAddressDetails.Checked = true;
            composeReplyTo.Focus();
            return;
        }
        string subject = composeSubject.Text.Trim();
        string confirmation = "Send this email?";
        if (composeFiles.Count == 0 && NewMessageMentionsAttachments())
            confirmation += "\r\n\r\nDon\'t forget attachments.";
        if (ThemedPopup.Show(ComposeDialogOwner, confirmation, sendMail.Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        bool editedRetry = composeSession.DeliveryUncertain && DraftForSave(CaptureDraft()).SubmissionId is null;
        if (composeSession.DeliveryUncertain && ThemedPopup.Show(ComposeDialogOwner,
            editedRetry
                ? "The previous version may already have been delivered. Check Sent first. Send this edited version as a new message?"
                : "The previous send may already have been delivered. Check Sent first. Lit3Mail will check for that message before retrying, but a missing Sent copy cannot prove it was not delivered. Retry anyway?",
            "Delivery uncertain", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        if (editedRetry)
        {
            // Edited content is a new submission; finding the old Sent copy must not discard these edits.
            composeSession.SubmissionId = null;
            composeSession.DeliveryUncertain = false;
        }
        composeSession.SubmissionId ??= MimeKit.Utils.MimeUtils.GenerateMessageId();
        var sourceDraft = composeSession.EditingServerDraft;
        var originalMessage = composeSession.Response;
        var sentFolder = new FolderEntry(sender, "Sent");
        var session = composeSession;
        var snapshot = CaptureDraft();
        string from = sender.Email.Trim();
        string connectionKey = sender.ConnectionKey();
        var preparedContent = GetComposeMessageContentAsync();
        BeginComposeOperation(SendingMailStatus);
        sendingSessions.Add(session);
        session.HideSendingDraft = sourceDraft is not null;
        string? draftQuery = null;
        if (sourceDraft is not null && SelectedFolder == new FolderEntry(sourceDraft.Account, "Drafts") &&
            ReferenceEquals(sourceDraft.Account.Mailbox, sourceDraft.Mailbox))
        {
            var row = messages.Rows.Cast<DataGridViewRow>()
                .FirstOrDefault(row => row.Tag is MailSummary mail && mail.Id == sourceDraft.Id);
            if (row is not null)
            {
                draftQuery = search.Text;
                sourceDraft = sourceDraft with { Summary = (MailSummary)row.Tag! };
                RemoveVisibleRows([row]);
                _ = ShowPreview();
            }
        }
        composeSession = new ComposeSession();
        FinishCompose();
        await Task.Yield();

        bool showRemainingSends = false;
        try
        {
            if (IsDisposed || Disposing)
                return;

            SentMailResult sent;
            MailContent content;
            try
            {
                (content, _) = await preparedContent;
                // A crash during SMTP leaves an explicitly uncertain local draft, never a silent retry.
                if (!await SaveDraftLocallyAsync(snapshot with { DeliveryUncertain = true }, session))
                    throw new IOException("Could not save the pending send on this computer. No email was sent.");
                await sendGate.WaitAsync(mailboxLifetime.Token);
                try
                {
                    sent = await mailbox.SendAsync(new(from, replyTo, recipient, cc,
                        subject.Length == 0 ? "(No subject)" : subject, content.Body, content.Html, content.InlineImages,
                        Bcc: bcc, Files: snapshot.Files, Thread: originalMessage?.Thread,
                        RequestDelivery: snapshot.RequestDelivery, RequestReadReceipt: snapshot.RequestReadReceipt,
                        SubmissionId: snapshot.SubmissionId, RetryUncertain: snapshot.DeliveryUncertain,
                        SenderName: sender.Name, Organisation: sender.Organisation), mailboxLifetime.Token);
                }
                finally { sendGate.Release(); }
            }
            catch (DeliveryUncertainException error)
            {
                snapshot = snapshot with { DeliveryUncertain = true, SubmissionId = error.SubmissionId };
                session.DeliveryUncertain = true;
                await PreserveFailedSendAsync(error.Message);
                return;
            }
            catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested)
            {
                await PreserveFailedSendAsync("Sending was interrupted.");
                return;
            }
            catch (Exception error)
            {
                // A failed retry cannot resolve uncertainty about an earlier submission.
                await PreserveFailedSendAsync(error is NotSupportedException ? error.Message : MailOperationError(error, "Could not confirm delivery."));
                return;
            }

            if (IsDisposed)
                return;
            ShowComposeOperationStatus(sent.Warning ?? "Mail sent.", persistent: sent.Warning is not null);
            showRemainingSends = sent.Warning is null;
            // Only move the server copy to Trash after confirmed delivery.
            var draftCleanup = sourceDraft is not null ? RemoveDraftAfterSend(sourceDraft, snapshot) : Task.FromResult(true);
            session.HideSendingDraft = false;
            await RemoveLocalDraftAfterServerSuccessAsync(session);
            if (IsDisposed)
                return;

            if (ReferenceEquals(sender.Mailbox, mailbox) && sender.ConnectionKey() == connectionKey)
            {
                string key = connectionKey;
                await Task.Run(() =>
                {
                    CacheRecipientAddresses(sender.Id, key, recipient, cc, bcc);
                    if (sent.Summary is { } summary && mailbox is ServerMailbox)
                        CacheOutgoingMessage(sentFolder, key, summary, content);
                });
                if (IsDisposed)
                    return;
                sender.CountsUpdatedAt = default;
            }

            if (originalMessage is { MessageId: var originalId } && originalId != Guid.Empty)
                responseFlagCompletion = Task.WhenAll(responseFlagCompletion, (composeOwner ?? this).MarkOriginalResponseAsync(originalMessage));
            if (SelectedFolder == sentFolder && ReferenceEquals(sender.Mailbox, mailbox))
            {
                if (sent.Summary is { } sentSummary && loadedUnfilteredFolder == sentFolder &&
                    string.IsNullOrWhiteSpace(search.Text))
                {
                    var rows = messages.Rows.Cast<DataGridViewRow>().Select(row => (MailSummary)row.Tag!).ToArray();
                    if (rows.All(mail => mail.Id != sentSummary.Id))
                    {
                        int index = SortFolder(rows.Append(sentSummary).ToArray())
                            .TakeWhile(mail => mail.Id != sentSummary.Id).Count();
                        AddMessageRow(sentSummary, index);
                        if (!selectionMade)
                        {
                            messages.CurrentCell = null;
                            messages.ClearSelection();
                        }
                    }
                }
                _ = ShowFolder(SelectedMessage, refreshCounts: true, backgroundRefresh: true);
            }
            showRemainingSends &= await draftCleanup;
        }
        finally
        {
            session.OperationPending = false;
            sendingSessions.Remove(session);
            if (!IsDisposed && sendingSessions.Count > 0 && !composeSession.OperationPending && showRemainingSends)
                ShowComposeOperationStatus(sendingSessions.Count == 1 ? SendingMailStatus :
                    $"Sending {sendingSessions.Count} emails...", inProgress: true);
            if (!IsDisposed && !settingsPage.Visible)
                ReopenFailedCompose();
        }

        async Task PreserveFailedSendAsync(string reason)
        {
            if (IsDisposed)
                return;
            if (sourceDraft is not null)
            {
                session.HideSendingDraft = false;
                if (!backgroundShutdown && SelectedFolder == new FolderEntry(sourceDraft.Account, "Drafts") &&
                    ReferenceEquals(sourceDraft.Account.Mailbox, sourceDraft.Mailbox))
                {
                    if (sourceDraft.Summary is { } summary && search.Text == draftQuery)
                    {
                        if (!messages.Rows.Cast<DataGridViewRow>().Any(row => row.Tag is MailSummary mail && mail.Id == summary.Id))
                        {
                            AddMessageRow(summary);
                            SortPublishedRows();
                        }
                    }
                    else
                        _ = ShowFolder(SelectedMessage, backgroundRefresh: true);
                }
            }
            string failure = $"{reason} Check Sent before retrying.";
            bool editorBusy = composeWindow is { Visible: true } || composeSession.OperationPending || settingsPage.Visible;
            bool preserved = await SaveDraftLocallyAsync(snapshot, session);
            if ((backgroundShutdown || editorBusy) && preserved)
            {
                if (!backgroundShutdown)
                    ShowComposeOperationStatus($"{subject}: {failure} A copy was saved in Local Drafts.", persistent: true);
                return;
            }
            failedSends.Enqueue((snapshot, session, failure));
            if (!backgroundShutdown)
                ShowComposeOperationStatus($"{subject}: {failure} Your draft has been kept.", persistent: true);
        }
    }

    private void OpenNewCompose(MailAccount? account = null)
    {
        account ??= SelectedFolder?.Account ?? accounts.FirstOrDefault();
        if (account is null || backgroundShutdown)
            return;
        if (composeOwner is null)
        {
            CreateReplyEditor().OpenNewCompose(account);
            return;
        }
        if (loadingComposeFiles || composeSession.OperationPending)
            return;
        PopulateSenders(account);
        (composeTo.Text, composeCc.Text, composeBcc.Text, composeSubject.Text) = ("", "", "", "");
        SetComposeBody(account);
        OpenCompose(composeTo);
    }

    private async Task OpenLocalDraftAsync()
    {
        if (FocusComposeWindow() || database is null || composeSession.LoadingDraft || composeSession.OperationPending)
            return;
        composeSession.LoadingDraft = true;
        localDrafts.Enabled = false;
        try
        {
            if (await ChooseLocalDraftAsync(database) is not { } id)
                return;
            if (LocalDraftEditor(id) is { } editorWindow)
            {
                editorWindow.FocusComposeWindow();
                return;
            }
            if (LocalDraftSending(id))
            {
                ThemedPopup.Show(this, "This draft is currently being sent.", Text);
                return;
            }
            var draft = await Task.Run(() => database.LoadLocalDraft(id));
            if (IsDisposed || settingsPage.Visible || composePage.Visible || composeSession.OperationPending)
                return;
            if (draft is null)
            {
                ThemedPopup.Show(this, "This local draft is no longer available.", Text);
                return;
            }
            var sender = accounts.FirstOrDefault(account => account.Id == draft.SenderId);
            var editor = draft.Editor;
            RestoreDraft(new ComposeDraft(sender, editor.To, editor.Cc, editor.Bcc, editor.ReplyTo,
                editor.UsesDefaultReplyTo, editor.Subject, editor.BodyRtf, editor.Signature, draft.Files,
                HtmlQuote: editor.HtmlQuote, Response: editor.Response, RequestDelivery: editor.RequestDelivery,
                RequestReadReceipt: editor.RequestReadReceipt, SubmissionId: editor.SubmissionId, DeliveryUncertain: editor.DeliveryUncertain));
            composeSession.EditingLocalDraft = id;
            if (sender is not null && draft.ServerDraftId is { } serverId &&
                draft.ServerConnectionKey is { } connectionKey && connectionKey == sender.ConnectionKey())
            {
                composeSession.LocalDraftServerLink = (sender.Id, serverId, connectionKey);
                if (sender.Mailbox is { } mailbox)
                    composeSession.EditingServerDraft = new(sender, mailbox, serverId);
            }
            OpenCompose(composeBody);
            composeStatus.Text = composeSession.DeliveryUncertain
                ? "Delivery of the previous send is uncertain. Check Sent before retrying; a retry could send a duplicate."
                : "Opened a draft saved on this computer.";
        }
        catch (OperationCanceledException) when (IsDisposed || Disposing) { }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or ArgumentException)
        {
            if (!IsDisposed)
                ThemedPopup.Show(this, "Could not open the local draft. Try again.", Text);
        }
        finally
        {
            composeSession.LoadingDraft = false;
            if (!IsDisposed)
                localDrafts.Enabled = true;
        }
    }

    private Task<bool> OpenServerDraftAsync()
    {
        if (showingCachedFolder || SelectedMessage is not { } summary || SelectedFolder is not { } folder)
            return Task.FromResult(false);
        return OpenServerDraftForEditingAsync(folder, summary);
    }

    private async Task<bool> OpenServerDraftForEditingAsync(FolderEntry folder, MailSummary summary)
    {
        if (FocusComposeWindow() || composeSession.LoadingDraft || composeSession.OperationPending ||
            folder is not { Folder: "Drafts", Account.Mailbox: { } mailbox })
            return false;
        if (sendingSessions.Any(session => session.EditingServerDraft is { } draft &&
            ReferenceEquals(draft.Mailbox, mailbox) && draft.Id == summary.Id))
        {
            ThemedPopup.Show(this, "This draft is currently being sent.", Text);
            return false;
        }
        composeSession.LoadingDraft = true;
        editDraft.Enabled = false;
        try
        {
            string key = folder.Account.ConnectionKey();
            var local = await Task.Run(() => ReadDraftEditorState(folder.Account.Id, key, summary.Id), mailboxLifetime.Token);
            var serverDraft = local is null || summary.Attachments
                ? await mailbox.LoadDraftAsync(summary.Id, mailboxLifetime.Token) : null;
            if (IsDisposed || !ReferenceEquals(folder.Account.Mailbox, mailbox) ||
                settingsPage.Visible || composePage.Visible || composeSession.OperationPending)
                return false;

            if (local is not null)
                RestoreDraft(new ComposeDraft(folder.Account, local.To, local.Cc, local.Bcc, local.ReplyTo,
                    local.UsesDefaultReplyTo, local.Subject, local.BodyRtf, local.Signature,
                    serverDraft?.Files ?? [], HtmlQuote: local.HtmlQuote, Response: local.Response,
                    RequestDelivery: local.RequestDelivery, RequestReadReceipt: local.RequestReadReceipt,
                    SubmissionId: local.SubmissionId, DeliveryUncertain: local.DeliveryUncertain));
            else
                RestoreServerDraft(folder.Account, serverDraft!);
            composeSession.EditingServerDraft = new(folder.Account, mailbox, summary.Id, summary);
            OpenCompose(composeBody);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed)
                ThemedPopup.Show(this, error is DraftSizeException ? error.Message :
                    MailOperationError(error, "Could not open the server draft for editing."), Text);
        }
        finally
        {
            composeSession.LoadingDraft = false;
            if (!IsDisposed)
                editDraft.Enabled = true;
        }
        return false;
    }

    private async Task SaveComposeDraftAsync(bool closeOnLocalFallback = true)
    {
        if (loadingComposeFiles || composeSession.OperationPending)
            return;

        var snapshot = DraftForSave(CaptureDraft());
        var quoteSource = composeSession.QuoteImageSource;
        bool showQuoteImages = ShowComposeQuoteImages;
        bool quoteResolved = false;
        var sender = snapshot.Sender;
        var mailbox = sender?.Mailbox;
        Guid? replacing = mailbox is not null && ReferenceEquals(composeSession.EditingServerDraft?.Mailbox, mailbox) ? composeSession.EditingServerDraft?.Id : null;
        var target = sender is null ? null : new FolderEntry(sender, "Drafts");
        BeginComposeOperation(SavingDraftStatus);
        await Task.Yield();

        try
        {
            if (IsDisposed || Disposing)
                return;
            bool offline = NetworkUnavailable();
            if (sender is null || mailbox is null || offline)
            {
                await SaveLocalFallbackAsync(offline
                    ? "The computer appears to be offline." : "Choose a connected account to save to a mail server.");
                return;
            }

            DraftSaveResult saved;
            MailContent content;
            try
            {
                CancelBackgroundCache(sender);
                ComposeHtmlQuote? savedQuote;
                (content, savedQuote) = await GetComposeMessageContentAsync(forDraft: true);
                snapshot = snapshot with { HtmlQuote = savedQuote };
                quoteResolved = true;
                saved = await mailbox.SaveDraftAsync(new(sender.Email.Trim(), snapshot.ReplyTo.Trim(),
                    snapshot.To, snapshot.Cc, snapshot.Subject, content.Body, content.Html, content.InlineImages,
                    Bcc: snapshot.Bcc, Files: snapshot.Files, Thread: snapshot.Response?.Thread,
                    RequestDelivery: snapshot.RequestDelivery, RequestReadReceipt: snapshot.RequestReadReceipt,
                    SenderName: sender.Name, Organisation: sender.Organisation), replacing, mailboxLifetime.Token);
            }
            catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested)
            {
                if (backgroundShutdown)
                    await SaveDraftLocallyAsync(snapshot);
                return;
            }
            catch (Exception error)
            {
                await SaveLocalFallbackAsync(MailOperationError(error, "Could not confirm a server draft save."));
                return;
            }

            if (IsDisposed)
                return;

            await RemoveLocalDraftAfterServerSuccessAsync();
            if (IsDisposed)
                return;
            if (ReferenceEquals(sender.Mailbox, mailbox))
            {
                if (database is not null && target is not null)
                {
                    string key = sender.ConnectionKey();
                    await Task.Run(() =>
                    {
                        if (saved.Replaced && replacing is { } oldId)
                            ClearDraftCache(sender.Id, key, oldId);
                        if (saved.Summary is not { } cachedDraft)
                            return;
                        if (mailbox is ServerMailbox)
                            CacheOutgoingMessage(target, key, cachedDraft, content);
                        CacheDraftEditorState(sender.Id, key, cachedDraft.Id, new DraftEditorState(snapshot.To, snapshot.Cc, snapshot.Bcc,
                            snapshot.ReplyTo, snapshot.Subject, snapshot.UsesDefaultReplyTo, snapshot.BodyRtf,
                            snapshot.Signature, snapshot.HtmlQuote, snapshot.Response, snapshot.RequestDelivery, snapshot.RequestReadReceipt,
                            snapshot.SubmissionId, snapshot.DeliveryUncertain));
                    });
                    if (IsDisposed)
                        return;
                }
                if (saved.Summary is { } summary && target is not null && ReferenceEquals(sender.Mailbox, mailbox))
                {
                    if (SelectedFolder == target && string.IsNullOrWhiteSpace(search.Text))
                    {
                        var current = SelectedMessage;
                        var rows = messages.Rows.Cast<DataGridViewRow>().Select(row => (MailSummary)row.Tag!)
                            .Where(mail => mail.Id != summary.Id && (!saved.Replaced || mail.Id != replacing));
                        RenderFolder(rows.Prepend(summary).ToArray(), current?.Id == replacing && saved.Replaced ? summary : current);
                    }
                }
                sender.CountsUpdatedAt = default;
                if (SelectedFolder == target)
                    _ = ShowFolder(SelectedMessage, refreshCounts: true, backgroundRefresh: true, prioritizeCurrentFolder: true);
            }

            FinishCompose();
            ShowComposeOperationStatus(saved.Warning ?? "Draft saved.", persistent: saved.Warning is not null);
        }
        finally
        {
            composeSession.OperationPending = false;
            if (!IsDisposed && !settingsPage.Visible)
                ReopenFailedCompose();
        }

        async Task SaveLocalFallbackAsync(string reason)
        {
            var localSnapshot = snapshot;
            if (!quoteResolved && snapshot.HtmlQuote is { } quote)
            {
                var localQuote = await Task.Run(() => BuildComposeQuote(quote, quoteSource, showQuoteImages));
                localSnapshot = snapshot with { HtmlQuote = localQuote };
            }
            bool savedLocally = await SaveDraftLocallyAsync(localSnapshot);
            if (IsDisposed)
                return;
            if (savedLocally)
            {
                if (!closeOnLocalFallback)
                {
                    composeSession.OperationFailure = $"{reason} The draft is safe on this computer. Keep editing or try Save Draft again to save it to the server.";
                    return;
                }
                FinishCompose();
                ShowComposeOperationStatus($"{reason} Draft saved on this computer. Find it under Local Drafts.", persistent: true);
            }
            else
            {
                composeSession.OperationFailure = $"{reason} Could not save the draft. Your changes are still in the editor.";
                ShowComposeOperationStatus(composeSession.OperationFailure, persistent: true);
            }
        }
    }

    private void InitializeComposePage(Font headingFont, ToolTip hints)
    {
        var heading = new Label { Text = "New Mail", Dock = DockStyle.Top, Height = 48, Font = headingFont };
        var addressHelp = new Label
        {
            Text = "Separate multiple addresses with a semi-colon ; or comma ,",
            Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 9),
            Font = new Font(Font, FontStyle.Italic)
        };
        var helpFont = addressHelp.Font;
        addressHelp.Disposed += (_, _) => helpFont.Dispose();
        var formScroll = new Panel
        {
            Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 0, LogicalToDeviceUnits(8), 0)
        };
        var fields = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2
        };
        var editorRow = new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(ComposePaneHeight) + 12);
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        // Keep the heading and address guidance in the same scrolling content as the fields.
        heading.Margin = addressHelp.Margin = Padding.Empty;
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute, heading.Height));
        fields.Controls.Add(heading, 0, fields.RowCount++);
        fields.SetColumnSpan(heading, 2);
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(addressHelp, 0, fields.RowCount++);
        fields.SetColumnSpan(addressHelp, 2);

        AddFormattingButton("B", "Bold", FontStyle.Bold, () => composeBody.HasFormat(MailBodyEditor.Format.Bold),
            () => composeBody.ToggleFormat(MailBodyEditor.Format.Bold));
        AddFormattingButton("I", "Italic", FontStyle.Italic, () => composeBody.HasFormat(MailBodyEditor.Format.Italic),
            () => composeBody.ToggleFormat(MailBodyEditor.Format.Italic));
        AddFormattingButton("U", "Underline", FontStyle.Underline, () => composeBody.HasFormat(MailBodyEditor.Format.Underline),
            () => composeBody.ToggleFormat(MailBodyEditor.Format.Underline));
        AddFormattingAction("Link", "Insert or edit link (Ctrl+K)", composeBody.EditLink);
        AddFormattingAction("Unlink", "Remove link (Ctrl+Shift+K)", composeBody.RemoveLink);
        AddFormattingButton("", "Bullets", FontStyle.Regular, () => composeBody.SelectionBullet,
            () => composeBody.SelectionBullet = !composeBody.SelectionBullet, ToolbarIcon.BulletedList);
        AddFormattingButton("", "Numbered list", FontStyle.Regular, composeBody.HasNumberedList,
            composeBody.ToggleNumberedList, ToolbarIcon.NumberedList);
        AddFormattingAction("", "Font color", () =>
        {
            Color selected = composeBody.SelectionColor;
            using var picker = new ColorDialog { Color = selected.IsEmpty ? composeBody.ForeColor : selected, FullOpen = true };
            if (picker.ShowDialog(ComposeDialogOwner) == DialogResult.OK)
                composeBody.SelectionColor = picker.Color;
        }, ToolbarIcon.Palette);
        AddFormattingAction("↑", "Increase font size", () => composeBody.ChangeFontSize(1));
        AddFormattingAction("↓", "Decrease font size", () => composeBody.ChangeFontSize(-1));
        AddFormattingAction("Reset", "Reset formatting", composeBody.ResetFormatting);
        AddFormattingAction("Check", "Spelling and grammar (F7)", composeBody.ShowProofing);
        AddFormattingAction("Expand", "Expand editor to full screen", ExpandComposeEditor);

        void AddFormattingButton(string glyph, string label, FontStyle style, Func<bool> isActive, Action toggle,
            ToolbarIcon? icon = null)
        {
            var glyphFont = new Font(Font, style);
            var button = new CheckBox
            {
                Text = glyph, Font = glyphFont, Tag = icon,
                Appearance = Appearance.Button, AutoCheck = false, FlatStyle = FlatStyle.Flat
            };
            button.Disposed += (_, _) => glyphFont.Dispose();
            button.Click += (_, _) =>
            {
                composeBody.Focus();
                toggle();
                button.Checked = isActive();
            };
            composeBody.SelectionChanged += (_, _) => button.Checked = isActive();
            AddToolbarButton(button, label);
        }

        void AddFormattingAction(string glyph, string label, Action action, ToolbarIcon? icon = null)
        {
            var button = new Button { Text = glyph, Tag = icon };
            button.Click += (_, _) =>
            {
                composeBody.Focus();
                action();
            };
            AddToolbarButton(button, label);
            if (glyph == "Check")
                _ = new ComposeProofingIndicator(composeBody, button, hints);
            if (glyph == "Expand")
            {
                expandComposeButton = button;
                composeToolbarHints = hints;
            }
        }

        void AddToolbarButton(ButtonBase button, string label)
        {
            button.AccessibleName = label;
            button.Margin = new Padding(0, 0, 6, 3);
            button.FontChanged += (_, _) => FitLabel();
            button.TextChanged += (_, _) => FitLabel();
            hints.SetToolTip(button, label);
            composeFormatting.Controls.Add(button);
            FitLabel();

            void FitLabel()
            {
                button.AutoSize = false;
                button.Size = new Size(
                    Math.Max(34, TextRenderer.MeasureText(button.Text, button.Font).Width + 16),
                    Math.Max(26, TextRenderer.MeasureText("Ag", Font).Height + 8));
            }
        }

        var receiptOptions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        receiptOptions.Controls.AddRange([requestDelivery, requestReadReceipt]);
        var receiptHelp = new Label
        {
            Text = "Not all email clients or servers support delivery notifications and read receipts.",
            AutoSize = true, Margin = new Padding(3, 3, 3, 6), MaximumSize = new Size(500, 0)
        };
        receiptOptions.SetFlowBreak(requestReadReceipt, true);
        receiptOptions.Controls.Add(receiptHelp);
        receiptOptions.SizeChanged += (_, _) => receiptHelp.MaximumSize =
            new Size(Math.Max(1, receiptOptions.ClientSize.Width - receiptHelp.Margin.Horizontal), 0);
        hints.SetToolTip(requestDelivery, "Ask the outgoing server for delivery, delay and failure notifications. Requires server support.");
        hints.SetToolTip(requestReadReceipt, "Ask recipients for a read receipt. They can decline or ignore the request.");

        var addressDetailRows = new List<(RowStyle Style, Control Label, Control Field)>();
        var moreRow = new RowStyle(SizeType.AutoSize);
        foreach (var field in new Control[] { composeTo, composeCc, composeFrom, composeBcc, composeReplyTo, composeSubject, composeBody })
        {
            if (field == composeFrom)
            {
                fields.RowStyles.Add(moreRow);
                fields.Controls.Add(composeAddressDetails, 1, fields.RowCount++);
            }
            if (field == composeSubject)
            {
                var receiptRow = new RowStyle(SizeType.AutoSize);
                var receiptLabel = new Label { Text = "Notifications", AutoSize = true, Margin = new Padding(0, 6, 16, 0) };
                fields.RowStyles.Add(receiptRow);
                fields.Controls.Add(receiptLabel, 0, fields.RowCount);
                fields.Controls.Add(receiptOptions, 1, fields.RowCount++);
                addressDetailRows.Add((receiptRow, receiptLabel, receiptOptions));
            }
            if (field == composeBody)
            {
                fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                fields.Controls.Add(CreateActionRow(copy: true), 1, fields.RowCount++);
                fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                fields.Controls.Add(composeAttachmentPanel, 1, fields.RowCount++);
                fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                fields.Controls.Add(composeFormatting, 1, fields.RowCount++);
            }
            int row = fields.RowCount++;
            var rowStyle = field == composeBody
                ? editorRow
                : new RowStyle(SizeType.AutoSize);
            fields.RowStyles.Add(rowStyle);
            var label = new Label
            {
                Text = field.AccessibleName, AutoSize = true,
                Margin = new Padding(0, 6, 16, 0)
            };
            fields.Controls.Add(label, 0, row);
            var fieldFrame = field switch
            {
                TextBox address when address != composeSubject => CreateWrappingAddressField(address),
                TextBoxBase input => CreateTextField(input),
                WrappingAddressSelector selector => CreateAddressSelectorFrame(selector),
                _ => field
            };
            fieldFrame.Margin = new Padding(0, 3, 0, 9);
            fields.Controls.Add(fieldFrame, 1, row);
            if (field == composeBody)
            {
                composeQuoteHost.Margin = fieldFrame.Margin;
                composeQuoteHost.Controls.Add(composeQuoteFallback);
                var quoteMenu = new ContextMenuStrip();
                quoteMenu.Items.Add("Copy", null, (_, _) => composeQuoteFallback.Copy());
                quoteMenu.Items.Add("Find...", null, (_, _) => composeQuoteFallback.ShowFind());
                composeQuoteFallback.ContextMenuStrip = quoteMenu;
                composeQuoteFallback.Disposed += (_, _) => quoteMenu.Dispose();
                var quoteActions = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
                };
                quoteActions.Controls.Add(showComposeQuoteImages);
                composeQuoteHost.Controls.Add(quoteActions);
                showComposeQuoteImages.Click += (_, _) =>
                {
                    composeSession.ShowQuoteImages = true;
                    DisplayComposeQuote(preserveDisplay: true);
                };
                fields.RowStyles.Add(composeQuoteRow);
                composeQuoteLabel.Margin = label.Margin;
                fields.Controls.Add(composeQuoteLabel, 0, fields.RowCount);
                fields.Controls.Add(composeQuoteHost, 1, fields.RowCount++);
            }
            if (field == composeFrom || field == composeBcc || field == composeReplyTo)
                addressDetailRows.Add((rowStyle, label, fieldFrame));
        }
        composeAddressDetails.CheckedChanged += (_, _) => UpdateAddressDetails();
        composeFrom.SelectedIndexChanged += (_, _) => UpdateAddressDetails(focus: false);
        UpdateAddressDetails();

        void UpdateAddressDetails(bool focus = true)
        {
            bool expanded = composeAddressDetails.Checked;
            fields.SuspendLayout();
            moreRow.SizeType = expanded ? SizeType.Absolute : SizeType.AutoSize;
            moreRow.Height = 0;
            composeAddressDetails.Visible = !expanded;
            foreach (var (style, label, field) in addressDetailRows)
            {
                bool visible = expanded && (!field.Contains(composeFrom) || composeFrom.Items.Count > 1);
                style.SizeType = visible ? SizeType.AutoSize : SizeType.Absolute;
                style.Height = 0;
                label.Visible = field.Visible = visible;
            }
            fields.ResumeLayout();
            if (expanded && focus)
                composeBcc.Focus();
        }

        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var actions = CreateActionRow(copy: false);
        fields.Controls.Add(actions, 1, fields.RowCount++);
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(composeAutoSaveStatus, 1, fields.RowCount++);
        composeStatus.TextChanged += (_, _) => composeStatus.Visible = composeStatus.Text.Length > 0;
        composePage.ClientSizeChanged += (_, _) => composeStatus.MaximumSize =
            new Size(Math.Max(1, composePage.ClientSize.Width - composePage.Padding.Horizontal), 0);
        formScroll.Controls.Add(fields);
        bool fittingEditor = false;
        fields.Layout += (_, _) => FitEditorHeight();
        formScroll.ClientSizeChanged += (_, _) => FitEditorHeight();

        void FitEditorHeight()
        {
            if (fittingEditor || expandedComposeEditor is not null || !composePage.Visible)
                return;
            fittingEditor = true;
            try
            {
                int editorIndex = fields.GetRow(composeBody.Parent!);
                var heights = fields.GetRowHeights();
                if (editorIndex < 0 || editorIndex >= heights.Length)
                    return;
                int otherHeight = heights.Sum() - heights[editorIndex] + fields.Padding.Vertical;
                int height = Math.Max(LogicalToDeviceUnits(ComposePaneHeight) + composeBody.Parent!.Margin.Vertical,
                    formScroll.ClientSize.Height - otherHeight);
                if ((int)editorRow.Height != height)
                    editorRow.Height = height;
            }
            finally { fittingEditor = false; }
        }

        composePage.Controls.Add(formScroll);
        composePage.Controls.Add(composeStatus);
        if (database is not null)
        {
            recipientAutocomplete = new RecipientAutocomplete(composePage, database, composeTo, composeCc, composeBcc);
            recipientAutocomplete.AddContactHint(composeReplyTo);
            recipientAutocomplete.AddContactHint(composeFrom);
        }

        FlowLayoutPanel CreateActionRow(bool copy)
        {
            var row = new FlowLayoutPanel
            {
                AutoSize = true, Dock = DockStyle.Fill,
                Margin = copy ? new Padding(0, 0, 0, 9) : Padding.Empty
            };
            AddButton(backFromCompose, new Padding(0, 0, 8, 0));
            AddButton(saveDraft, new Padding(0, 0, 8, 0));
            var discardQuote = new Button
            {
                Text = "Discard Quote", AutoSize = true, Visible = false,
                FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 8, 0)
            };
            discardQuote.Click += (_, _) => DiscardComposeQuote();
            discardQuoteButtons.Add(discardQuote);
            row.Controls.Add(discardQuote);
            if (copy)
            {
                AddButton(attachFiles, Padding.Empty);
                row.Controls.Add(new Label
                {
                    Text = "·", AutoSize = true, Anchor = AnchorStyles.None,
                    Margin = new Padding(8, 0, 8, 0), AccessibleRole = AccessibleRole.Separator
                });
                AddButton(sendMail, Padding.Empty);
            }
            return row;

            void AddButton(Button original, Padding margin)
            {
                Button button = original;
                if (copy && original != attachFiles && original != sendMail)
                {
                    button = new Button
                    {
                        Text = original.Text, AutoSize = true, FlatStyle = original.FlatStyle,
                        Padding = original.Padding, Tag = original.Tag, Enabled = original.Enabled
                    };
                    button.Click += (_, _) => original.PerformClick();
                    original.EnabledChanged += (_, _) => button.Enabled = original.Enabled;
                    composeActionCopies.Add(button);
                }
                button.Margin = margin;
                row.Controls.Add(button);
            }
        }
    }

    private static Panel CreateWrappingAddressField(TextBox input)
    {
        input.Multiline = true;
        input.WordWrap = true;
        var frame = CreateTextField(input);
        frame.Dock = DockStyle.Top;
        // Keep the native editor inside the padding even while hidden rows are
        // being restored. Fill docking can temporarily extend it over the frame.
        input.Dock = DockStyle.Top;
        input.AutoSize = false;
        input.TextChanged += (_, _) => ResizeField();
        input.FontChanged += (_, _) => ResizeField();
        input.SizeChanged += (_, _) => ResizeField();
        input.VisibleChanged += (_, _) => ResizeField();
        ResizeField();
        return frame;

        void ResizeField()
        {
            if (input.Width <= 0)
                return;
            int lines = Math.Max(1, input.GetLineFromCharIndex(input.TextLength) + 1);
            int editorHeight = Math.Max(input.PreferredHeight, input.Font.Height) +
                (lines - 1) * input.Font.Height;
            int height = editorHeight + frame.Padding.Vertical + 2;
            if (input.Height != editorHeight)
                input.Height = editorHeight;
            // Hidden address rows can be laid out at zero height. Reserve the full
            // editor and padding when they return so the next row cannot clip the border.
            frame.MinimumSize = new Size(0, height);
            frame.Height = height;
            frame.Invalidate();
        }
    }

    private static Panel CreateAddressSelectorFrame(WrappingAddressSelector selector)
    {
        var frame = new Panel { Dock = DockStyle.Top, Height = selector.Height };
        frame.Controls.Add(selector);
        selector.SizeChanged += (_, _) => frame.Height = selector.Height;
        return frame;
    }

    private Task<(MailContent Content, ComposeHtmlQuote? Quote)> GetComposeMessageContentAsync(bool forDraft = false)
    {
        string rtf = composeBody.Rtf ?? "";
        string body = composeBody.GetVisibleText();
        var original = composeSession.HtmlQuote;
        var source = composeSession.QuoteImageSource;
        bool showImages = ShowComposeQuoteImages;
        return Task.Run(() =>
        {
            var reply = MailBodyEditor.GetMessageContent(rtf, body);
            var quote = original is null ? null : BuildComposeQuote(original, source, showImages);
            return (quote?.WithReply(reply, forDraft) ?? reply, quote);
        }, mailboxLifetime.Token);
    }

    private void RefreshComposeQuoteSource(MailSummary mail, MailContent content)
    {
        if (composeWindow is not { Visible: true } || composeSession.QuoteImageSource is not { } source ||
            composeSession.Response is not { } response || response.MessageId != mail.Id ||
            SelectedFolder is not { } folder || response.AccountId != folder.Account.Id ||
            response.Folder != folder.Folder || response.ConnectionKey != folder.Account.ConnectionKey() ||
            string.IsNullOrEmpty(content.Html) || content.PreviewTooLarge ||
            content.InlineImages is null && source.Message.InlineImages is not null)
            return;

        composeSession.QuoteImageSource = (source.Header, content);
        if (ShowComposeQuoteImages)
            DisplayComposeQuote();
    }

    private bool ShowComposeQuoteImages =>
        composeSession.QuoteImageSource is not null &&
        (composeSession.ShowQuoteImages || automaticRemoteContent.Checked);

    private static ComposeHtmlQuote BuildComposeQuote(ComposeHtmlQuote quote,
        (string Header, MailContent Message)? source, bool showImages, bool allowRemoteContent = false) =>
        source is { } original
            ? ComposeHtmlQuote.Create(original.Header, original.Message, includeImages: showImages,
                approvedImage: url => quote.Images.FirstOrDefault(image => image.ContentLocation == url),
                allowRemoteContent: showImages && allowRemoteContent)
            : quote;

    private void SetComposeQuoteVisible(bool visible)
    {
        composeQuoteRow.Height = visible ? LogicalToDeviceUnits(ComposePaneHeight) + composeQuoteHost.Margin.Vertical : 0;
        composeQuoteLabel.Visible = composeQuoteHost.Visible = visible;
    }

    private void DisplayComposeQuote(bool preserveDisplay = false)
    {
        if (composeSession.HtmlQuote is not { } quote)
        {
            SetComposeQuoteVisible(false);
            return;
        }

        int attempt = ++composeQuoteDisplayAttempt;
        var source = composeSession.QuoteImageSource;
        bool showImages = ShowComposeQuoteImages;
        bool keepPreview = preserveDisplay && composeQuotePreview is { IsShowingDocument: true };
        if (!keepPreview)
            showComposeQuoteImages.Visible = !showImages && source is not null;
        var displayQuote = BuildComposeQuote(quote, source, showImages, allowRemoteContent: true);
        var quotedContent = new MailContent(displayQuote.Body, Html: displayQuote.HtmlForPreview(), InlineImages: displayQuote.Images);
        bool showInline = source is null || showImages;
        if (!preserveDisplay && composeQuotePreview is { IsShowingDocument: true } &&
            renderedComposeQuote is { } rendered && rendered.Remote == showImages && rendered.Inline == showInline &&
            rendered.Content.Html == quotedContent.Html &&
            (rendered.Content.InlineImages ?? []).SequenceEqual(quotedContent.InlineImages ?? []))
        {
            SetComposeQuoteVisible(true);
            return;
        }
        if (!keepPreview)
        {
            composeQuotePreview?.ClearDisplay();
            // Avoid briefly painting the plain-text quote in a different layout
            // before the HTML preview is ready. Keep it available on failure.
            composeQuoteFallback.Clear();
            composeQuoteFallback.Show();
        }
        SetComposeQuoteVisible(true);
        if (composeQuotePreview is null)
        {
            composeQuotePreview = new HtmlMailPreview
            {
                Dock = DockStyle.Fill, Visible = false, AccessibleName = "Original HTML message"
            };
            composeQuotePreview.OpenMailtoRequested += OpenMailto;
            composeQuotePreview.PreviewPointerPressed += (_, _) => CloseMoveMenu();
            composeQuotePreview.ApplyScrollbarTheme(darkTitleBar);
            composeQuoteHost.Controls.Add(composeQuotePreview);
            composeQuotePreview.BringToFront();
        }
        _ = ShowQuoteAsync();

        async Task ShowQuoteAsync()
        {
            bool loaded = await composeQuotePreview.DisplayAsync(quotedContent, showRemoteImages: showImages,
                showInlineImages: showInline, preserveDisplay: keepPreview);
            if (attempt != composeQuoteDisplayAttempt || !ReferenceEquals(composeSession.HtmlQuote, quote) || !composePage.Visible)
                return;
            if (loaded)
            {
                renderedComposeQuote = (quotedContent, showImages, showInline);
                composeQuoteFallback.Hide();
                showComposeQuoteImages.Visible = !showImages && source is not null;
            }
            else
            {
                composeQuoteFallback.Text = quote.Body;
                composeQuoteFallback.Show();
                if (showImages)
                    showComposeQuoteImages.Show();
            }
        }
    }

    private DraftEditorState? ReadDraftEditorState(Guid account, string key, Guid draft)
    {
        try
        {
            return database?.LoadDraftEditorState(account, key, draft);
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private void CacheDraftEditorState(Guid account, string key, Guid draft, DraftEditorState state)
    {
        try
        {
            database?.SaveDraftEditorState(account, key, draft, state);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // The server's draft remains available if the local editor snapshot cannot be saved.
        }
    }

    private void ClearDraftCache(Guid account, string key, Guid draft)
    {
        try
        {
            database?.RemoveMessageCaches(account, "Drafts", key, [draft]);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
    }

    private async Task<bool> RemoveDraftAfterSend(EditingDraft draft, ComposeDraft snapshot)
    {
        if (!ReferenceEquals(draft.Account.Mailbox, draft.Mailbox))
            return false;
        var entry = new FolderEntry(draft.Account, "Drafts");
        var visible = SelectedFolder == entry ? messages.Rows.Cast<DataGridViewRow>()
            .Select(row => row.Tag).OfType<MailSummary>().FirstOrDefault(mail => mail.Id == draft.Id) : null;
        var summary = visible ?? draft.Summary;
        if (summary is null && database is not null)
        {
            try { summary = database.LoadFolderCache(draft.Account.Id, "Drafts", draft.Account.ConnectionKey())
                .FirstOrDefault(mail => mail.Id == draft.Id); }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
        }
        summary ??= new MailSummary(draft.Id, "Drafts", false, false, snapshot.Files.Count > 0,
            snapshot.Subject, "", DateTime.Now, draft.Account.Email, snapshot.To, snapshot.Cc, snapshot.ReplyTo,
            BccAddresses: snapshot.Bcc);
        return await ChangeMessageFolderAsync(entry, [draft.Id], "Trash", deleting: true, sentDraft: summary);
    }

    private void CacheRecipientAddresses(Guid account, string key, string to, string cc, string bcc)
    {
        if (database is null)
            return;
        try
        {
            database.SaveKnownAddresses(account, key, [to, cc, bcc]);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Delivery succeeded even if the suggestion cache could not be updated.
        }
    }

    private void CacheOutgoingMessage(FolderEntry folder, string key, MailSummary summary, MailContent content)
    {
        if (database is null || folder.Folder is not { } name)
            return;

        string? revision = ReadFolderCacheRevision(folder.Account.Id, name);
        var cached = ReadCachedFolder(folder, name, key);
        var rows = cached.Where(mail => mail.Id != summary.Id).Append(summary).ToArray();
        WriteCachedFolder(folder, name, key, rows, onlyIfUnchanged: true, expectedRevision: revision);
        WriteCachedBody(folder.Account, summary, key, content);
    }

    private async Task MarkOriginalResponseAsync(ResponseOrigin response)
    {
        var account = accounts.FirstOrDefault(account => account.Id == response.AccountId &&
            account.ConnectionKey() == response.ConnectionKey);
        if (account?.Mailbox is not ServerMailbox mailbox)
            return;

        try
        {
            bool marked = false;
            if (!await RunMessageFlagOperationAsync(mailbox, response.MessageId,
                async () => marked = await mailbox.MarkResponseAsync(response, mailboxLifetime.Token)) || !marked || IsDisposed)
                return;

            if (SelectedFolder == new FolderEntry(account, response.Folder) && ReferenceEquals(account.Mailbox, mailbox))
            {
                foreach (DataGridViewRow row in messages.Rows)
                {
                    if (row.Tag is not MailSummary mail || mail.Id != response.MessageId)
                        continue;
                    var updated = response.IsReply ? mail with { Replied = true } : mail with { Forwarded = true };
                    row.Tag = updated;
                    row.Cells[3].Value = GridSubject(updated);
                    break;
                }
            }

            if (database is { } store)
                await Task.Run(() => store.UpdateCachedResponseFlag(response));
        }
        catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Could not mark the original message ({error.GetType().Name}).");
        }
    }
}
