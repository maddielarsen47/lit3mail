namespace Lit3Mail;

public partial class MailForm
{
    private readonly Button popOutPreview = new()
    {
        AccessibleName = "Open email in a new window", Tag = ToolbarIcon.PopOut,
        Dock = DockStyle.Right, Width = 28, FlatStyle = FlatStyle.Flat,
        UseVisualStyleBackColor = false, Margin = Padding.Empty, Enabled = false
    };
    private readonly HashSet<PreviewWindow> previewWindows = [];
    private Point? nextPreviewLocation;

    private void ClosePreviewWindows()
    {
        foreach (var window in previewWindows.ToArray())
            window.Dispose();
        previewWindows.Clear();
        nextPreviewLocation = null;
    }

    private void PopOutPreview(MailSummary? message = null, MailContent? fileContent = null, byte[]? originalEml = null)
        => OpenPreviewWindow(message ?? PreviewMessage, fileContent, originalEml);

    private void OpenPreviewWindow(MailSummary? mail, MailContent? fileContent = null, byte[]? originalEml = null,
        FolderEntry? searchFolder = null)
    {
        if (mail is null || backgroundShutdown)
            return;

        // Capture the message, account, content and permissions before selection changes.
        var entry = fileContent is null ? searchFolder ?? SelectedFolder : null;
        var mailbox = openedEml?.Id == mail.Id ? null : entry?.Account.Mailbox;
        var content = fileContent ?? (entry == SelectedFolder && PreviewMessage?.Id == mail.Id ? previewContent : null);
        string? connectionKey = database is not null && entry is not null && openedEml?.Id != mail.Id &&
            (mailbox is ServerMailbox || mailbox is null) ? entry.Account.ConnectionKey() : null;
        bool canLoad = mailbox is not null && !NetworkUnavailable() && (searchFolder is not null || !showingCachedFolder ||
            mailbox is ServerMailbox server && server.KnowsMessage(mail.Id));
        bool showImages = searchFolder is null ? ShouldShowRemoteContent(mail.Id) :
            preferredAutomaticRemoteContent && !MailFolders.IsSpamFolder(
                searchFolder.Account.Counts.GetValueOrDefault(mail.Folder)?.LabelName ?? mail.Folder);
        var window = new PreviewWindow(mail, LoadContent, mailbox, showImages,
            mailboxLifetime.Token, entry is not null && openedEml?.Id != mail.Id,
            entry?.Folder == "Drafts", CanMarkNotSpam(entry), RunAction, CloseMoveMenu, OpenAttachmentFileAsync,
            owner => ShowMessageProtocolsAsync(mail, entry?.Account, owner, owner.Content),
            owner => originalEml is not null || entry is not null && ReferenceEquals(entry.Account.Mailbox, mailbox)
                ? ExportMessagesAsync(true, entry, mail, owner, originalEml) : Task.CompletedTask,
            WithTooltipContacts(mail, entry?.Account).ContactToolTip, OpenMailto, originalEml, canLoad,
            entry?.Account.ResolvedPaperclips.TryGetValue(mail.Id, out bool found) == true && found,
            (hasFiles, unpacked) =>
            {
                if (entry is not null)
                    UpdatePaperclip(entry.Account, mail.Id, hasFiles, unpacked ? mail.Folder : null);
            },
            (owner, unsubscribe, receipt) =>
            {
                var details = mail.Protocols ?? new MessageProtocolDetails(null, null, [], [], false, null, null, false);
                unsubscribe.Visible = unsubscribe.Enabled = details.UnsubscribeLinks.Length > 0;
                receipt.Visible = receipt.Enabled = details.ReadReceiptTarget() is not null &&
                    entry?.Account.Mailbox is ServerMailbox && database is not null;
                BindMessageProtocolActions(owner, mail, entry?.Account, () => details, unsubscribe, receipt, closeOnMailto: false);
            })
        {
            Icon = Icon, Font = Font, BackColor = preview.BackColor, ForeColor = previewSubject.ForeColor
        };
        var area = Screen.FromControl(this).WorkingArea;
        window.Size = new Size(Math.Min(window.Width, area.Width), Math.Min(window.Height, area.Height));
        int step = LogicalToDeviceUnits(28);
        var location = previewWindows.Count > 0 && nextPreviewLocation is { } next
            ? next : new Point(area.Left + (area.Width - window.Width) / 2,
                area.Top + (area.Height - window.Height) / 2);
        if (location.X + window.Width > area.Right)
            location.X = area.Left;
        if (location.Y + window.Height > area.Bottom)
            location.Y = area.Top;
        location.X = Math.Max(area.Left, location.X);
        location.Y = Math.Max(area.Top, location.Y);
        window.StartPosition = FormStartPosition.Manual;
        window.Location = location;
        nextPreviewLocation = new Point(location.X + step, location.Y + step);
        previewWindows.Add(window);
        window.Activated += async (_, _) =>
        {
            OnMailWindowActivated();
            await DismissMailRemindersAsync();
        };
        window.Deactivate += (_, _) => CheckMailWindowFocus();
        window.Disposed += (_, _) => previewWindows.Remove(window);
        window.ApplyTheme(this);
        // An owned window would minimize with the mail list and bring it forward on activation.
        window.Show();

        async Task RunAction(string action, PreviewWindow source)
        {
            if (entry is null || !ReferenceEquals(entry.Account.Mailbox, mailbox))
                return;
            try
            {
                if (action is "Reply" or "Reply All" or "Forward" && source.Content is { } body)
                {
                    await OpenResponseAsync(action != "Forward", action == "Reply All",
                        entry, mail, body, source.AllowsImages);
                    return;
                }
                if (action == "Edit Draft")
                {
                    // Open this preview's captured draft directly. Refreshing the main
                    // selection first can race with the folder's initial server reload.
                    if (await OpenServerDraftForEditingAsync(entry, mail) && !source.IsDisposed)
                        source.Close();
                    return;
                }
                // Existing mail actions use the main selection. Resolve this window's
                // captured message first, and never fall back to another selected email.
                bool reload = SelectedFolder != entry || search.TextLength > 0;
                if (search.TextLength > 0)
                {
                    bool previous = suppressSearchReload;
                    suppressSearchReload = true;
                    try { search.Clear(); }
                    finally { suppressSearchReload = previous; }
                }
                if (SelectedFolder != entry)
                {
                    var target = folders.Items.OfType<FolderEntry>().FirstOrDefault(item => item == entry);
                    if (target is null)
                        return;
                    folders.SelectedItem = target;
                }
                if (reload)
                    await ShowFolder(mail);
                if (source.IsDisposed)
                    return;
                var row = messages.Rows.Cast<DataGridViewRow>()
                    .FirstOrDefault(item => item.Tag is MailSummary summary && summary.Id == mail.Id);
                if (SelectedFolder != entry || row is null)
                {
                    ThemedPopup.Show(source, "This email is no longer available in its original folder.", Text);
                    return;
                }
                messages.ClearSelection();
                messages.CurrentCell = row.Cells[3];
                row.Selected = true;
                await SelectCurrentMessage();
                if (source.IsDisposed || SelectedFolder != entry || SelectedMessage?.Id != mail.Id ||
                    !ReferenceEquals(entry.Account.Mailbox, mailbox))
                    return;
                switch (action)
                {
                    case "Not spam":
                        if (CanMarkNotSpam(entry) && !NetworkUnavailable() &&
                            await ChangeMessageFolderAsync(entry, [mail.Id], "Inbox", deleting: false) && !source.IsDisposed)
                            source.Close();
                        break;
                    case "Delete": await DeleteSelectedMessages(); break;
                    case "Move":
                        var menu = new ContextMenuStrip();
                        menu.Closed += (_, _) => source.PostIfHandleAvailable(menu.Dispose);
                        ShowMoveMenu(menu, source.MoveButton);
                        break;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!source.IsDisposed)
                    ThemedPopup.Show(source, MailOperationError(error, "Could not complete the email action."), Text);
            }
        }

        async Task<MailContent> LoadContent(CancellationToken token)
        {
            if (content is not null)
            {
                var snapshot = content;
                content = null;
                return snapshot;
            }
            MailContent? cached = null;
            if (connectionKey is not null && entry is not null)
            {
                try
                {
                    cached = await Task.Run(() => database!.LoadMessageBody(
                        entry.Account.Id, mail.Folder, connectionKey, mail.Id), token);
                }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }
            if (cached is not null && (cached.InlineImages is not null || !canLoad))
                return cached;
            if (canLoad && mailbox is not null)
            {
                try
                {
                    var downloaded = await mailbox.LoadContentAsync(mail.Id, token);
                    if (connectionKey is not null && entry is not null && !downloaded.PreviewTooLarge)
                        _ = SaveOpenedPreviewAsync(entry.Account, mail, connectionKey, downloaded);
                    return downloaded;
                }
                catch (Exception) when (!token.IsCancellationRequested && cached is not null) { return cached; }
            }
            return cached ?? new MailContent("This message body is not saved on this computer. Connect to the mail server to read it.");
        }
    }

    private sealed class PreviewWindow : Form
    {
        private readonly CancellationTokenSource lifetime;
        private readonly CancellationToken loadToken;
        private HtmlMailPreview html = new() { Dock = DockStyle.Fill, AccessibleName = "HTML email body" };
        private readonly PaddedMailBody body = new()
        {
            Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None,
            DetectUrls = true, Text = "Loading mail...", AccessibleName = "Email body"
        };
        private readonly Button images = new()
        {
            Text = "⚠ Load remote content", AccessibleName = "Load remote content", AutoSize = true, Visible = false,
            AccessibleDescription = "Load external images, stylesheets and fonts for this message. This may reveal your IP address and confirm that you opened the email."
        };
        private readonly Button retryPreview = new() { Text = "Retry preview", AutoSize = true, Visible = false };
        private readonly Action dismissMoveMenu;
        private readonly FlowLayoutPanel actions = new() { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        public Button MoveButton { get; } = new() { Text = "Move...", AutoSize = true };
        private readonly ComboBox attachments = new()
        {
            Width = 240, DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat, DrawMode = DrawMode.OwnerDrawFixed,
            DisplayMember = nameof(MailAttachmentInfo.FileName), AccessibleName = "Received attachments"
        };
        private readonly Button save = new() { Text = "Save As...", AutoSize = true };
        private readonly Button open = new() { Text = "Open", AutoSize = true };
        private readonly Button saveAll = new() { Text = "Save All...", AutoSize = true };
        private readonly Label attachmentStatus = new() { AutoSize = true, Visible = false };
        private readonly Button retryAttachments = new() { Text = "Retry attachments", AutoSize = true, Visible = false };
        private readonly List<string> openedFiles = [];
        private readonly FlowLayoutPanel files = new() { Dock = DockStyle.Top, AutoSize = true, Visible = false };
        private MailContent? content;
        public MailContent? Content => content;
        public bool AllowsImages => showImages;
        private readonly Func<Task> saveEmail;
        private readonly Action<string> openMailto;
        private bool showImages;
        private int displayAttempt;

        public PreviewWindow(MailSummary mail, Func<CancellationToken, Task<MailContent>> load,
            IMailbox? mailbox, bool allowImages, CancellationToken token, bool serverMessage,
            bool draft, bool canMarkNotSpam, Func<string, PreviewWindow, Task> runAction, Action dismissMoveMenu,
            Func<string, Task> openAttachmentFile, Func<PreviewWindow, Task> showProtocols,
            Func<IWin32Window, Task> exportEmail, string contactToolTip, Action<string> openMailto,
            byte[]? originalEml, bool canLoad, bool hasUnpackedFiles, Action<bool, bool> updatePaperclip, Action<Form, Button, Button> configureProtocolActions)
        {
            this.dismissMoveMenu = dismissMoveMenu;
            this.openMailto = openMailto;
            body.OpenMailtoRequested += openMailto;
            html.OpenMailtoRequested += openMailto;
            saveEmail = () => exportEmail(this);
            html.SaveEmailRequested += async (_, _) => await saveEmail();
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            loadToken = lifetime.Token;
            html.PreviewPointerPressed += (_, _) => dismissMoveMenu();
            showImages = allowImages;
            var hints = new ToolTip();
            hints.SetToolTip(images, images.AccessibleDescription);
            Disposed += (_, _) => hints.Dispose();
            Text = mail.Subject + " — Lit3Mail";
            ClientSize = new Size(900, 680);
            MinimumSize = new Size(480, 360);
            Padding = new Padding(20, 12, 20, 12);
            var subject = new PreviewHeaderTextBox
            {
                Text = mail.Subject, AccessibleName = "Subject", Dock = DockStyle.Top,
                Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, AutoSize = false,
                TabStop = false
            };
            var subjectFont = new Font("Segoe UI", 18, FontStyle.Bold);
            subject.Font = subjectFont;
            var details = new PreviewHeaderTextBox
            {
                Text = MessagePreviewDetails(mail, !serverMessage && mail.Attachments), AccessibleName = "Message addresses and details",
                Dock = DockStyle.Top, Multiline = true, ReadOnly = true,
                BorderStyle = BorderStyle.None, AutoSize = false, TabStop = false
            };
            details.SetContactToolTip(contactToolTip);
            var protocolDetails = new Button { Tag = ToolbarIcon.Info, AccessibleName = "Message details", AutoSize = true };
            void FitDetailsButton() => protocolDetails.MinimumSize =
                new Size(protocolDetails.MinimumSize.Width, MoveButton.Height);
            MoveButton.SizeChanged += (_, _) => FitDetailsButton();
            FitDetailsButton();
            hints.SetToolTip(protocolDetails, "Message details");
            foreach (string name in new[] { "Edit Draft", "Reply", "Reply All", "Forward", "Not spam", "Move", "Delete" })
            {
                var button = name == "Move" ? MoveButton : new Button
                {
                    Text = name == "Delete" ? "🗑 Delete" : name, AccessibleName = name, AutoSize = true
                };
                button.Enabled = false;
                button.Tag = name;
                button.Visible = name switch { "Edit Draft" => draft, "Not spam" => canMarkNotSpam, _ => true };
                button.Click += async (_, _) =>
                {
                    // Disabling a focused button otherwise tabs into an HTML hyperlink.
                    subject.Focus();
                    foreach (Button action in actions.Controls.OfType<Button>().Where(button => button.Tag is string))
                        action.Enabled = false;
                    try { await runAction(name, this); }
                    finally
                    {
                        if (!IsDisposed)
                            foreach (Button action in actions.Controls.OfType<Button>().Where(button => button.Tag is string))
                                action.Enabled = CanUseAction(action);
                    }
                };
                actions.Controls.Add(button);
            }
            protocolDetails.Click += async (_, _) => await showProtocols(this);
            actions.Controls.Add(protocolDetails);
            var unsubscribe = new Button { Text = "Unsubscribe...", AutoSize = true };
            var receipt = new Button { Text = "Send read receipt...", AutoSize = true };
            configureProtocolActions(this, unsubscribe, receipt);
            actions.Controls.AddRange([unsubscribe, receipt]);
            actions.Controls.Add(images);
            actions.Controls.Add(retryPreview);
            retryPreview.Click += async (_, _) => await DisplayBody();
            files.Controls.Add(attachments);
            files.Controls.Add(open);
            files.Controls.Add(save);
            files.Controls.Add(saveAll);
            files.Controls.Add(attachmentStatus);
            files.Controls.Add(retryAttachments);
            var signature = new SignatureIndicator();
            retryAttachments.Click += async (_, _) => await LoadAttachmentsAsync();
            actions.Padding = new Padding(0, 0, 0, LogicalToDeviceUnits(8));
            files.Padding = new Padding(0, 0, 0, LogicalToDeviceUnits(8));
            files.VisibleChanged += (_, _) =>
                actions.Padding = new Padding(0, 0, 0, files.Visible ? 0 : LogicalToDeviceUnits(8));
            attachments.DrawItem += (_, e) =>
            {
                bool selected = (e.State & DrawItemState.Selected) != 0 &&
                    (e.State & DrawItemState.ComboBoxEdit) == 0;
                Color background = selected ? SystemColors.Highlight : attachments.BackColor;
                Color ink = selected ? SystemColors.HighlightText : attachments.ForeColor;
                using var fill = new SolidBrush(background);
                e.Graphics.FillRectangle(fill, e.Bounds);
                if (e.Index >= 0)
                    TextRenderer.DrawText(e.Graphics, attachments.GetItemText(attachments.Items[e.Index]),
                        e.Font, Rectangle.Inflate(e.Bounds, -4, 0), ink,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                e.DrawFocusRectangle();
            };
            Controls.Add(html);
            Controls.Add(body);
            Controls.Add(files);
            Controls.Add(actions);
            Controls.Add(signature);
            Controls.Add(details);
            Controls.Add(subject);
            var menu = new ContextMenuStrip();
            var copy = menu.Items.Add("Copy", null, (_, _) => body.Copy());
            menu.Opening += (_, _) => copy.Enabled = body.SelectionLength > 0;
            menu.Items.Add("Find...", null, (_, _) => body.ShowFind());
            menu.Items.Add(new ToolStripMenuItem("Export mail...", null, async (_, _) => await saveEmail())
                { ShortcutKeyDisplayString = "Ctrl+S" });
            body.ContextMenuStrip = menu;
            void LayoutHeaders()
            {
                int width = Math.Max(1, ClientSize.Width - Padding.Horizontal);
                subject.Height = PreviewTextHeight(subject, width) + 6;
                details.Height = PreviewTextHeight(details, width) + 10;
            }
            SizeChanged += (_, _) => LayoutHeaders();
            Shown += async (_, _) =>
            {
                subject.BackColor = details.BackColor = BackColor;
                subject.ForeColor = details.ForeColor = ForeColor;
                LayoutHeaders();
                subject.Select(0, 0);
                details.Select(0, 0);
                // Keep initial focus outside the browser. Hiding a focused plain-text
                // body can otherwise tab backwards into the HTML's last (footer) link.
                subject.Focus();
                signature.BeginLoading(mail, mailbox as ServerMailbox);
                try
                {
                    content = await load(loadToken);
                    if (IsDisposed || loadToken.IsCancellationRequested)
                        return;
                    await DisplayBody();
                    if (IsDisposed || loadToken.IsCancellationRequested)
                        return;
                    CheckSignature();
                    foreach (Button action in actions.Controls.OfType<Button>().Where(button => button.Tag is string))
                        action.Enabled = CanUseAction(action);
                    await LoadAttachmentsAsync();
                }
                catch (OperationCanceledException) when (loadToken.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (!IsDisposed && content is null)
                        body.Text = MailOperationError(error, "Could not load the message.");
                }
                finally { signature.FinishLoading(mail.Id); }
            };
            images.Click += async (_, _) => { showImages = true; await DisplayBody(preserveDisplay: true); };
            save.Click += async (_, _) => await SaveAttachment(false);
            open.Click += async (_, _) => await SaveAttachment(true);
            saveAll.Click += async (_, _) =>
            {
                using var picker = new FolderBrowserDialog { Description = "Choose a folder to save all attachments", UseDescriptionForTitle = true };
                if (picker.ShowDialog(this) != DialogResult.OK)
                    return;
                open.Enabled = save.Enabled = saveAll.Enabled = false;
                try
                {
                    var failed = await SaveAttachmentsToFolderAsync(mailbox, mail.Id,
                        attachments.Items.Cast<MailAttachmentInfo>().ToArray(), picker.SelectedPath, loadToken);
                    if (!IsDisposed && failed.Count > 0)
                        ThemedPopup.Show(this, "Could not save: " + string.Join(", ", failed), "Lit3Mail");
                }
                catch (OperationCanceledException) when (loadToken.IsCancellationRequested) { }
                finally { if (!IsDisposed) open.Enabled = save.Enabled = saveAll.Enabled = true; }
            };

            bool CanUseAction(Button button) => button == images || button == protocolDetails || serverMessage &&
                (button.Tag is "Reply" or "Reply All" or "Forward" || mailbox is not null);

            void CheckSignature()
            {
                if (content is null || signature.HasStatus) return;
                _ = signature.CheckAsync(mail, content, canLoad ? mailbox as ServerMailbox : null, originalEml,
                    loadToken, enclosed =>
                    {
                        content = enclosed with { AttachmentList = content?.AttachmentList };
                        return DisplayBody();
                    });
            }

            async Task LoadAttachmentsAsync()
            {
                if (IsDisposed || loadToken.IsCancellationRequested || content is null)
                    return;
                attachments.Visible = open.Visible = save.Visible = saveAll.Visible = false;
                retryAttachments.Hide();
                if (!mail.Attachments && content.AttachmentList is not { Count: > 0 })
                    return;
                attachmentStatus.Text = "Loading attachments...";
                attachmentStatus.Show();
                files.Show();
                try
                {
                    var list = content.AttachmentList;
                    if (!canLoad && originalEml is null && list?.All(file => file.AvailableLocally) != true)
                    {
                        list = list?.Where(file => !file.IsTnef).ToArray();
                        if (list is null or { Count: 0 })
                        {
                            if (mail.TnefOnly && !hasUnpackedFiles)
                                files.Hide();
                            else
                                attachmentStatus.Text = "Reconnect and reopen this message to download attachments.";
                            return;
                        }
                    }
                    bool fetched = list is null;
                    if (list is null)
                    {
                        if (!canLoad || mailbox is null)
                            throw new InvalidOperationException("Connect to the mail server to load attachments.");
                        list = await mailbox.GetAttachmentsAsync(mail.Id, loadToken);
                    }
                    bool available = canLoad || list.All(file => file.AvailableLocally);
                    bool unpacking = available && list.Any(file => file.IsTnef);
                    if (unpacking)
                        list = await TnefAttachments.ResolveAsync(mailbox, mail.Id, list, loadToken);
                    if (IsDisposed || loadToken.IsCancellationRequested)
                        return;
                    content = content with { AttachmentList = list };
                    if (fetched) CheckSignature();
                    if (unpacking || fetched)
                        updatePaperclip(list.Count > 0, unpacking && list.Any(file => file.ExtractedBytes is not null));
                    details.Text = MessagePreviewDetails(mail, list.Count > 0);
                    LayoutHeaders();
                    attachmentStatus.Hide();
                    attachments.Items.Clear();
                    if (list.Count == 0)
                    {
                        files.Hide();
                        return;
                    }
                    attachments.Items.AddRange(list.Cast<object>().ToArray());
                    attachments.SelectedIndex = 0;
                    attachments.Visible = open.Visible = save.Visible = saveAll.Visible = true;
                    open.Enabled = save.Enabled = saveAll.Enabled = available;
                    if (!available)
                    {
                        attachmentStatus.Text = "Only file names are cached. Reconnect and reopen the message to download attachments.";
                        attachmentStatus.MaximumSize = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal), 0);
                        attachmentStatus.Show();
                    }
                }
                catch (OperationCanceledException) when (loadToken.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (IsDisposed)
                        return;
                    attachmentStatus.Text = MailOperationError(error, "Could not load attachments.");
                    attachmentStatus.MaximumSize = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal), 0);
                    retryAttachments.Visible = canLoad;
                }
            }

            async Task SaveAttachment(bool launch)
            {
                if (attachments.SelectedItem is not MailAttachmentInfo attachment || !canLoad && !attachment.AvailableLocally)
                    return;
                string? path = null;
                try
                {
                    if (launch)
                    {
                        string directory = Path.Combine(Path.GetTempPath(), "Lit3Mail", Guid.NewGuid().ToString("N"));
                        path = Path.Combine(directory, SafeAttachmentName(attachment.FileName));
                        Directory.CreateDirectory(directory);
                    }
                    else
                    {
                        using var picker = new SaveFileDialog
                        {
                            FileName = SafeAttachmentName(attachment.FileName), Title = "Save attachment", RestoreDirectory = true
                        };
                        if (picker.ShowDialog(this) != DialogResult.OK)
                            return;
                        path = picker.FileName;
                    }
                    open.Enabled = save.Enabled = saveAll.Enabled = false;
                    await DownloadAttachmentToFileAsync(mailbox, mail.Id, attachment,
                        path, launch, loadToken);
                    if (launch && !IsDisposed)
                    {
                        await openAttachmentFile(path);
                        openedFiles.Add(path);
                    }
                }
                catch (OperationCanceledException) when (loadToken.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (!IsDisposed)
                        ThemedPopup.Show(this, MailOperationError(error,
                            launch ? "Could not open the attachment." : "Could not save the attachment."), "Lit3Mail");
                }
                finally
                {
                    if (launch && path is not null && !openedFiles.Contains(path))
                        DeleteOpenedAttachment(path);
                    if (!IsDisposed) open.Enabled = save.Enabled = saveAll.Enabled = true;
                }
            }
            Disposed += (_, _) =>
            {
                lifetime.Cancel();
                lifetime.Dispose();
                content = null;
                menu.Dispose();
                subjectFont.Dispose();
                foreach (string path in openedFiles)
                    DeleteOpenedAttachment(path);
            };
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.S))
            {
                _ = saveEmail();
                return true;
            }
            if (keyData == (Keys.Control | Keys.F))
            {
                if (html.Visible)
                    _ = html.ShowFindAsync();
                else
                    body.ShowFind();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        public void ApplyTheme(MailForm owner)
        {
            BackColor = owner.preview.BackColor;
            ForeColor = owner.previewSubject.ForeColor;
            foreach (var field in Controls.OfType<PreviewHeaderTextBox>())
            {
                field.BackColor = BackColor;
                field.ForeColor = ForeColor;
            }
            actions.BackColor = files.BackColor = BackColor;
            actions.ForeColor = files.ForeColor = ForeColor;
            attachments.BackColor = owner.reply.BackColor;
            attachments.ForeColor = owner.reply.ForeColor;
            foreach (var button in actions.Controls.OfType<Button>().Concat(files.Controls.OfType<Button>()))
                owner.StyleButton(button, owner.reply.BackColor, owner.reply.ForeColor,
                    owner.reply.FlatAppearance.BorderColor, owner.reply.FlatAppearance.MouseOverBackColor);
            int pickerChrome = attachments.Height - attachments.ItemHeight;
            attachments.ItemHeight = Math.Max(1, open.Height - pickerChrome);
            body.BackColor = owner.previewBody.BackColor;
            body.ForeColor = owner.previewBody.ForeColor;
            if (body.ContextMenuStrip is { } menu)
                menu.Renderer = owner.exportMenu.Renderer;
            EntryBorderTheme.Apply(this, owner.reply.FlatAppearance.BorderColor, owner.reply.BackColor, owner.reply.ForeColor);
            WindowChromeTheme.Apply(this, owner.darkTitleBar);
        }

        private async Task DisplayBody(bool preserveDisplay = false)
        {
            if (content is null || IsDisposed)
                return;
            int attempt = ++displayAttempt;
            string fallback = content.PreviewTooLarge ? "This message body is too large to preview. Press Ctrl+S to save the original email." :
                string.IsNullOrWhiteSpace(content.Body) ? "No message body was available to preview." : MailPreviewText.Format(content.Body);
            if (string.IsNullOrEmpty(content.Html))
            {
                body.Text = fallback;
                return;
            }
            retryPreview.Hide();
            retryPreview.Enabled = false;
            if (!preserveDisplay)
                body.Clear();
            bool loaded = await html.DisplayAsync(content, showImages, preserveDisplay: preserveDisplay);
            if (!IsDisposed && attempt == displayAttempt && !loadToken.IsCancellationRequested && !loaded)
            {
                int index = Controls.GetChildIndex(html);
                html.Dispose();
                html = new HtmlMailPreview { Dock = DockStyle.Fill, AccessibleName = "HTML email body" };
                html.OpenMailtoRequested += openMailto;
                html.SaveEmailRequested += async (_, _) => await saveEmail();
                html.PreviewPointerPressed += (_, _) => dismissMoveMenu();
                Controls.Add(html);
                Controls.SetChildIndex(html, index);
                loaded = await html.DisplayAsync(content, showImages);
            }
            if (IsDisposed || attempt != displayAttempt)
                return;
            retryPreview.Visible = !loaded;
            retryPreview.Enabled = true;
            if (!loaded)
                body.Text = fallback;
            body.Visible = !loaded;
            images.Visible = !showImages || !loaded;
        }
    }
}
