using System.Runtime.InteropServices;

namespace Lit3Mail;

public partial class MailForm : Form, IMessageFilter
{
    private bool showButtonFocus = true;
    private const int UseImmersiveDarkMode = 20;
    private bool darkTitleBar;

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private readonly CancellationTokenSource mailboxLifetime = new();
    private CancellationTokenSource? folderLoad;
    private bool showingCachedFolder;
    private FolderEntry? loadedUnfilteredFolder;
    private bool suppressSearchReload;
    private bool preserveSearchOnFolderChange;
    private Guid? selectedMessageId;
    private readonly Dictionary<(Guid Account, string Connection, string Folder), MailSummary> folderSelections = [];
    private MailSummary? pendingFolderSelection;
    private bool selectionMade;
    private MailSummary? SelectedMessage
    {
        get
        {
            if (!selectionMade)
                return null;
            // Use the maintained selection indices, not a state scan of every row.
            // Take one snapshot rather than constructing it twice per lookup.
            var selected = messages.SelectedRows;
            return selected.Count == 1 ? selected[0].Tag as MailSummary : null;
        }
    }
    private readonly SplitContainer mailPane = new()
    {
        Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
        Size = new Size(866, 650), SplitterDistance = 280, FixedPanel = FixedPanel.Panel1
    };
    private CancellationTokenSource? previewLoad;
    private int previewRequest;
    private int htmlDisplayAttempt;
    private MailContent? previewContent;
    private readonly SignatureIndicator previewSignature = new();
    private HtmlMailPreview? htmlPreview;
    private bool rebuildingRows;

    private readonly ListBox folders = new()
    {
        Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 28
    };
    private readonly ComboBox theme = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
        AccessibleName = "App theme"
    };
    private readonly ComboBox sidebarTheme = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
        AccessibleName = "App theme", Dock = DockStyle.Bottom, DrawMode = DrawMode.OwnerDrawFixed
    };
    private readonly TextBox search = new()
    {
        PlaceholderText = "Search this folder", AccessibleName = "Search this folder",
        AccessibleDescription = "Filter messages in this folder. Press Escape to clear the search."
    };
    private readonly Button clearSearch = CreateClearSearchButton();
    private static Button CreateClearSearchButton() => new()
    {
        Text = "Clear search", AccessibleName = "Clear search", Dock = DockStyle.Right,
        AutoSize = true, FlatStyle = FlatStyle.Flat, Visible = false
    };
    private readonly Button searchAll = new()
    {
        Text = "Search All", Dock = DockStyle.Right, AutoSize = true,
        FlatStyle = FlatStyle.Flat, AccessibleDescription = "Search all folders in the current account"
    };
    private readonly Button searchHelp = new()
    {
        Text = "?", AccessibleName = "Search help", Dock = DockStyle.Right, Width = 28,
        FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter
    };
    private readonly CheckBox exact = CreateExactButton();
    private static CheckBox CreateExactButton() => new()
    {
        Text = "Exact", AccessibleName = "Exact phrase search",
        AccessibleDescription = "Match the search words together as an exact phrase.",
        Appearance = Appearance.Button, AutoCheck = false, Dock = DockStyle.Right,
        FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter
    };
    private sealed class SelectionCountLabel : Label
    {
        public SelectionCountLabel() => DoubleBuffered = true;
    }

    private readonly SelectionCountLabel messageSelectionCount = new()
    {
        Text = "0 selected", AccessibleName = "Message selection count", AutoEllipsis = true, UseMnemonic = false,
        Dock = DockStyle.Fill, AutoSize = false,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 12, 0)
    };
    private readonly Panel messageSelectionBar = new() { Dock = DockStyle.Fill, Height = 26, Margin = Padding.Empty };
    private readonly TableLayoutPanel selectionStatusHost = new()
    {
        Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Padding = Padding.Empty
    };
    private readonly Button toggleMessageList = new()
    {
        Text = "▴", AccessibleName = "Hide email list",
        Dock = DockStyle.Right, Width = 28, FlatStyle = FlatStyle.Flat,
        UseVisualStyleBackColor = false, Margin = Padding.Empty
    };
    private ToolTip? subjectSearchHints;
    private readonly Button findRelatedBySubject = new()
    {
        AccessibleName = "Find sent emails with this subject", Tag = ToolbarIcon.Send,
        Dock = DockStyle.Right, Width = 28, FlatStyle = FlatStyle.Flat,
        UseVisualStyleBackColor = false, Margin = Padding.Empty, Visible = false, Enabled = false
    };
    private readonly Label activeSearch = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 32, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 12, 0),
        UseMnemonic = false, AccessibleName = "Active search filter", Visible = false
    };
    private const int SearchDelayMilliseconds = 300;
    private readonly Button stopSearch = CreateStopSearchButton();
    private static Button CreateStopSearchButton() => new()
    {
        Text = "Stop", AccessibleName = "Stop server search", Dock = DockStyle.Right,
        AutoSize = true, FlatStyle = FlatStyle.Flat
    };
    private readonly Panel searchStatus = new()
    {
        Dock = DockStyle.Top, Visible = false
    };
    private readonly Label searchStatusText = new()
    {
        Text = "Searching server…", Dock = DockStyle.Fill, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft
    };
    private readonly Panel searchBar = new()
    {
        Dock = DockStyle.Top, Height = 46, Padding = new Padding(12, 9, 12, 9)
    };
    private readonly SplitContainer mailLayout;
    private readonly Panel sidebar = new() { Dock = DockStyle.Fill, Padding = new Padding(14, 16, 14, 16) };
    private readonly Panel preview = new() { Dock = DockStyle.Fill, Padding = new Padding(24, 10, 24, 10), Visible = false };
    private readonly Panel settingsPage = new() { Dock = DockStyle.Fill, Padding = new Padding(24), Visible = false };
    private readonly Button editDraft = new()
    {
        Text = "Edit Draft", AutoSize = true, FlatStyle = FlatStyle.Flat, Visible = false
    };
    private readonly Button reply = new() { Text = "Reply", AutoSize = true, FlatStyle = FlatStyle.Flat };
    private readonly Button replyAll = new() { Text = "Reply All", AutoSize = true, FlatStyle = FlatStyle.Flat };
    private readonly Button forward = new() { Text = "Forward", AutoSize = true, FlatStyle = FlatStyle.Flat };
    private readonly Button deleteMail = new()
    {
        Text = "🗑 Delete", AccessibleName = "Delete", AutoSize = true, FlatStyle = FlatStyle.Flat, Enabled = false
    };
    private readonly Label deleteActionSeparator = new()
    {
        Text = "·", AutoSize = true, Anchor = AnchorStyles.None, Margin = new Padding(6, 0, 6, 0)
    };
    private readonly Button showImages = new()
    {
        Text = "⚠ Load remote content", AccessibleName = "Load remote content",
        AccessibleDescription = "Load external images, stylesheets and fonts for this message. This may reveal your IP address and confirm that you opened the email.", AutoSize = true,
        FlatStyle = FlatStyle.Flat, Visible = false
    };
    private readonly Label imageActionSeparator = new()
    {
        Text = "·", AutoSize = true, Anchor = AnchorStyles.None,
        Margin = new Padding(6, 0, 6, 0), Visible = false
    };
    private const string AutomaticRemoteContentLabel = "Images & Remote Content";
    private sealed class RemoteContentToggle : CheckBox
    {
        public RemoteContentToggle() => SetStyle(ControlStyles.ResizeRedraw, true);
    }

    private readonly RemoteContentToggle automaticRemoteContent = new()
    {
        AccessibleName = AutomaticRemoteContentLabel, Appearance = Appearance.Button,
        Checked = true, Dock = DockStyle.Bottom, FlatStyle = FlatStyle.Flat,
        TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, UseVisualStyleBackColor = false
    };
    private Guid? imagePermission;
    private bool preferredAutomaticRemoteContent;
    private bool applyingFolderRemoteContent;
    private bool savingRemoteContentPreference;
    private bool IsSpamFolderSelected => SelectedFolder is { Folder: { } folder } entry &&
        MailFolders.IsSpamFolder(entry.Account.Counts.GetValueOrDefault(folder)?.LabelName ?? folder);
    private bool previewRemoteContentFailed;
    private readonly Label settingsHeading = new() { Text = "Settings", Dock = DockStyle.Top, Height = 44 };
    private readonly Button newEmail = new() { Text = "New Email", Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat };
    private readonly Button checkMail = new()
    {
        Text = "↻", AccessibleName = "Check for Mail", Dock = DockStyle.Right,
        Width = 40, FlatStyle = FlatStyle.Flat
    };
    private readonly Button settings = new()
    {
        Text = "Settings", Dock = DockStyle.Bottom, Height = 36, FlatStyle = FlatStyle.Flat
    };
    private readonly Button backToMail = new()
    {
        Text = "Back to Mail", Dock = DockStyle.Top, Height = 36, FlatStyle = FlatStyle.Flat,
        TextAlign = ContentAlignment.MiddleLeft, Tag = ToolbarIcon.Back, Padding = new Padding(22, 0, 0, 0)
    };
    private readonly Label sidebarVersion = new()
    {
        Text = $"v{ReleaseUpdate.InstalledVersion}", AccessibleName = "App version",
        Dock = DockStyle.Bottom, Height = 30, Padding = new Padding(0, 8, 0, 0),
        TextAlign = ContentAlignment.MiddleLeft,
    };
    private readonly Label folderHeading = new()
    {
        Text = "Folders", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 0, 0, 6)
    };
    private readonly MessageGrid messages = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
        ColumnHeadersHeight = 38,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        MultiSelect = true,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        EnableHeadersVisualStyles = false,
        RowHeadersVisible = false,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private sealed class PreviewHeaderTextBox : TextBox
    {
        private const int SetMargins = 0x00D3;
        private const int LeftMargin = 1;
        private readonly ToolTip contactHints = new() { AutoPopDelay = 15000 };
        public void SetContactToolTip(string text) => contactHints.SetToolTip(this, text);

        public PreviewHeaderTextBox() => TabStop = false;

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            // Read-only headers remain selectable with the mouse, but automatic
            // focus must not select all of an address or a subject.
            if (MouseButtons == MouseButtons.None)
                Select(0, 0);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) contactHints.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Message message = Message.Create(Handle, SetMargins, LeftMargin, 0);
            DefWndProc(ref message);
        }
    }

    private readonly PreviewHeaderTextBox previewSubject = new()
    {
        AccessibleName = "Subject", Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        AutoSize = false, Margin = new Padding(0, 0, 8, 3),
        Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None
    };
    private readonly PreviewHeaderTextBox previewDetails = new()
    {
        AccessibleName = "Message addresses and details", Dock = DockStyle.Top, AutoSize = false,
        Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None
    };
    private readonly PaddedMailBody previewBody = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None,
        BackColor = SystemColors.Window, DetectUrls = true
    };
    private int sortColumn = 5;
    private readonly Font unreadFont = new("Segoe UI", 10, FontStyle.Bold);
    private readonly Font flagIconFont = new("Segoe UI Symbol", 14);
    private bool descending = true;
    private Color selectedBackground;
    private Color selectedText;
    private const string DateFormat = "dd MMM yyyy h:mm tt";

    public MailForm() : this(LocalDatabase.ForCurrentUser()) { }

    internal MailForm(LocalDatabase store) : this(store, null) { }

    private MailForm(LocalDatabase store, MailForm? composeOwner)
    {
        this.composeOwner = composeOwner;
        database = store;
        if (composeOwner is null)
            LoadAccountSettings(database);
        else
        {
            accounts = composeOwner.accounts;
            sendGate = composeOwner.sendGate;
        }

        bool firstRun = accounts.Count == 0;
        if (firstRun)
            accounts.Add(new MailAccount("User", "", null));

        InitializeComponent();
        using var iconStream = typeof(MailForm).Assembly.GetManifestResourceStream("Lit3Mail.Envelope.ico")!;
        var envelopeIcon = new Icon(iconStream);
        Icon = envelopeIcon;
        Text = "Lit3Mail - Simple email client";
        ClientSize = new Size(1040, 650);
        MinimumSize = new Size(720, 440);
        var uiFont = new Font("Segoe UI", 10);
        var headingFont = new Font("Segoe UI", 11, FontStyle.Bold);
        var subjectFont = new Font("Segoe UI", 18, FontStyle.Bold);
        var refreshFont = new Font("Segoe UI Symbol", 15);
        var hints = new ToolTip(components!);
        hints.SetToolTip(showImages, showImages.AccessibleDescription);
        hints.SetToolTip(automaticRemoteContent,
            "Automatically load external images, stylesheets and fonts. This may reveal your IP address and confirm that you opened an email.");
        selectionPathTip = hints;
        Font = uiFont;
        folderHeading.Font = headingFont;
        previewSubject.Font = subjectFont;
        settingsHeading.Font = subjectFont;
        var activeSearchFont = new Font(uiFont, FontStyle.Bold);
        activeSearch.Font = activeSearchFont;
        activeSearch.Disposed += (_, _) => activeSearchFont.Dispose();
        var searchStatusFont = new Font(uiFont, FontStyle.Italic);
        searchStatusText.Font = searchStatusFont;
        searchStatus.Disposed += (_, _) => searchStatusFont.Dispose();
        var versionFont = new Font(uiFont, FontStyle.Italic);
        sidebarVersion.Font = versionFont;
        sidebarVersion.Disposed += (_, _) => versionFont.Dispose();
        checkMail.Font = refreshFont;
        hints.SetToolTip(checkMail, "Check for Mail");
        EventHandler? releaseResources = null;
        releaseResources = (_, _) =>
        {
            Disposed -= releaseResources;
            Application.RemoveMessageFilter(this);
            foreach (var editor in replyEditors.ToArray())
                editor.Dispose();
            composeWindow?.Dispose();
            ClosePreviewWindows();
            envelopeIcon.Dispose();
            uiFont.Dispose();
            headingFont.Dispose();
            subjectFont.Dispose();
            refreshFont.Dispose();
            unreadFont.Dispose();
            flagIconFont.Dispose();
            mailboxLifetime.Cancel();
            mailboxLifetime.Dispose();
            if (composeOwner is null)
                database?.Dispose();
        };
        Disposed += releaseResources;

        mailLayout = new SplitContainer
        {
            Dock = DockStyle.Fill, Size = ClientSize, SplitterDistance = 186,
            FixedPanel = FixedPanel.Panel1
        };
        if (composeOwner is not null)
        {
            // Reuse the compose workflow with independent controls and session state;
            // the main form alone owns accounts and application-wide services.
            InitializeAttachmentControls();
            InitializeStatusBars();
            InitializeExport();
            InitializeFolderActions();
            InitializeCompose(headingFont, hints);
            theme.Items.AddRange(["System", "Light", "Dark"]);
            theme.SelectedIndex = composeOwner.theme.SelectedIndex;
            automaticRemoteContent.Checked = composeOwner.automaticRemoteContent.Checked;
            ApplyTheme();
            _ = Handle;
            Application.AddMessageFilter(this);
            return;
        }
        folders.AccessibleName = "Folders";
        messages.AccessibleName = "Email list";
        messages.AccessibleDescription = "Press Control+Shift+S to sort by the current column; press again to reverse the order.";
        previewBody.AccessibleName = "Email body";
        previewBody.OpenMailtoRequested += OpenMailto;
        composeQuoteFallback.OpenMailtoRequested += OpenMailto;
        var mailActions = new Panel { Dock = DockStyle.Top, Height = 52, Padding = new Padding(0, 0, 0, 14) };
        mailActions.Controls.Add(newEmail);
        mailActions.Controls.Add(checkMail);
        sidebar.Controls.Add(folders);
        sidebar.Controls.Add(folderHeading);
        localDrafts.Enabled = database is not null;
        sidebar.Controls.Add(mailActions);
        sidebar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 8 });
        sidebar.Controls.Add(automaticRemoteContent);
        sidebar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 6 });
        sidebar.Controls.Add(exportMail);
        sidebar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 6 });
        sidebar.Controls.Add(openEml);
        openEml.Click += async (_, _) => await PickEmlAsync();
        InitializeRemoteContentSetting();
        sidebar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 6 });
        sidebar.Controls.Add(localDrafts);
        sidebar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 6 });
        sidebar.Controls.Add(settings);
        sidebar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 6 });
        sidebarTheme.DrawItem += (_, e) =>
        {
            e.DrawBackground();
            if (e.Index >= 0)
                TextRenderer.DrawText(e.Graphics, sidebarTheme.GetItemText(sidebarTheme.Items[e.Index]),
                    e.Font, Rectangle.Inflate(e.Bounds, -4, 0), e.ForeColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            e.DrawFocusRectangle();
        };
        sidebar.Controls.Add(sidebarTheme);
        sidebar.Controls.Add(updateNoticeSpacing);
        sidebar.Controls.Add(updateNotice);
        sidebar.Controls.Add(sidebarVersion);
        mailLayout.Panel1.Controls.Add(sidebar);
        mailLayout.Panel2.Controls.Add(mailPane);
        // Give the grid its own viewport between the docked search and status controls.
        var messageViewport = new Panel { Dock = DockStyle.Fill };
        messageViewport.Controls.Add(messages);
        mailPane.Panel1.Controls.Add(messageViewport);
        selectionStatusHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        selectionStatusHost.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(26)));
        selectionStatusHost.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        selectionStatusHost.Controls.Add(messageSelectionBar, 0, 0);
        batchBar.Dock = DockStyle.Fill;
        batchBar.Margin = Padding.Empty;
        selectionStatusHost.Controls.Add(batchBar, 0, 1);
        mailPane.Panel1.Controls.Add(offlineIndicator);
        mailPane.Panel1.SizeChanged += (_, _) =>
            offlineIndicator.MaximumSize = new Size(mailPane.Panel1.ClientSize.Width, 0);
        mailPane.Panel1.Controls.Add(composeOperationBar);
        messageSelectionBar.Controls.Add(messageSelectionCount);
        messageSelectionBar.Controls.Add(findRelatedBySubject);
        messageSelectionBar.Controls.Add(popOutPreview);
        messageSelectionBar.Controls.Add(toggleMessageList);
        hints.SetToolTip(popOutPreview, "Open email in a new window");
        popOutPreview.Click += (_, _) => PopOutPreview();
        subjectSearchHints = hints;
        hints.SetToolTip(findRelatedBySubject, "Search Sent for this email's subject");
        findRelatedBySubject.Click += (_, _) => OpenRelatedSubjectSearch();
        mailPane.Panel1.Controls.Add(selectionStatusHost);
        messages.SelectionChanged += (_, _) =>
            UpdateMessageSelectionCount();
        searchBar.Controls.Add(CreateTextField(search));
        searchBar.Controls.Add(clearSearch);
        searchBar.Controls.Add(exact);
        searchBar.Controls.Add(searchAll);
        hints.SetToolTip(searchAll, searchAll.AccessibleDescription);
        searchAll.Click += (_, _) => ShowAccountSearch();
        searchBar.Controls.Add(searchHelp);
        hints.SetToolTip(searchHelp, "How to search mail");
        searchHelp.Click += (_, _) => SearchHelpWindow.ShowGuide(this);
        hints.SetToolTip(clearSearch, "Clear search (Escape in the search box)");
        hints.SetToolTip(exact, "Match an exact phrase");
        hints.SetToolTip(search, "Combine from:, to:, subject:, after:YYYY-MM-DD, before:YYYY-MM-DD, or date:YYYY-MM-DD..YYYY-MM-DD. Use quotes for exact phrases.");
        // The search bar already supplies the gap above the Stop row.
        var inset = searchBar.Padding;
        searchStatus.Padding = new Padding(inset.Left, 0, inset.Right, inset.Bottom);
        searchStatus.Height = searchBar.Height - inset.Top;
        searchStatus.Controls.Add(searchStatusText);
        searchStatus.Controls.Add(stopSearch);
        hints.SetToolTip(stopSearch, "Stop searching the server and keep the results so far");
        mailPane.Panel1.Controls.Add(searchStatus);
        mailPane.Panel1.Controls.Add(activeSearch);
        mailPane.Panel1.Controls.Add(searchBar);
        var previewMenu = new ContextMenuStrip();
        var copyPreview = previewMenu.Items.Add("Copy", null, (_, _) => previewBody.Copy());
        previewMenu.Opening += (_, _) => copyPreview.Enabled = previewBody.SelectionLength > 0;
        previewMenu.Items.Add("Find...", null, (_, _) => previewBody.ShowFind());
        previewMenu.Items.Add(new ToolStripMenuItem("Export mail...", null, async (_, _) => await ExportMessagesAsync(true))
            { ShortcutKeyDisplayString = "Ctrl+S" });
        previewBody.ContextMenuStrip = previewMenu;
        previewBody.Disposed += (_, _) => previewMenu.Dispose();
        preview.Controls.Add(previewBody);
        InitializeAttachmentControls();
        preview.Controls.Add(previewAttachmentPanel);
        preview.Controls.Add(previewSignature);
        var previewActions = new FlowLayoutPanel
        {
            Anchor = AnchorStyles.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = Padding.Empty
        };
        hints.SetToolTip(messageDetails, "Message details");
        previewActions.Controls.Add(messageDetails);
        messageDetails.Click += async (_, _) =>
        {
            if (PreviewMessage is { } mail) await ShowMessageProtocolsAsync(mail, SelectedFolder?.Account, this, previewContent);
        };
        previewActions.Controls.Add(editDraft);
        previewActions.Controls.Add(reply);
        previewActions.Controls.Add(replyAll);
        previewActions.Controls.Add(forward);
        previewActions.Controls.Add(deleteActionSeparator);
        previewActions.Controls.Add(notSpam);
        hints.SetToolTip(notSpam, "Mark selected messages as not spam and move them to Inbox");
        notSpam.Click += async (_, _) => await MarkSelectedNotSpamAsync();
        previewActions.Controls.Add(moveMail);
        previewActions.Controls.Add(deleteMail);
        previewActions.Controls.Add(imageActionSeparator);
        previewActions.Controls.Add(showImages);
        previewActions.Controls.Add(retryPreview);
        retryPreview.Click += async (_, _) =>
        {
            if (PreviewMessage is { } mail && previewContent is { Html.Length: > 0 } content)
                await DisplayHtmlBodyAsync(content, previewRequest, ShouldShowRemoteContent(mail.Id));
        };
        showImages.Click += (_, _) =>
        {
            if (PreviewMessage is not { } mail || previewContent is not { Html.Length: > 0 } content)
                return;

            imagePermission = mail.Id;
            _ = DisplayHtmlBodyAsync(content, previewRequest, showRemoteImages: true, preserveDisplay: true);
            UpdateImagePreview(mail);
        };
        var previewHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 2, Margin = Padding.Empty
        };
        previewHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        previewHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        previewHeader.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewHeader.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewHeader.Controls.Add(previewSubject, 0, 0);
        previewHeader.Controls.Add(previewActions, 1, 0);

        void LayoutPreviewHeader()
        {
            var buttons = previewActions.Controls.OfType<Button>().ToArray();
            int buttonHeight = buttons.Max(button => button.GetPreferredSize(Size.Empty).Height);
            foreach (var button in buttons)
                button.MinimumSize = new Size(ButtonLabelWidth(button), buttonHeight);

            int width = Math.Max(1, preview.ClientSize.Width - preview.Padding.Horizontal);
            int actionWidth = previewActions.Controls.Cast<Control>()
                .Where(action => action.Visible)
                .Sum(action => action.GetPreferredSize(Size.Empty).Width + action.Margin.Horizontal);
            bool stacked = width - actionWidth < 180;
            if (stacked != (previewHeader.GetRow(previewActions) == 1))
            {
                previewHeader.SuspendLayout();
                previewHeader.SetColumnSpan(previewSubject, stacked ? 2 : 1);
                previewHeader.SetCellPosition(previewActions, stacked
                    ? new TableLayoutPanelCellPosition(0, 1)
                    : new TableLayoutPanelCellPosition(1, 0));
                previewHeader.SetColumnSpan(previewActions, stacked ? 2 : 1);
                previewHeader.ResumeLayout();
            }

            int subjectWidth = (stacked ? width : width - actionWidth) - previewSubject.Margin.Horizontal;
            previewSubject.Height = PreviewTextHeight(previewSubject, subjectWidth);
            previewDetails.Height = PreviewTextHeight(previewDetails, width) + 6;
            int toolbarWidth = Math.Min(width, actionWidth);
            previewActions.MinimumSize = new Size(toolbarWidth, 0);
            previewActions.MaximumSize = stacked ? new Size(width, 0) : Size.Empty;
            previewActions.WrapContents = actionWidth > width;
        }

        foreach (Control action in previewActions.Controls)
        {
            if (action is Button button)
                button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            action.Margin = new Padding(action.Margin.Left, 0, action.Margin.Right, 0);
            action.VisibleChanged += (_, _) => LayoutPreviewHeader();
        }
        previewSubject.TextChanged += (_, _) => LayoutPreviewHeader();
        previewDetails.TextChanged += (_, _) => LayoutPreviewHeader();
        preview.SizeChanged += (_, _) => LayoutPreviewHeader();
        preview.Controls.Add(previewDetails);
        preview.Controls.Add(previewHeader);
        LayoutPreviewHeader();
        mailPane.Panel2.Controls.Add(preview);
        Controls.Add(mailLayout);
        InitializeAccountSettings();
        Controls.Add(settingsPage);
        InitializeCompose(subjectFont, hints);
        deleteMail.Click += async (_, _) => await DeleteSelectedMessages();

        void OpenSettings()
        {
            mailLayout.Hide();
            int defaultTab = accountTabs.Controls.Count > 1 ? 1 : 0;
            var tab = (RadioButton)accountTabs.Controls[defaultTab];
            tab.Checked = true;
            settingsPage.Show();
            tab.Focus();
        }

        settings.Click += (_, _) => OpenSettings();
        if (firstRun)
            OpenSettings();
        void LeaveSettings()
        {
            if (!SaveAccountSettings())
                return;
            settingsPage.Hide();
            mailLayout.Show();
            settings.Focus();
            ReopenFailedCompose();
        }
        backToMail.Click += (_, _) => LeaveSettings();
        messages.RowTemplate.Height = 28;
        messages.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        messages.ColumnHeadersDefaultCellStyle.Font = headingFont;
        messages.ColumnHeadersDefaultCellStyle.Padding = new Padding(4, 0, 4, 0);

        AddFlagColumn("Read", "✉", 58, editable: true);
        AddFlagColumn("Starred", "★", 58, editable: true);
        AddFlagColumn("Attachments", "📎", 58);
        messages.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Subject", FillWeight = 60, ReadOnly = true, SortMode = DataGridViewColumnSortMode.Programmatic
        });
        messages.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Correspondents", FillWeight = 40, ReadOnly = true, SortMode = DataGridViewColumnSortMode.Programmatic
        });
        messages.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Date", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = 180, ReadOnly = true,
            SortMode = DataGridViewColumnSortMode.Programmatic
        });

        foreach (DataGridViewColumn column in messages.Columns)
            column.CellTemplate = column is DataGridViewCheckBoxColumn
                ? new MessageFlagCell() : new MessageTextCell();

        messages.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.ColumnIndex < 0)
                return;
            SortMessagesByColumn(e.ColumnIndex);
        };
        HashSet<Guid>? flagSelection = null;
        int flagColumn = -1;
        Guid? flagMessage = null;
        messages.BeforeMouseDown += (_, e) =>
        {
            flagSelection = null;
            if (e.Button == MouseButtons.Left && ModifierKeys == Keys.None && selectionMade &&
                messages.SelectedRows.Count > 1)
            {
                var flagHit = messages.HitTest(e.X, e.Y);
                if (flagHit.ColumnIndex is 0 or 1 && flagHit.RowIndex >= 0 &&
                    messages.Rows[flagHit.RowIndex] is { Selected: true, Tag: MailSummary target })
                {
                    flagSelection = SelectedMessageIds();
                    flagColumn = flagHit.ColumnIndex;
                    flagMessage = target.Id;
                }
            }

        };
        messages.CellClick += async (_, e) =>
        {
            if (e.RowIndex >= 0)
                await SelectCurrentMessage();
        };
        messages.CellMouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.RowIndex >= 0 && e.ColumnIndex >= 2 &&
                messages.Rows[e.RowIndex].Tag is MailSummary mail)
            {
                messages.ClearSelection();
                messages.CurrentCell = messages.Rows[e.RowIndex].Cells[e.ColumnIndex];
                messages.Rows[e.RowIndex].Selected = true;
                _ = SelectCurrentMessage();
                PopOutPreview(mail);
            }
        };
        messages.KeyDown += async (_, e) =>
        {
            if (e.KeyData != Keys.Delete)
                return;
            e.SuppressKeyPress = true;
            await DeleteSelectedMessages();
        };
        messages.KeyUp += async (_, e) =>
        {
            if (e.KeyCode is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.PageUp or Keys.PageDown
                or Keys.Home or Keys.End or Keys.Enter or Keys.Space)
                await SelectCurrentMessage();
        };
        messages.GotFocus += (_, _) =>
        {
            if (!selectionMade)
                messages.ClearSelection();
        };
        messages.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (messages.IsCurrentCellDirty)
                messages.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        messages.MouseUp += (_, _) =>
        {
            var pending = flagSelection;
            this.PostIfHandleAvailable(() =>
            {
                if (ReferenceEquals(flagSelection, pending))
                    flagSelection = null;
            });
        };
        messages.KeyDown += (_, _) => flagSelection = null;
        messages.CellValueChanged += (_, e) =>
        {
            if (!rebuildingRows && e.RowIndex >= 0 && e.ColumnIndex == flagColumn &&
                messages.Rows[e.RowIndex].Tag is MailSummary target && target.Id == flagMessage &&
                flagSelection is { } selected)
            {
                flagSelection = null;
                foreach (DataGridViewRow row in messages.Rows)
                    row.Selected = row.Tag is MailSummary mail && selected.Contains(mail.Id);
            }
            UpdateFlag(e);
        };
        messages.CellPainting += PaintSortIndicator;
        messages.CellPainting += PaintFlagIcon;
        search.TextChanged += async (_, _) =>
        {
            var parsedSearch = MailSearch.Parse(search.Text);
            exact.Checked = parsedSearch.HasExact;
            clearSearch.Visible = search.TextLength > 0;
            activeSearch.Text = parsedSearch.Valid ? $"Search filter active: {search.Text.Trim()}" :
                "Search is incomplete or invalid. Check quotes and dates (YYYY-MM-DD); select ? for help.";
            activeSearch.Visible = !string.IsNullOrWhiteSpace(search.Text);
            if (!suppressSearchReload)
                await ShowFolder(SelectedMessage, debounce: search.TextLength > 0, clearingSearch: search.TextLength == 0);
        };
        clearSearch.Click += (_, _) =>
        {
            search.Clear();
            search.Focus();
        };
        exact.Click += (_, _) => ToggleExactSearch(search);
        checkMail.Click += async (_, _) =>
            await RequestMailCheckAsync();
        folders.DrawItem += DrawFolder;
        folders.ClientSizeChanged += (_, _) => folders.Invalidate();
        InitializeStatusBars();
        InitializeExport();
        InitializeFolderActions();
        theme.Items.AddRange(["System", "Light", "Dark"]);
        sidebarTheme.Items.AddRange(["System", "Light", "Dark"]);
        bool restoringTheme = true;
        theme.SelectedIndexChanged += (_, _) =>
        {
            sidebarTheme.SelectedIndex = theme.SelectedIndex;
            ApplyTheme();
            if (!restoringTheme)
            {
                try { database?.SaveTheme(theme.SelectedIndex); }
                catch (Microsoft.Data.Sqlite.SqliteException)
                {
                    ThemedPopup.Show(this, "Could not save the theme. The change applies to this session.", Text);
                }
            }
        };
        sidebarTheme.SelectedIndexChanged += (_, _) =>
        {
            if (sidebarTheme.SelectedIndex >= 0 && theme.SelectedIndex != sidebarTheme.SelectedIndex)
                theme.SelectedIndex = sidebarTheme.SelectedIndex;
        };
        int savedTheme = 0;
        try { savedTheme = database?.LoadTheme() ?? 0; }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load the theme preference. {error.Message}");
        }
        theme.SelectedIndex = savedTheme;
        restoringTheme = false;
        bool openingApp = false;
        folders.SelectedIndexChanged += async (_, _) =>
        {
            if (rebuildingFolders || folders.SelectedItem is not FolderEntry { Folder: not null } entry ||
                entry == selectedFolder)
                return;
            openedEml = null;
            openedEmlPath = null;
            UpdateMessageSelectionCount();
            ++emlOpenVersion;
            RememberFolderSelection();
            selectedFolder = entry;
            pendingFolderSelection = folderSelections.GetValueOrDefault(
                (entry.Account.Id, entry.Account.ConnectionKey(), entry.Folder!));
            if (!preserveSearchOnFolderChange)
            {
                bool wasSuppressed = suppressSearchReload;
                suppressSearchReload = true;
                try { search.Clear(); }
                finally { suppressSearchReload = wasSuppressed; }
            }
            UpdateMessageSelectionCount();
            UpdateFolderRemoteContentSetting();
            folders.Invalidate();
            loadedUnfilteredFolder = null;
            selectionMade = false;
            selectedMessageId = null;
            SetCachedFolder(false);
            messages.Rows.Clear();
            bool startupRefresh = openingApp;
            await ShowPreview();
            newEmail.Enabled = true;
            if (startupRefresh)
                await RefreshStartupMailAsync();
            else
                await ShowFolder();
        };
        folders.MouseClick += (_, e) =>
        {
            int index = folders.IndexFromPoint(e.Location);
            if (e.Button == MouseButtons.Left && index >= 0 &&
                folders.Items[index] is FolderEntry { Folder: null } group)
                ToggleAccountFolders(group.Account);
        };
        folders.KeyDown += (_, e) =>
        {
            if (e.KeyCode is (Keys.Enter or Keys.Space) && folders.SelectedItem is FolderEntry { Folder: null } group)
            {
                e.SuppressKeyPress = true;
                ToggleAccountFolders(group.Account);
            }
        };
        Shown += (_, _) =>
        {
            UpdateOfflineIndicator();
            foreach (var account in accounts.Where(account => !ReleaseUpdate.IsAdministratorUpdate &&
                account.Mailbox is null && account.ValidateConnection() is null).ToArray())
            {
                if (IsDisposed || Disposing)
                    return;
                account.PromptForPassword?.Invoke();
            }
            UpdateOfflineIndicator();
            openingApp = true;
            RebuildFolders(null, "Inbox");
            openingApp = false;
            if (SelectedFolder is null)
                QueueBackgroundCache();
            // The startup refresh also checks the other accounts and remaining folders.
        };
        var connectionTimer = new System.Windows.Forms.Timer(components!) { Interval = 2_000 };
        connectionTimer.Tick += (_, _) => UpdateOfflineIndicator();
        Shown += (_, _) => connectionTimer.Start();
        FormClosing += (_, e) =>
        {
            if (clearingLocalData)
                return;
            if (!e.Cancel && !shutdownReady && replyEditors.Any(editor => editor.composeWindow is { Visible: true }))
            {
                e.Cancel = true;
                _ = CloseReplyEditorsBeforeExitAsync();
                return;
            }
            if (backgroundShutdown && !shutdownReady)
            {
                e.Cancel = true;
                return;
            }

            if (!e.Cancel && !shutdownReady && !composeSession.OperationPending &&
                composeWindow is { Visible: true } && NeedsComposeCloseDecision())
            {
                e.Cancel = true;
                _ = SaveComposeBeforeExitAsync();
                return;
            }

            if (!e.Cancel && !shutdownReady && !composeSession.OperationPending && HasUnsavedDrafts() && !ConfirmDiscardDrafts())
            {
                e.Cancel = true;
                return;
            }

            while (!e.Cancel && !shutdownReady && !SaveAccountSettings(showError: false))
            {
                var choice = ThemedPopup.Show(this,
                    "Could not save account settings. Select Yes to retry, No to close without saving, or Cancel to keep Lit3Mail open.",
                    Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Error, MessageBoxDefaultButton.Button3);
                if (choice == DialogResult.No)
                    break;
                e.Cancel = choice != DialogResult.Yes;
            }

            if (!e.Cancel && !shutdownReady && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                backgroundShutdownCompletion = FinishBackgroundShutdownAsync();
                return;
            }

            if (!e.Cancel && pendingUpdate is { } update)
            {
                try { update.Start(); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
                {
                    e.Cancel = true; // UAC was declined; keep the mail app open.
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    e.Cancel = true;
                    ThemedPopup.Show(this, $"Could not start the updater. {error.Message}", "Updates",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        };
        InitializeWindowLayout(mailLayout, hints);
        InitializeUnreadBadge();
        InitializeDesktopNotifications();
        InitializeAutoRefresh();
        InitializeUpdateChecks();
        InitializeMessageMove();
        Application.AddMessageFilter(this);
    }

    private static void ToggleExactSearch(TextBox input)
    {
        var edit = MailSearch.ToggleExact(input.Text, input.SelectionStart, input.SelectionLength);
        input.Text = edit.Text;
        input.Focus();
        input.Select(edit.Start, edit.Length);
        input.ScrollToCaret();
    }

    private static Panel CreateTextField(TextBoxBase input)
    {
        var frame = new EntryFieldPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(9, 5, 9, 5),
            AutoSize = !input.Multiline,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        input.BorderStyle = BorderStyle.None;
        input.Dock = input.Multiline ? DockStyle.Fill : DockStyle.Top;
        frame.Controls.Add(input);
        frame.Click += (_, _) => input.Focus();
        return frame;
    }

    protected override void OnSystemColorsChanged(EventArgs e)
    {
        base.OnSystemColorsChanged(e);
        ApplyTheme();
        if (sidebar.Parent?.Parent is SplitContainer sidebarSplit)
            sidebarSplit.Panel1MinSize = sidebar.Padding.Horizontal + Math.Max(
                newEmail.MinimumSize.Width + checkMail.Width,
                new[] { exportMail, localDrafts, settings }.Max(button => button.MinimumSize.Width));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBar();
    }

    private void ApplyTitleBar() => ApplyWindowTitleBar(this, darkTitleBar);

    internal static void ApplyWindowTitleBar(Form form, bool dark)
    {
        if (!form.IsHandleCreated)
            return;

        int enabled = dark ? 1 : 0;
        DwmSetWindowAttribute(form.Handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
    }

    private void ApplyTheme()
    {
        bool dark = theme.SelectedIndex == 2 || (theme.SelectedIndex == 0 && ThemedPopup.WindowsUsesDarkTheme());
        darkTitleBar = dark && !SystemInformation.HighContrast;
        Application.SetColorMode(darkTitleBar ? SystemColorMode.Dark : SystemColorMode.Classic);
        ApplyTitleBar();
        ThemedPopup.UseDarkTheme = dark;

        Color surface = dark ? Color.FromArgb(24, 30, 42) : Color.White;
        Color chrome = dark ? Color.FromArgb(32, 41, 57) : Color.FromArgb(239, 244, 251);
        Color border = dark ? Color.FromArgb(52, 65, 85) : Color.FromArgb(215, 225, 238);
        Color ink = dark ? Color.FromArgb(232, 239, 249) : Color.FromArgb(25, 43, 69);
        Color muted = dark ? Color.FromArgb(170, 188, 214) : Color.FromArgb(76, 97, 126);
        selectedBackground = dark ? Color.FromArgb(49, 78, 119) : Color.FromArgb(216, 233, 255);
        selectedText = dark ? Color.White : Color.FromArgb(20, 63, 120);

        if (SystemInformation.HighContrast)
        {
            surface = SystemColors.Window;
            chrome = SystemColors.Control;
            border = SystemColors.WindowText;
            ink = muted = SystemColors.WindowText;
            selectedBackground = SystemColors.Highlight;
            selectedText = SystemColors.HighlightText;
        }

        BackColor = border;
        sidebar.BackColor = folders.BackColor = theme.BackColor = sidebarTheme.BackColor = composeFrom.BackColor = chrome;
        sidebarVersion.ForeColor = muted;
        automaticRemoteContent.FlatAppearance.BorderColor = border;
        automaticRemoteContent.FlatAppearance.CheckedBackColor = selectedBackground;
        folderHeading.ForeColor = folders.ForeColor = theme.ForeColor = sidebarTheme.ForeColor = composeFrom.ForeColor = ink;
        UpdateRemoteContentToggleAppearance();
        // Theme the grid's control background too, including space outside its painted rows.
        mailPane.Panel2.BackColor = preview.BackColor = messages.BackColor = messages.BackgroundColor = surface;
        previewSubject.BackColor = previewDetails.BackColor = surface;
        previewSubject.ForeColor = ink;
        previewBody.BackColor = composeQuoteFallback.BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.White;
        previewBody.ForeColor = composeQuoteFallback.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.Black;
        previewDetails.ForeColor = muted;
        deleteActionSeparator.ForeColor = imageActionSeparator.ForeColor = muted;
        settingsPage.BackColor = surface;
        settingsHeading.ForeColor = ink;
        ApplyAccountTheme(surface, chrome, ink, muted, border, selectedBackground);
        composePage.BackColor = surface;
        composePage.ForeColor = ink;
        recipientAutocomplete?.SetColors(surface, ink);
        ApplyAttachmentTheme(surface, chrome, ink, border, selectedBackground);
        selectionStatusHost.BackColor = messageSelectionBar.BackColor = messageSelectionCount.BackColor = surface;
        StyleButton(toggleMessageList, chrome, ink, border, selectedBackground, autoSize: false);
        StyleButton(popOutPreview, chrome, ink, border, selectedBackground, autoSize: false);
        StyleButton(findRelatedBySubject, chrome, ink, border, selectedBackground, autoSize: false);
        toggleMessageList.TextAlign = ContentAlignment.MiddleCenter;
        batchBar.BackColor = batchStatus.BackColor = surface;
        composeOperationBar.BackColor = composeOperationStatus.BackColor = surface;
        offlineIndicator.BackColor = surface;
        offlineIndicator.ForeColor = muted;
        batchStatus.ForeColor = composeOperationStatus.ForeColor = ink;
        searchStatus.ForeColor = messageSelectionCount.ForeColor = muted;
        StyleButton(exportMail, chrome, ink, border, selectedBackground);
        exportMenu.Renderer = new ExportMenuRenderer(chrome, ink,
            SystemInformation.HighContrast ? SystemColors.GrayText : muted, border, selectedBackground, selectedText);
        folderMenu.Renderer = exportMenu.Renderer;
        if (messages.ContextMenuStrip is { } messageMenu)
            messageMenu.Renderer = exportMenu.Renderer;
        if (composeBody.ContextMenuStrip is { } editorMenu)
            editorMenu.Renderer = exportMenu.Renderer;
        StyleButton(cancelExport, chrome, ink, border, selectedBackground);
        StyleButton(composeAddressDetails, chrome, ink, border, selectedBackground);
        foreach (var field in new[] { search, composeTo, composeCc, composeBcc, composeReplyTo, composeSubject })
        {
            field.BackColor = surface;
            if (field.Parent is { } frame)
                frame.BackColor = surface;
            field.ForeColor = ink;
        }
        foreach (var button in new[] { newEmail, checkMail, localDrafts, settings, openEml, updateNotice, backToMail, addAccount, backFromCompose,
            sendMail, saveDraft, attachFiles, editDraft, messageDetails, reply, replyAll, forward, notSpam, moveMail, deleteMail, showImages, retryPreview, showComposeQuoteImages }
            .Concat(composeActionCopies).Concat(discardQuoteButtons))
        {
            StyleButton(button, chrome, ink, border, selectedBackground);
        }

        composeBody.Parent!.BackColor = composeBody.BackColor;
        foreach (var button in composeFormatting.Controls.OfType<ButtonBase>())
        {
            StyleButton(button, chrome, ink, border, selectedBackground, autoSize: false);
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.FlatAppearance.CheckedBackColor = selectedBackground;
        }
        messages.GridColor = border;
        messages.DefaultCellStyle.BackColor = surface;
        messages.DefaultCellStyle.ForeColor = ink;
        messages.DefaultCellStyle.SelectionBackColor = selectedBackground;
        messages.DefaultCellStyle.SelectionForeColor = selectedText;
        messages.ColumnHeadersDefaultCellStyle.BackColor = chrome;
        messages.ColumnHeadersDefaultCellStyle.ForeColor = ink;
        messages.ColumnHeadersDefaultCellStyle.SelectionBackColor = chrome;
        messages.ColumnHeadersDefaultCellStyle.SelectionForeColor = ink;
        searchBar.BackColor = searchStatus.BackColor = chrome;
        activeSearch.BackColor = selectedBackground;
        activeSearch.ForeColor = selectedText;
        mailPane.Panel1.BackColor = surface;
        if (messages.Parent is { } messageViewport)
            messageViewport.BackColor = surface;
        StyleButton(exact, chrome, ink, border, selectedBackground);
        StyleButton(searchAll, chrome, ink, border, selectedBackground);
        StyleButton(searchHelp, chrome, ink, border, selectedBackground, autoSize: false);
        StyleButton(clearSearch, chrome, ink, border, selectedBackground);
        StyleButton(stopSearch, chrome, ink, border, selectedBackground);
        stopSearch.TextAlign = ContentAlignment.MiddleCenter;
        StyleButton(dismissComposeStatus, chrome, ink, border, selectedBackground);
        exact.TextAlign = ContentAlignment.MiddleCenter;
        exact.FlatAppearance.CheckedBackColor = selectedBackground;
        FitRemoteContentToggle();
        EntryBorderTheme.Apply(this, border, chrome, ink);
        if (composeWindow is not null)
            EntryBorderTheme.Apply(composeWindow, border, chrome, ink);
        foreach (var window in previewWindows)
            window.ApplyTheme(this);
        foreach (var window in Application.OpenForms.Cast<Form>().Append(this)
            .Concat(composeWindow is { } compose ? new[] { compose } : Array.Empty<Form>()).Distinct().ToArray())
            WindowChromeTheme.Apply(window, darkTitleBar);
        foreach (var editor in replyEditors)
        {
            editor.theme.SelectedIndex = theme.SelectedIndex;
            editor.ApplyTheme();
        }
        folders.Invalidate();
    }

    private void OpenRelatedSubjectSearch()
    {
        if (SelectedFolder is not { Folder: "Inbox" or "Sent" } source || openedEml is not null ||
            SelectedMessage is not { } message || string.IsNullOrWhiteSpace(message.Subject))
            return;
        string subject = MailSearch.RelatedSubject(message.Subject);
        if (subject.Length == 0)
            return;
        suppressSearchReload = true;
        try { search.Text = "subject:" + MailSearch.Quote(subject); }
        finally { suppressSearchReload = false; }
        if (mailPane.Panel1Collapsed)
            toggleMessageList.PerformClick();
        preserveSearchOnFolderChange = true;
        try { SelectFolder(source.Account, source.Folder == "Inbox" ? "Sent" : "Inbox"); }
        finally { preserveSearchOnFolderChange = false; }
        search.Focus();
    }

    private static int PreviewTextHeight(TextBox field, int width) =>
        TextRenderer.MeasureText(field.Text.Length == 0 ? " " : field.Text, field.Font,
            new Size(Math.Max(1, width), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl).Height;

    private void StyleButton(ButtonBase button, Color background, Color ink, Color border, Color hover, bool autoSize = true)
    {
        button.AutoSize = autoSize;
        button.TextChanged -= FitButtonLabel;
        button.TextChanged += FitButtonLabel;
        button.FontChanged -= FitButtonLabel;
        button.FontChanged += FitButtonLabel;
        FitButtonLabel(button, EventArgs.Empty);
        button.TextAlign = ContentAlignment.MiddleLeft;
        button.FlatStyle = FlatStyle.Flat;
        button.BackColor = background;
        button.ForeColor = ink;
        button.FlatAppearance.BorderSize = button == findRelatedBySubject || button == popOutPreview ||
            button == toggleMessageList ? 0 : 1;
        button.FlatAppearance.BorderColor = border;
        button.FlatAppearance.MouseOverBackColor = hover;
        button.FlatAppearance.MouseDownBackColor = hover;
        button.Paint -= PaintButton;
        button.Paint += PaintButton;
    }

    private static int ButtonLabelWidth(ButtonBase button)
    {
        if (button.Tag is ToolbarIcon.Info)
            return (int)Math.Ceiling(36 * button.DeviceDpi / 96f);
        if (button.Text.Length == 0)
            return 0;

        int textWidth = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        int iconWidth = button.Tag is ToolbarIcon ? button.Padding.Left : 0;
        return textWidth + iconWidth + 16;
    }

    private void FitButtonLabel(object? sender, EventArgs e)
    {
        if (sender is ButtonBase button)
        {
            if (button == findRelatedBySubject || button == popOutPreview || button == toggleMessageList ||
                button.Tag is ToolbarIcon.Info)
            {
                int controlWidth = LogicalToDeviceUnits(36);
                button.MinimumSize = new Size(controlWidth, button.MinimumSize.Height);
                button.Width = controlWidth;
                return;
            }
            int width = ButtonLabelWidth(button);
            if (button == exact)
                width += 4;
            if (button.Tag is ToolbarIcon.Send)
                width *= 2;
            button.MinimumSize = new Size(width, button.MinimumSize.Height);
        }
    }

    private void PaintButton(object? sender, PaintEventArgs e)
    {
        if (sender is not ButtonBase button || button.ClientSize.Width < 2 || button.ClientSize.Height < 2)
            return;

        var bounds = button.ClientRectangle;
        var appearance = button.FlatAppearance;
        bool isChecked = button is CheckBox { Checked: true } or RadioButton { Checked: true };
        bool hovered = button.Enabled && bounds.Contains(button.PointToClient(Cursor.Position));
        Color background = hovered ? appearance.MouseOverBackColor
            : isChecked ? appearance.CheckedBackColor : button.BackColor;
        Color ink = button.Enabled ? button.ForeColor : SystemColors.GrayText;
        using var fill = new SolidBrush(background);
        using var border = new Pen(appearance.BorderColor);
        e.Graphics.FillRectangle(fill, bounds);
        if (button == findRelatedBySubject || button == popOutPreview || button == toggleMessageList)
        {
            // Each shared edge is drawn only by the button on its right.
            e.Graphics.DrawLine(border, 0, 0, bounds.Width - 1, 0);
            e.Graphics.DrawLine(border, 0, 0, 0, bounds.Height - 1);
            if (button == toggleMessageList)
                e.Graphics.DrawLine(border, bounds.Width - 1, 0, bounds.Width - 1, bounds.Height - 1);
        }
        else
            e.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);

        var textBounds = Rectangle.Inflate(bounds, -6, -2);
        var alignment = button.TextAlign == ContentAlignment.MiddleLeft
            ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter;
        var textFlags = alignment | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        if (button == automaticRemoteContent)
            textFlags = (textFlags & ~TextFormatFlags.SingleLine) | TextFormatFlags.WordBreak;
        else if (button.Parent != composeFormatting)
            textFlags |= TextFormatFlags.EndEllipsis;
        if (button.Tag is ToolbarIcon icon)
        {
            if (button.Text.Length == 0)
                DrawToolbarIcon(e.Graphics, bounds, ink, icon);
            else
            {
                int iconWidth = button.Padding.Left;
                DrawToolbarIcon(e.Graphics, new Rectangle(textBounds.Left, bounds.Top, iconWidth, bounds.Height), ink, icon);
                textBounds.X += iconWidth;
                textBounds.Width = Math.Max(0, textBounds.Width - iconWidth);
            }
        }
        if (button == toggleMessageList)
        {
            float halfWidth = LogicalToDeviceUnits(6);
            float halfHeight = LogicalToDeviceUnits(4);
            float centerX = bounds.Width / 2f;
            float centerY = bounds.Height / 2f;
            bool pointsDown = mailPane.Panel1Collapsed;
            using var triangle = new SolidBrush(ink);
            var state = e.Graphics.Save();
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillPolygon(triangle, pointsDown
                ? [new PointF(centerX - halfWidth, centerY - halfHeight), new PointF(centerX + halfWidth, centerY - halfHeight), new PointF(centerX, centerY + halfHeight)]
                : [new PointF(centerX - halfWidth, centerY + halfHeight), new PointF(centerX + halfWidth, centerY + halfHeight), new PointF(centerX, centerY - halfHeight)]);
            e.Graphics.Restore(state);
        }
        else if (button.Text.Length > 0)
            TextRenderer.DrawText(e.Graphics, button.Text, button.Font, textBounds, ink, textFlags);

        if (showButtonFocus && button.Focused && bounds.Width > 8 && bounds.Height > 8)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -4, -4), ink, background);
    }

    private enum ToolbarIcon { Palette, NumberedList, BulletedList, Back, Send, Save, PaperClip, PopOut, Info }

    private static void DrawToolbarIcon(Graphics graphics, Rectangle bounds, Color ink, ToolbarIcon icon)
    {
        var state = graphics.Save();
        try
        {
            float scale = Math.Min(bounds.Height / 22f, graphics.DpiY / 96f);
            graphics.TranslateTransform(bounds.Left + bounds.Width / 2f - 8 * scale,
                bounds.Top + bounds.Height / 2f - 8 * scale);
            graphics.ScaleTransform(scale, scale);
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new Pen(ink, 1.1f);
            if (icon == ToolbarIcon.Info)
            {
                graphics.DrawEllipse(pen, 1, 1, 14, 14);
                using var dot = new SolidBrush(ink);
                graphics.FillEllipse(dot, 7.2f, 4, 1.6f, 1.6f);
                graphics.DrawLine(pen, 8, 7, 8, 12);
                graphics.DrawLine(pen, 6.5f, 12, 9.5f, 12);
            }
            else if (icon == ToolbarIcon.PopOut)
            {
                graphics.DrawLines(pen, [new Point(7, 3), new Point(2, 3), new Point(2, 14),
                    new Point(13, 14), new Point(13, 9)]);
                graphics.DrawLines(pen, [new Point(9, 1), new Point(15, 1), new Point(15, 7)]);
                graphics.DrawLine(pen, 7, 9, 15, 1);
            }
            else if (icon == ToolbarIcon.Back)
            {
                graphics.DrawLine(pen, 2, 8, 14, 8);
                graphics.DrawLines(pen, [new Point(7, 3), new Point(2, 8), new Point(7, 13)]);
            }
            else if (icon == ToolbarIcon.Send)
            {
                graphics.DrawPolygon(pen, [new Point(1, 6), new Point(15, 1), new Point(11, 15), new Point(7, 10)]);
                graphics.DrawLine(pen, 7, 10, 15, 1);
            }
            else if (icon == ToolbarIcon.Save)
            {
                graphics.DrawPolygon(pen, [new Point(2, 1), new Point(11, 1), new Point(14, 4),
                    new Point(14, 15), new Point(2, 15)]);
                graphics.DrawRectangle(pen, 5, 1, 5, 5);
                graphics.DrawRectangle(pen, 5, 9, 6, 6);
            }
            else if (icon == ToolbarIcon.PaperClip)
            {
                using var clip = new System.Drawing.Drawing2D.GraphicsPath();
                clip.AddLine(9, 5, 4.5f, 9.5f);
                clip.AddBezier(4.5f, 9.5f, 3, 11, 5, 13, 6.5f, 11.5f);
                clip.AddLine(6.5f, 11.5f, 13, 5);
                clip.AddBezier(13, 5, 15.5f, 2.5f, 12, -1, 9.5f, 1.5f);
                clip.AddLine(9.5f, 1.5f, 3, 8);
                clip.AddBezier(3, 8, -1, 12, 4, 17, 8, 13);
                clip.AddLine(8, 13, 14, 7);
                graphics.DrawPath(pen, clip);
            }
            else if (icon == ToolbarIcon.Palette)
            {
                using var outline = new System.Drawing.Drawing2D.GraphicsPath();
                outline.AddBezier(15, 8, 15, 0, 3, 0, 1, 6);
                outline.AddBezier(1, 6, -1, 13, 7, 17, 10, 13);
                outline.AddBezier(10, 13, 11, 11, 8, 11, 10, 9);
                outline.AddBezier(10, 9, 12, 8, 15, 11, 15, 8);
                graphics.DrawPath(pen, outline);
                using var dot = new SolidBrush(ink);
                graphics.FillEllipse(dot, 3, 7, 2, 2);
                graphics.FillEllipse(dot, 5, 4, 2, 2);
                graphics.FillEllipse(dot, 9, 4, 2, 2);
            }
            else
            {
                if (icon == ToolbarIcon.NumberedList)
                {
                    graphics.DrawLine(pen, 3, 1, 3, 4);
                    graphics.DrawLines(pen, [new Point(1, 6), new Point(4, 6), new Point(1, 10), new Point(4, 10)]);
                    graphics.DrawLines(pen, [new Point(1, 12), new Point(4, 12), new Point(4, 15), new Point(1, 15)]);
                    graphics.DrawLine(pen, 2, 13.5f, 4, 13.5f);
                }
                using var dot = new SolidBrush(ink);
                foreach (int y in new[] { 2, 8, 14 })
                {
                    if (icon == ToolbarIcon.BulletedList)
                        graphics.FillEllipse(dot, 1.5f, y - 1.5f, 3, 3);
                    graphics.DrawLine(pen, 7, y, 15, y);
                }
            }
        }
        finally
        {
            graphics.Restore(state);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.S) && (messages.ContainsFocus || preview.ContainsFocus))
        {
            _ = ExportMessagesAsync(true);
            return true;
        }
        if (keyData == (Keys.Control | Keys.O))
        {
            _ = PickEmlAsync();
            return true;
        }
        if (keyData == (Keys.Control | Keys.F))
        {
            if (preview.ContainsFocus)
            {
                if (htmlPreview is { Visible: true } html)
                    _ = html.ShowFindAsync();
                else
                    previewBody.ShowFind();
                return true;
            }
            if (FocusFolderSearch())
                return true;
        }
        if (keyData == Keys.Escape && search.Focused && search.TextLength > 0)
        {
            search.Clear();
            return true;
        }
        if (keyData == (Keys.Control | Keys.Shift | Keys.S) && messages.ContainsFocus)
        {
            SortMessagesByColumn(messages.CurrentCell?.ColumnIndex ?? sortColumn);
            return true;
        }
        if (keyData == Keys.Delete && (messages.ContainsFocus || preview.ContainsFocus))
        {
            _ = DeleteSelectedMessages();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool FocusFolderSearch()
    {
        if (!search.CanFocus)
            return false;
        search.Focus();
        search.SelectAll();
        return true;
    }

    bool IMessageFilter.PreFilterMessage(ref Message message)
    {
        if (!IsHandleCreated || (ActiveForm != this && message.HWnd != Handle))
            return false;

        // Include both client-area and title-bar mouse button presses.
        bool mouse = message.Msg is 0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020B or 0x020D
            or 0x00A1 or 0x00A3 or 0x00A4 or 0x00A6 or 0x00A7 or 0x00A9 or 0x00AB or 0x00AD;
        bool keyboard = message.Msg is 0x0100 or 0x0104;
        if ((mouse || keyboard) && showButtonFocus != keyboard)
        {
            showButtonFocus = keyboard;
            Invalidate(true);
        }

        return false;
    }

    private void DrawFolder(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0)
            return;

        bool selected = Equals(folders.Items[e.Index], SelectedFolder) || Equals(folders.Items[e.Index], highlightedDropFolder);
        using var background = new SolidBrush(selected ? selectedBackground : folders.BackColor);
        var rowBounds = new Rectangle(0, e.Bounds.Y, folders.ClientSize.Width, e.Bounds.Height);
        e.Graphics.FillRectangle(background, rowBounds);
        var textBounds = new Rectangle(10, rowBounds.Y, Math.Max(0, rowBounds.Width - 10), rowBounds.Height);
        var entry = (FolderEntry)folders.Items[e.Index];
        var count = entry.Folder is null ? null : entry.Account.Counts.GetValueOrDefault(entry.Folder);
        int unreadCount = count?.Unread ?? 0;
        var font = entry.Folder is null || unreadCount > 0 ? unreadFont : folders.Font;
        string label = entry.Folder is null
            ? $"{(entry.Account.Expanded ? "▾" : "▸")} {entry.Account.DisplayName}"
            : count is not { HasCounts: true } ? $"    {entry.FolderTitle}" :
                $"    {entry.FolderTitle} ({unreadCount})";
        TextRenderer.DrawText(e.Graphics, label, font, textBounds,
            selected ? selectedText : folders.ForeColor, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if ((e.State & DrawItemState.Focus) != 0 && (e.State & DrawItemState.NoFocusRect) == 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, rowBounds, folders.ForeColor, background.Color);
    }

    private void AddFlagColumn(string name, string icon, int width, bool editable = false)
    {
        var column = new DataGridViewCheckBoxColumn
        {
            Name = name, HeaderText = icon, ToolTipText = name, Width = width,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = !editable,
            SortMode = DataGridViewColumnSortMode.Programmatic
        };
        column.HeaderCell.Style.Font = flagIconFont;
        column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
        messages.Columns.Add(column);
    }

    private Dictionary<(Guid Id, bool ReadFlag), bool>? folderLoadFlagOverrides;

    private async Task ShowFolder(MailSummary? selected = null, bool debounce = false,
        bool refreshCounts = false, bool showRefreshStatus = false, bool backgroundRefresh = false,
        bool clearingSearch = false, bool prioritizeCurrentFolder = false,
        bool skipFolderCounts = false, TimeSpan? refreshTimeout = null, Action<bool>? summaryLoadingChanged = null,
        Action<int>? summaryProgress = null)
    {
        if (backgroundShutdown || SelectedFolder is not { Folder: { } folder } entry || IsDisposed)
            return;

        var reminderMessage = pendingReminderMessage is { } reminder && reminder.Folder == entry
            ? reminder.MessageId : (Guid?)null;
        pendingReminderMessage = null;
        folderLoad?.Cancel();
        // Keep explicit cancellation (including another Check click) separate from inactivity.
        using var load = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
        using var progressDeadline = new ProgressDeadline(load.Token, refreshTimeout);
        folderLoad = load;
        PauseBackgroundCacheForFolderLoad();
        var token = progressDeadline.Cancellation.Token;
        var mailbox = entry.Account.Mailbox;
        var flagOverrides = flagUpdates.Where(pair => ReferenceEquals(pair.Key.Mailbox, mailbox))
            .ToDictionary(pair => (pair.Key.Id, pair.Key.ReadFlag), pair => pair.Value.Value);
        folderLoadFlagOverrides = flagOverrides;
        if (pendingFolderRead is { } pendingRead && pendingRead.Entry == entry &&
            ReferenceEquals(pendingRead.Mailbox, mailbox))
            foreach (Guid id in pendingRead.OriginalRead.Keys)
                flagOverrides[(id, true)] = true;
        var activity = showRefreshStatus && mailbox is not null ? BeginBatchActivity(CheckingForMailStatus) : null;
        searchStatus.Hide();
        bool receivedBatch = false;
        bool seededSearch = false;
        bool mergedFirstBatch = false;
        bool reminderSelected = false;
        Task reminderPreview = Task.CompletedTask;
        Task<IReadOnlyList<MailSummary>> cachedSearch = Task.FromResult<IReadOnlyList<MailSummary>>([]);
        var publishedIds = new HashSet<Guid>();
        try
        {
            if (debounce)
                await Task.Delay(SearchDelayMilliseconds, token);

            await LoadTooltipContactsAsync(entry.Account, token);
            token.ThrowIfCancellationRequested();
            string query = search.Text;
            bool cacheable = database is not null && (mailbox is ServerMailbox || mailbox is null) && string.IsNullOrWhiteSpace(query);
            string? connectionKey = cacheable ? entry.Account.ConnectionKey() : null;
            string? cacheRevision = null;
            if (connectionKey is not null)
            {
                bool readCachedRows = messages.Rows.Count == 0 || debounce || clearingSearch || reminderMessage is not null;
                var cache = await Task.Run(() =>
                {
                    string? revision = ReadFolderCacheRevision(entry.Account.Id, folder);
                    var rows = readCachedRows ? ReadCachedFolder(entry, folder, connectionKey) : [];
                    return (Revision: revision, Rows: rows);
                }, token);
                token.ThrowIfCancellationRequested();
                cacheRevision = cache.Revision;
                var cached = cache.Rows;
                if (readCachedRows && (cached.Count > 0 || clearingSearch))
                {
                    SetCachedFolder(cached.Count > 0);
                    RenderFolder(cached.Where(IsVisibleDuringMove).Select(mail => ApplyFlagOverrides(mail)).ToArray(), selected,
                        preserveScrollAnchor: !debounce && !clearingSearch);
                    _ = ShowPreview();
                    if (reminderMessage is { } cachedTarget && cached.Any(mail => mail.Id == cachedTarget))
                    {
                        reminderMessage = null;
                        reminderSelected = true;
                        reminderPreview = SelectReminderMessageAsync(cachedTarget);
                    }
                }
            }

            if (database is { } store && (mailbox is ServerMailbox || mailbox is null) && !string.IsNullOrWhiteSpace(query))
                cachedSearch = PublishCachedSearchAsync(store, entry.Account.ConnectionKey(), query);

            if (mailbox is null || mailbox is ServerMailbox && NetworkUnavailable())
            {
                await cachedSearch;
                token.ThrowIfCancellationRequested();
                UpdateOfflineIndicator();
                return;
            }

            // Stop cancels only the server request. Let any local cache read finish.
            using var serverSearch = !string.IsNullOrWhiteSpace(query) && MailSearch.Parse(query) is { Valid: true, IsEmpty: false }
                ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            var requestToken = serverSearch?.Token ?? token;
            void StopServerSearch(object? sender, EventArgs args)
            {
                if (ReferenceEquals(folderLoad, load))
                {
                    searchStatus.Hide();
                    serverSearch!.Cancel();
                }
            }
            if (serverSearch is not null)
            {
                stopSearch.Click += StopServerSearch;
                searchStatus.Show();
            }
            IReadOnlyList<MailSummary> folderMail;
            try
            {
                folderMail = mailbox switch
                {
                    ServerMailbox server =>
                        await server.ListAsync(folder, query, requestToken, batch =>
                        {
                            if (!requestToken.IsCancellationRequested)
                                PublishBatch(batch);
                        }, prioritizedMessage: reminderMessage,
                            cachedSearchMatches: cachedSearch, syncProgress: progressDeadline.ReportProgress,
                            summaryLoadingChanged: loading =>
                            {
                                progressDeadline.ReportProgress();
                                summaryLoadingChanged?.Invoke(loading);
                            }, summaryProgress: summaryProgress,
                            downloads: connectionKey is null ? null : new ArrivalDownloads(database!, entry.Account.Id,
                                folder, connectionKey, server, requestToken, progress: progressDeadline.ReportProgress)),
                    _ => await mailbox.ListAsync(folder, query, requestToken)
                };
                requestToken.ThrowIfCancellationRequested();
            }
            catch (Exception) when (requestToken.IsCancellationRequested && !token.IsCancellationRequested)
            {
                await cachedSearch;
                return;
            }
            finally
            {
                stopSearch.Click -= StopServerSearch;
                if (ReferenceEquals(folderLoad, load) && !IsDisposed)
                    searchStatus.Hide();
            }
            await cachedSearch;
            token.ThrowIfCancellationRequested();
            if (IsDisposed)
                return;

            entry.Account.ConnectionFailed = false;
            UpdateOfflineIndicator();
            if (batchStatus.Text == SavedMessagesStatus)
                batchBar.Hide();
            var current = SelectedMessage;
            bool wasCached = showingCachedFolder;
            selected = current;
            SetCachedFolder(false);
            if (receivedBatch && !seededSearch && !mergedFirstBatch)
                SortPublishedRows();
            else
                RenderFolder(folderMail
                    .Where(IsVisibleDuringMove).Select(mail => ApplyFlagOverrides(mail)).ToArray(), selected,
                    preserveScrollAnchor: (!debounce && !clearingSearch) || receivedBatch || seededSearch,
                    preserveSelection: seededSearch);
            loadedUnfilteredFolder = string.IsNullOrWhiteSpace(query) ? entry : null;
            if (loadedUnfilteredFolder is not null && !IsPendingMoveSource())
            {
                if (mailbox is ServerMailbox loaded)
                    pendingFolderCounts.Remove((loaded, folder));
                SetFolderCount(entry.Account, folder, folderMail.Count(mail => !ApplyFlagOverrides(mail).Read), folderMail.Count, listIsCurrent: true);
                if (mailbox is ServerMailbox && skipFolderCounts)
                    _ = SavePublishedCountsAsync(entry.Account);
            }
            if (reminderMessage is { } targetId && folderMail.Any(mail => mail.Id == targetId))
            {
                reminderPreview = SelectReminderMessageAsync(targetId);
                reminderSelected = true;
                current = SelectedMessage;
            }
            var displayed = SelectedMessage;
            bool keepPreview = current?.Id == displayed?.Id && (reminderSelected ||
                seededSearch && current is not null && (previewContent is not null || previewLoad is not null) ||
                !seededSearch && !wasCached && (receivedBatch || backgroundRefresh || prioritizeCurrentFolder));
            if (keepPreview && displayed is not null)
                RefreshPreviewDetails(displayed, entry, mailbox);
            var preview = keepPreview ? Task.CompletedTask : ShowPreview();
            if (connectionKey is not null && !IsPendingMoveSource())
            {
                var cacheMail = flagOverrides.Count > 0
                    ? folderMail.Select(mail => ApplyFlagOverrides(mail, confirmedOnly: true)).ToArray()
                    : folderMail;
                await Task.Run(() => WriteCachedFolder(entry, folder, connectionKey, cacheMail,
                    onlyIfUnchanged: true, expectedRevision: cacheRevision), token);
                token.ThrowIfCancellationRequested();
                QueueBackgroundCache(entry, cacheMail);
            }
            // Manual and startup checks can finish while the independent preview request continues.
            if (!skipFolderCounts || refreshTimeout is null)
                await Task.WhenAll(preview, reminderPreview, skipFolderCounts ? Task.CompletedTask :
                    RefreshFolderCounts(entry.Account, mailbox, refreshCounts, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (refreshTimeout is not null && !load.IsCancellationRequested &&
                ReferenceEquals(folderLoad, load) && !IsDisposed)
                ShowBatchStatus("The mail server stopped responding. Loaded messages are still available; try again to continue.");
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !IsDisposed)
            {
                entry.Account.ConnectionFailed = true;
                UpdateOfflineIndicator();
                await cachedSearch;
                if (token.IsCancellationRequested || IsDisposed)
                    return;
                ShowFolderLoadError(MailOperationError(error,
                    receivedBatch ? "Could not load the remaining messages." : "Could not load the folder."));
            }
        }
        finally
        {
            EndBatchActivity(activity);
            if (ReferenceEquals(folderLoad, load))
            {
                folderLoad = null;
                folderLoadFlagOverrides = null;
                ResumeBackgroundCache();
                if (!IsDisposed)
                    searchStatus.Hide();
            }
            if (reminderMessage is { } target && !token.IsCancellationRequested && !IsDisposed &&
                SelectedFolder == entry && string.IsNullOrWhiteSpace(search.Text))
                await SelectReminderMessageAsync(target);
        }

        async Task<IReadOnlyList<MailSummary>> PublishCachedSearchAsync(LocalDatabase store, string key, string query)
        {
            IReadOnlyList<MailSummary> cached;
            try
            {
                cached = await Task.Run(() => store.SearchFolderCache(entry.Account.Id, folder, key, query, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return []; }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
            {
                cached = [];
            }

            if (token.IsCancellationRequested || IsDisposed || SelectedFolder != entry)
                return [];

            if (receivedBatch)
                return cached;

            var rows = cached.Where(IsVisibleDuringMove).Select(mail => ApplyFlagOverrides(mail)).ToArray();
            seededSearch = rows.Length > 0;
            SetCachedFolder(seededSearch);
            foreach (var mail in rows)
                publishedIds.Add(mail.Id);
            RenderFolder(rows, SelectedMessage, preserveScrollAnchor: !debounce);
            _ = ShowPreview();
            return cached;
        }

        void PublishBatch(IReadOnlyList<MailSummary> batch)
        {
            PublishBatchCore(batch);
            if (reminderMessage is not { } target || token.IsCancellationRequested || IsDisposed ||
                SelectedFolder != entry || !batch.Any(mail => mail.Id == target))
                return;

            // Select synchronously as soon as the target row exists; preview loading runs alongside the list.
            reminderMessage = null;
            reminderSelected = true;
            reminderPreview = SelectReminderMessageAsync(target);
        }

        void PublishBatchCore(IReadOnlyList<MailSummary> batch)
        {
            if (token.IsCancellationRequested || IsDisposed || SelectedFolder != entry ||
                mergedFirstBatch && !showingCachedFolder)
                return;
            var newRows = batch.Where(mail => IsVisibleDuringMove(mail) && publishedIds.Add(mail.Id))
                .Select(mail => ApplyFlagOverrides(mail)).ToArray();
            if (!receivedBatch)
            {
                receivedBatch = true;
                if (!seededSearch)
                {
                    // Keep the full list while refreshing: a partial batch may not contain the scroll anchor.
                    if ((showingCachedFolder || loadedUnfilteredFolder == entry) &&
                        string.IsNullOrWhiteSpace(search.Text) && messages.Rows.Count > 0)
                    {
                        mergedFirstBatch = true;
                        var existing = messages.Rows.Cast<DataGridViewRow>().Select(row => (MailSummary)row.Tag!);
                        var current = SelectedMessage;
                        RenderFolder(newRows.Concat(existing).DistinctBy(mail => mail.Id).ToArray(), current);
                        if (showingCachedFolder && current is not null && publishedIds.Contains(current.Id))
                            _ = ShowPreview();
                        return;
                    }
                    SetCachedFolder(false);
                    RenderFolder(newRows, selected, preserveScrollAnchor: !debounce && !clearingSearch);
                    _ = ShowPreview();
                    return;
                }
            }

            if (mergedFirstBatch)
            {
                if (!reminderSelected && showingCachedFolder && SelectedMessage is { } current && newRows.Any(mail => mail.Id == current.Id))
                    _ = ShowPreview();
                return;
            }

            rebuildingRows = true;
            try
            {
                // Other operations can insert rows while this load is awaiting the next batch.
                var present = messages.Rows.Cast<DataGridViewRow>()
                    .Select(row => ((MailSummary)row.Tag!).Id).ToHashSet();
                var rows = SortFolder(newRows).Where(mail => present.Add(mail.Id))
                    .Select(CreateMessageRow).ToArray();
                if (rows.Length > 0)
                    messages.Rows.AddRange(rows);
                if (!selectionMade)
                    messages.ClearSelection();
            }
            finally
            {
                rebuildingRows = false;
                UpdateMessageSelectionCount();
            }
            if (pendingFolderSelection is { } remembered &&
                newRows.Any(mail => mail.Id == remembered.Id))
            {
                RenderFolder(messages.Rows.Cast<DataGridViewRow>().Select(row => (MailSummary)row.Tag!).ToArray(), remembered);
                _ = ShowPreview();
            }
        }

        bool IsPendingMoveSource() =>
            mailbox is not null && pendingMoves.ContainsKey((entry, mailbox));

        bool IsVisibleDuringMove(MailSummary mail) =>
            mailbox is null || ((!pendingMoves.TryGetValue((entry, mailbox), out var ids) || !ids.Contains(mail.Id)) &&
                (folder != "Drafts" || !sendingSessions.Any(session => session.HideSendingDraft &&
                    session.EditingServerDraft is { } draft && ReferenceEquals(draft.Mailbox, mailbox) && draft.Id == mail.Id)));

        void ShowFolderLoadError(string message)
        {
            if (showingCachedFolder)
            {
                if (previewContent is null && SelectedMessage is not null)
                    SetPreviewBody("This message body is not saved on this computer. Connect to the mail server to read it.");
                if (!backgroundRefresh && !updatingMessageFolders)
                    ShowBatchStatus(SavedMessagesStatus);
            }
            else if (!backgroundRefresh)
                ThemedPopup.Show(this, message, Text);
        }

        MailSummary ApplyFlagOverrides(MailSummary mail, bool confirmedOnly = false)
        {
            if (flagOverrides.TryGetValue((mail.Id, true), out bool read) && CanApply(true))
                mail = mail with { Read = read };
            if (flagOverrides.TryGetValue((mail.Id, false), out bool star) && CanApply(false))
                mail = mail with { Star = star };
            return mail;

            bool CanApply(bool readFlag) => !confirmedOnly ||
                (!(readFlag && pendingFolderRead is { } bulk && bulk.Entry == entry &&
                    ReferenceEquals(bulk.Mailbox, mailbox) && bulk.OriginalRead.ContainsKey(mail.Id)) &&
                (mailbox is null || !flagUpdates.TryGetValue((mailbox, mail.Id, readFlag), out var update) ||
                    update.Save.IsCompletedSuccessfully));
        }
    }

    private void TryScrollMessagesTo(int index)
    {
        if (!messages.Visible || index < 0 || index >= messages.Rows.Count ||
            messages.DisplayedRowCount(includePartialRow: true) == 0 ||
            messages.Rows[index] is not { Visible: true, Frozen: false })
            return;

        try
        {
            messages.FirstDisplayedScrollingRowIndex = index;
        }
        catch (InvalidOperationException)
        {
            // WinForms can reject scrolling while the grid is being laid out.
        }
    }

    private void SortMessagesByColumn(int column)
    {
        messages.Columns[sortColumn].HeaderCell.SortGlyphDirection = SortOrder.None;
        descending = column == sortColumn ? !descending : column is 1 or 2 or 5;
        sortColumn = column;
        SortPublishedRows(preserveScrollAnchor: false);
        messages.Columns[sortColumn].HeaderCell.SortGlyphDirection =
            descending ? SortOrder.Descending : SortOrder.Ascending;
    }

    private void SortPublishedRows(bool preserveScrollAnchor = true)
    {
        var rows = messages.Rows.Cast<DataGridViewRow>().ToArray();
        var ordered = SortFolder(rows, row => (MailSummary)row.Tag!).ToArray();
        if (rows.SequenceEqual(ordered))
            return;

        var selected = selectionMade ? rows.Where(row => row.Selected).ToArray() : [];
        var current = messages.CurrentCell;
        int firstRow = messages.FirstDisplayedScrollingRowIndex;
        var top = preserveScrollAnchor && firstRow >= 0 ? rows[firstRow] : null;
        // Row identity remains unique even when multiple rows have the same message ID.
        var positions = ordered.Select((row, index) => (row, index))
            .ToDictionary(item => item.row, item => item.index);
        rebuildingRows = true;
        try
        {
            messages.Sort(new PublishedRowOrder(positions));
            messages.CurrentCell = current;
            if (preserveScrollAnchor && firstRow == 0)
                TryScrollMessagesTo(0);
            else if (top is not null)
                TryScrollMessagesTo(top.Index);
            messages.ClearSelection();
            foreach (var row in selected)
                row.Selected = true;
        }
        finally
        {
            rebuildingRows = false;
            UpdateMessageSelectionCount();
        }
    }

    private sealed class PublishedRowOrder(Dictionary<DataGridViewRow, int> positions) : System.Collections.IComparer
    {
        public int Compare(object? left, object? right)
        {
            return positions[(DataGridViewRow)left!].CompareTo(positions[(DataGridViewRow)right!]);
        }
    }

    private void SetCachedFolder(bool cached)
    {
        showingCachedFolder = cached;
    }

    private IReadOnlyList<MailSummary> ReadCachedFolder(FolderEntry entry, string folder, string connectionKey)
    {
        try
        {
            var rows = database!.LoadFolderCache(entry.Account.Id, folder, connectionKey);
            if (rows.Any(mail => mail.TnefOnly))
            {
                var paperclips = entry.Account.ResolvedPaperclips;
                try
                {
                    foreach (var id in database.UnpackedFiles(entry.Account.Id, folder, connectionKey))
                        paperclips.TryAdd(id, true);
                }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }
            return rows;
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private string? ReadFolderCacheRevision(Guid account, string folder)
    {
        try { return database!.GetFolderCacheRevision(account, folder); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    private void WriteCachedFolder(FolderEntry entry, string folder, string connectionKey, IReadOnlyList<MailSummary> summaries,
        bool onlyIfUnchanged = false, string? expectedRevision = null)
    {
        try
        {
            database!.SaveFolderCache(entry.Account.Id, folder, connectionKey, summaries, onlyIfUnchanged, expectedRevision);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // A cache write failure does not prevent the live folder from working.
        }
    }

    private async Task SaveOpenedPreviewAsync(MailAccount account, MailSummary mail, string key, MailContent content)
    {
        // A completed download remains useful when the user immediately selects another row.
        try
        {
            await Task.Run(() => WriteCachedBody(account, mail, key, content, completePreview: true),
                mailboxLifetime.Token);
        }
        catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (mailboxLifetime.IsCancellationRequested) { }
    }

    private void WriteCachedBody(MailAccount account, MailSummary summary, string connectionKey, MailContent content,
        bool completePreview = false)
    {
        try
        {
            database!.SaveMessageBody(account.Id, summary.Folder, connectionKey, summary.Id, content, completePreview);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // The message remains available from the server.
        }
    }

    private void SetFolderCount(MailAccount account, string folder, int unread, int total, bool listIsCurrent = false)
    {
        var count = account.Counts.GetValueOrDefault(folder);
        var updated = new FolderCount(Math.Clamp(unread, 0, total), total, count?.LabelName);
        if (count == updated)
        {
            if (!listIsCurrent && NeedsFolderListRetry(account, folder))
                QueueFolderListRefresh(account, folder);
            return;
        }

        account.Counts = new Dictionary<string, FolderCount>(account.Counts) { [folder] = updated };
        folders.Invalidate();
        if (!listIsCurrent)
            QueueFolderListRefresh(account, folder);
    }

    private void AdjustFolderCount(MailAccount account, string folder, int unreadDelta, int totalDelta)
    {
        if (account.Counts.GetValueOrDefault(folder) is { HasCounts: true } count)
            // Saving a read flag already updates the cached row. Don't cancel prefetch
            // and relist the entire folder every time the reader moves to the next mail.
            SetFolderCount(account, folder, count.Unread + unreadDelta, Math.Max(0, count.Total + totalDelta),
                listIsCurrent: totalDelta == 0);
    }

    private readonly Dictionary<(MailAccount, IMailbox), Task> folderCountRefreshes = new();

    private async Task RefreshFolderCounts(MailAccount account, IMailbox? mailbox, bool force, CancellationToken token)
    {
        if (mailbox is null || token.IsCancellationRequested ||
            (!force && DateTimeOffset.UtcNow - account.CountsUpdatedAt < TimeSpan.FromSeconds(30)))
            return;

        var key = (account, mailbox);
        if (!folderCountRefreshes.TryGetValue(key, out var refresh))
        {
            refresh = RefreshFolderCountsCoreAsync(account, mailbox, mailboxLifetime.Token);
            folderCountRefreshes.Add(key, refresh);
        }
        try
        {
            await refresh.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshFolderCountsCoreAsync(MailAccount account, IMailbox mailbox, CancellationToken token)
    {
        await Task.Yield();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try { await RunAccountCheckAsync(() => RefreshFolderCountsUnboundedAsync(account, mailbox, deadline.Token), deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        finally { folderCountRefreshes.Remove((account, mailbox)); }
        if (deadline.IsCancellationRequested && !token.IsCancellationRequested && !IsDisposed &&
            ReferenceEquals(account.Mailbox, mailbox))
        {
            account.ConnectionFailed = true;
            UpdateOfflineIndicator();
        }
    }

    private async Task RefreshFolderCountsUnboundedAsync(MailAccount account, IMailbox mailbox, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            var counts = await mailbox.GetFolderCountsAsync(token);
            if (!IsDisposed && !token.IsCancellationRequested && accounts.Contains(account) && ReferenceEquals(account.Mailbox, mailbox))
            {
                account.ConnectionFailed = false;
                UpdateOfflineIndicator();
                account.CountsUpdatedAt = DateTimeOffset.UtcNow;
                UpdateSidebarCounts(account, counts);
                if (mailbox is ServerMailbox)
                    await SavePublishedCountsAsync(account);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && !IsDisposed && ReferenceEquals(account.Mailbox, mailbox))
            {
                account.ConnectionFailed = true;
                UpdateOfflineIndicator();
            }
            // Keep the last counts if STATUS fails. Folder contents remain usable.
        }
    }

    private Task countSave = Task.CompletedTask;

    private Task SavePublishedCountsAsync(MailAccount account)
    {
        if (database is null || backgroundShutdown || IsDisposed) return Task.CompletedTask;
        var snapshot = account.Counts;
        string key = account.ConnectionKey();
        return countSave = SaveAsync(countSave);

        async Task SaveAsync(Task previous)
        {
            await previous;
            if (IsDisposed || backgroundShutdown || !accounts.Contains(account) ||
                !ReferenceEquals(snapshot, account.Counts) || key != account.ConnectionKey()) return;
            try { await Task.Run(() => database.SaveCachedFolderCounts(account.Id, key, snapshot)); }
            catch (Microsoft.Data.Sqlite.SqliteException) { } // The next refresh saves a fresh snapshot.
        }
    }

    private IEnumerable<MailSummary> SortFolder(IReadOnlyList<MailSummary> folderMail) =>
        SortFolder(folderMail, mail => mail);

    private IEnumerable<T> SortFolder<T>(IReadOnlyList<T> rows, Func<T, MailSummary> summary) => sortColumn switch
        {
            0 => Sort(rows, row => summary(row).Read, summary),
            1 => Sort(rows, row => summary(row).Star, summary),
            2 => Sort(rows, row => ShowPaperclip(summary(row)), summary),
            3 => Sort(rows, row => summary(row).Subject, summary),
            4 => Sort(rows, row => GridCorrespondents(summary(row)), summary),
            _ => descending ? rows.OrderByDescending(row => summary(row).Date) : rows.OrderBy(row => summary(row).Date)
        };

    private void RenderFolder(IReadOnlyList<MailSummary> folderMail, MailSummary? selected,
        bool preserveScrollAnchor = true, bool preserveSelection = false)
    {
        selected ??= pendingFolderSelection;
        var currentId = (messages.CurrentCell?.OwningRow?.Tag as MailSummary)?.Id;
        int currentColumn = messages.CurrentCell?.ColumnIndex ?? 3;
        var selectedIds = selectionMade
            ? messages.SelectedRows.Cast<DataGridViewRow>().Select(row => ((MailSummary)row.Tag!).Id).ToHashSet()
            : new HashSet<Guid>();
        if (selectedIds.Count == 0 && selected is not null)
            selectedIds.Add(selected.Id);

        int firstRow = preserveScrollAnchor ? messages.FirstDisplayedScrollingRowIndex : -1;
        var anchor = firstRow >= 0 ? messages.Rows[firstRow].Tag as MailSummary : null;
        var existingRows = messages.Rows.Cast<DataGridViewRow>().ToArray();
        var reusable = existingRows.Where(row => row.Tag is MailSummary)
            .GroupBy(row => ((MailSummary)row.Tag!).Id).ToDictionary(group => group.Key, group => group.First());

        rebuildingRows = true;
        try
        {
            var selectedRows = new List<DataGridViewRow>();
            var rows = new List<DataGridViewRow>();
            int anchorIndex = -1;
            // Cache and server results may contain the same message more than once.
            foreach (var mail in SortFolder(folderMail.DistinctBy(mail => mail.Id).ToArray()))
            {
                var row = reusable.TryGetValue(mail.Id, out var existing) ? existing : CreateMessageRow(mail);
                if (!Equals(row.Tag, mail))
                    UpdateMessageRow(row, mail);
                int index = rows.Count;
                rows.Add(row);
                if (selectedIds.Contains(mail.Id))
                    selectedRows.Add(row);
                if (mail.Id == anchor?.Id)
                    anchorIndex = index;
            }
            // Keep cells (and their UI Automation identities) alive across refreshes.
            // Replacing an unchanged folder creates thousands of new native providers.
            if (!existingRows.SequenceEqual(rows))
            {
                if (preserveSelection)
                {
                    // Reconcile server search results in place so the selected row stays attached.
                    var retained = rows.ToHashSet();
                    foreach (var row in existingRows.Where(row => !retained.Contains(row)))
                        messages.Rows.Remove(row);
                    foreach (var row in rows.Where(row => row.DataGridView != messages))
                        messages.Rows.Add(row);
                    var positions = rows.Select((row, index) => (row, index))
                        .ToDictionary(item => item.row, item => item.index);
                    if (positions.Count > 0)
                        messages.Sort(new PublishedRowOrder(positions));
                }
                else
                {
                    messages.Rows.Clear();
                    if (rows.Count > 0)
                        messages.Rows.AddRange(rows.ToArray());
                }
            }

            messages.Columns[sortColumn].HeaderCell.SortGlyphDirection =
                descending ? SortOrder.Descending : SortOrder.Ascending;
            var currentRow = selectedRows.FirstOrDefault(row => ((MailSummary)row.Tag!).Id == currentId)
                ?? selectedRows.FirstOrDefault();
            var currentCell = currentRow?.Cells[currentColumn];
            if (!ReferenceEquals(messages.CurrentCell, currentCell))
                messages.CurrentCell = currentCell;
            if (firstRow >= 0)
                // Stay at the top for incoming mail; otherwise keep the visible message anchored.
                TryScrollMessagesTo(firstRow == 0 ? 0 :
                    anchorIndex >= 0 ? anchorIndex : Math.Min(firstRow, messages.Rows.Count - 1));

            var selectedSet = selectedRows.ToHashSet();
            foreach (var row in rows)
            {
                bool select = selectedSet.Contains(row);
                if (row.Selected != select)
                    row.Selected = select;
            }
            selectionMade = selectedRows.Count > 0;
            selectedMessageId = SelectedMessage?.Id;
            if (pendingFolderSelection is { } remembered && selectedRows.Any(row => ((MailSummary)row.Tag!).Id == remembered.Id))
            {
                pendingFolderSelection = null;
                TryScrollMessagesTo(selectedRows.First(row => ((MailSummary)row.Tag!).Id == remembered.Id).Index);
            }
        }
        finally
        {
            rebuildingRows = false;
            UpdateMessageSelectionCount();
        }
    }

    private string GridCorrespondents(MailSummary mail) =>
        mail.GetCorrespondentAddresses(SelectedFolder?.Account.Email.Trim());

    private int AddMessageRow(MailSummary mail, int? insertAt = null)
    {
        var row = CreateMessageRow(mail);
        if (insertAt is { } position && position < messages.Rows.Count)
        {
            messages.Rows.Insert(position, row);
            return position;
        }
        return messages.Rows.Add(row);
    }

    private DataGridViewRow CreateMessageRow(MailSummary mail)
    {
        var row = new MessageRow();
        row.CreateCells(messages);
        UpdateMessageRow(row, mail);
        return row;
    }

    private bool ShowPaperclip(MailSummary mail) =>
        SelectedFolder?.Account.ResolvedPaperclips.TryGetValue(mail.Id, out bool resolved) == true
            ? resolved : mail.Attachments && !mail.TnefOnly;

    private void UpdatePaperclip(MailAccount account, Guid messageId, bool hasFiles, string? unpackedFolder = null)
    {
        account.ResolvedPaperclips.TryRemove(messageId, out _);
        account.ResolvedPaperclips.TryAdd(messageId, hasFiles);
        if (unpackedFolder is not null && database is { } store)
        {
            string key = account.ConnectionKey();
            _ = Task.Run(() =>
            {
                try { store.RememberUnpackedFiles(account.Id, unpackedFolder, key, messageId); }
                catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException or ObjectDisposedException) { }
            });
        }
        if (IsDisposed || SelectedFolder?.Account != account)
            return;
        var row = messages.CurrentRow;
        if (row?.Tag is not MailSummary current || current.Id != messageId)
            row = messages.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is MailSummary mail && mail.Id == messageId);
        if (row is null || Equals(row.Cells[2].Value, hasFiles))
            return;
        row.Cells[2].Value = hasFiles;
        if (sortColumn == 2 && !rebuildingRows)
            SortPublishedRows();
    }

    private void UpdateMessageRow(DataGridViewRow row, MailSummary mail)
    {
        string correspondents = GridCorrespondents(mail);
        object[] values = [mail.Read, mail.Star, ShowPaperclip(mail), GridSubject(mail),
            correspondents, mail.Date.ToString(DateFormat)];
        row.Tag = mail;
        for (int index = 0; index < values.Length; index++)
            if (!Equals(row.Cells[index].Value, values[index]))
                row.Cells[index].Value = values[index];
        row.Cells[4].ToolTipText = WithTooltipContacts(mail, SelectedFolder?.Account).DescribeAddresses(correspondents).Replace("; ", Environment.NewLine);
        var font = mail.Read ? null : unreadFont;
        if (row.DefaultCellStyle.Font != font)
            row.DefaultCellStyle.Font = font;
    }

    private static string GridSubject(MailSummary mail) =>
        (mail.Replied ? "↩︎ " : "") + (mail.Forwarded ? "↪︎ " : "") + mail.Subject;

    private sealed class FlagUpdateBaseline(bool value)
    {
        public bool ConfirmedValue { get; set; } = value;
    }

    private readonly Dictionary<(IMailbox Mailbox, Guid Id, bool ReadFlag),
        (Task Save, bool Value, FlagUpdateBaseline Baseline, string Folder)> flagUpdates = new();

    private int PendingUnreadDelta(MailAccount account, string folder) => flagUpdates
        .Where(pair => ReferenceEquals(pair.Key.Mailbox, account.Mailbox) && pair.Key.ReadFlag && pair.Value.Folder == folder)
        .Sum(pair => (pair.Value.Value ? 0 : 1) - (pair.Value.Baseline.ConfirmedValue ? 0 : 1));

    private void UpdateFlag(DataGridViewCellEventArgs e)
    {
        if (markingFolderRead || rebuildingRows || e.RowIndex < 0 || e.ColumnIndex is not (0 or 1))
            return;

        var row = messages.Rows[e.RowIndex];
        if (SelectedFolder is not { Account.Mailbox: { } mailbox } entry || row.Tag is not MailSummary mail || row.Cells[e.ColumnIndex].Value is not bool value ||
            value == (e.ColumnIndex == 0 ? mail.Read : mail.Star))
            return;

        bool readFlag = e.ColumnIndex == 0;
        var targets = row.Selected && selectionMade
            ? messages.SelectedRows.Cast<DataGridViewRow>().ToArray()
            : new[] { row };
        foreach (var target in targets)
        {
            if (target.Tag is MailSummary summary && value != (readFlag ? summary.Read : summary.Star))
                _ = SaveMessageFlagAsync(entry, mailbox, target, summary, readFlag, value);
        }
    }

    private readonly Dictionary<(IMailbox Mailbox, Guid Id), Task> pendingFlagOperations = new();

    private async Task<bool> RunMessageFlagOperationAsync(IMailbox mailbox, Guid id, Func<Task> update)
    {
        if (pendingMoves.Any(move => ReferenceEquals(move.Key.Mailbox, mailbox) && move.Value.Contains(id)))
            return false;
        var key = (mailbox, id);
        pendingFlagOperations.TryGetValue(key, out var preceding);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingFlagOperations[key] = completion.Task;
        try
        {
            if (preceding is not null) await preceding;
            await update();
            return true;
        }
        finally
        {
            // This completion is an ordering barrier; the caller reports any failure.
            completion.TrySetResult();
            if (pendingFlagOperations.GetValueOrDefault(key) == completion.Task)
                pendingFlagOperations.Remove(key);
        }
    }

    private async Task<bool> SaveMessageFlagAsync(FolderEntry entry, IMailbox mailbox, DataGridViewRow row,
        MailSummary mail, bool readFlag, bool value)
    {
        // A pending move owns these messages; earlier flag tasks are drained by the move.
        if (pendingMoves.TryGetValue((entry, mailbox), out var moving) && moving.Contains(mail.Id))
        {
            row.Cells[readFlag ? 0 : 1].Value = readFlag ? mail.Read : mail.Star;
            return false;
        }
        var updated = readFlag ? mail with { Read = value } : mail with { Star = value };
        row.Tag = updated;
        row.Cells[readFlag ? 0 : 1].Value = value;
        row.DefaultCellStyle.Font = updated.Read ? null : unreadFont;
        if (folderLoadFlagOverrides is { } overrides)
            overrides[(mail.Id, readFlag)] = value;
        if (readFlag)
            AdjustFolderCount(entry.Account, mail.Folder, value ? -1 : 1, 0);
        var key = (mailbox, mail.Id, readFlag);
        flagUpdates.TryGetValue(key, out var previous);
        var baseline = previous.Baseline ?? new FlagUpdateBaseline(readFlag ? mail.Read : mail.Star);
        string? connectionKey = database is not null && mailbox is ServerMailbox ? entry.Account.ConnectionKey() : null;
        var token = mailboxLifetime.Token;
        var update = RunMessageFlagOperationAsync(mailbox, mail.Id, () => SaveFlagAsync(previous.Save));
        flagUpdates[key] = (update, value, baseline, mail.Folder);
        bool saved = false;
        try
        {
            saved = await update;
            if (readFlag && !IsDisposed && ReferenceEquals(entry.Account.Mailbox, mailbox) && IsLatestUpdate())
                _ = RefreshFolderCounts(entry.Account, mailbox, false, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed && IsLatestUpdate())
            {
                flagUpdates.Remove(key);
                if (readFlag && value != baseline.ConfirmedValue && ReferenceEquals(entry.Account.Mailbox, mailbox))
                    AdjustFolderCount(entry.Account, mail.Folder, baseline.ConfirmedValue ? -1 : 1, 0);
                bool originalFolderOpen = SelectedFolder == entry && ReferenceEquals(entry.Account.Mailbox, mailbox);
                if (originalFolderOpen)
                {
                    if (folderLoadFlagOverrides is { } pendingOverrides)
                        pendingOverrides[(mail.Id, readFlag)] = baseline.ConfirmedValue;

                    var visibleRow = messages.Rows.Cast<DataGridViewRow>()
                        .FirstOrDefault(candidate => candidate.Tag is MailSummary summary && summary.Id == mail.Id);
                    if (visibleRow?.Tag is MailSummary visibleMail)
                    {
                        var restored = readFlag ? visibleMail with { Read = baseline.ConfirmedValue } :
                            visibleMail with { Star = baseline.ConfirmedValue };
                        visibleRow.Tag = restored;
                        visibleRow.Cells[readFlag ? 0 : 1].Value = baseline.ConfirmedValue;
                        visibleRow.DefaultCellStyle.Font = restored.Read ? null : unreadFont;
                    }
                }
                if (!backgroundShutdown)
                    ThemedPopup.Show(this, MessageFlagFailure(error, mail, entry.Account.Email, entry.Folder ?? mail.Folder, readFlag, value), Text);
                if (SelectedFolder == entry && ReferenceEquals(entry.Account.Mailbox, mailbox))
                    await ShowFolder(SelectedMessage, backgroundRefresh: true);
            }
        }
        finally
        {
            if (IsLatestUpdate())
                flagUpdates.Remove(key);
        }

        return saved;

        bool IsLatestUpdate() => flagUpdates.TryGetValue(key, out var latest) && latest.Save == update;

        async Task SaveFlagAsync(Task? preceding)
        {
            // Exit the grid commit event before reporting a failure or refreshing counts.
            await Task.Yield();
            if (preceding is not null)
            {
                try { await preceding; }
                catch (Exception) { } // A later click still needs to send its own value.
            }
            token.ThrowIfCancellationRequested();
            await mailbox.UpdateFlagsAsync(mail.Folder, mail.Id, readFlag ? value : null, readFlag ? null : value, token);
            baseline.ConfirmedValue = value;
            if (connectionKey is not null)
            {
                try
                {
                    await Task.Run(() => database!.UpdateCachedMessageFlag(
                        entry.Account.Id, mail.Folder, connectionKey, mail.Id, readFlag, value));
                }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }
        }
    }

    private static string MessageFlagFailure(Exception error, MailSummary mail, string account, string folder,
        bool readFlag, bool value)
    {
        string action = readFlag ? (value ? "mark the message as read" : "mark the message as unread")
            : (value ? "star the message" : "remove the message star");
        string subject = string.IsNullOrWhiteSpace(mail.Subject) ? "(No subject)" : mail.Subject;
        string reason = MailOperationError(error, error.Message);
        return $"Could not {action}.\n\nSubject: {subject}\nAccount: {account}\nFolder: {folder}\n\n{reason}";
    }

    private void PaintSortIndicator(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (ThemedPopup.UseDarkTheme != true || e.RowIndex != -1 || e.ColumnIndex < 0 ||
            e.Graphics is not { } graphics || e.CellStyle is not { } style)
            return;

        var direction = messages.Columns[e.ColumnIndex].HeaderCell.SortGlyphDirection;
        if (direction == SortOrder.None)
            return;

        var padding = style.Padding;
        var bounds = Rectangle.FromLTRB(e.CellBounds.Left + padding.Left + 2,
            e.CellBounds.Top, e.CellBounds.Right - padding.Right - 2, e.CellBounds.Bottom);
        var font = style.Font ?? messages.Font;
        var arrowFont = messages.ColumnHeadersDefaultCellStyle.Font ?? messages.Font;
        e.Paint(e.ClipBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        var state = graphics.Save();
        try
        {
            graphics.IntersectClip(Rectangle.Intersect(e.CellBounds, e.ClipBounds));
            DrawColumnHeading(graphics, bounds, e.FormattedValue as string ?? "", font, arrowFont,
                style.ForeColor, direction, style.Alignment == DataGridViewContentAlignment.MiddleCenter);
        }
        finally
        {
            graphics.Restore(state);
        }
        e.Handled = true;
    }

    private static void DrawColumnHeading(Graphics graphics, Rectangle bounds, string text, Font font,
        Font arrowFont, Color ink, SortOrder direction, bool centered = false)
    {
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping;
        if (direction != SortOrder.None)
        {
            string arrow = direction == SortOrder.Ascending ? "▲" : "▼";
            int width = TextRenderer.MeasureText(graphics, arrow, arrowFont, Size.Empty, flags).Width;
            if (bounds.Width < width)
                return;
            var arrowBounds = new Rectangle(bounds.Right - width, bounds.Top, width, bounds.Height);
            TextRenderer.DrawText(graphics, arrow, arrowFont, arrowBounds, ink, flags);
            bounds.Width -= width + 4;
        }
        if (centered)
            flags |= TextFormatFlags.HorizontalCenter;
        if (bounds.Width > 0)
            TextRenderer.DrawText(graphics, text, font, bounds, ink, flags | TextFormatFlags.EndEllipsis);
    }

    private void PaintFlagIcon(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex is not (1 or 2) ||
            e.Value is not bool enabled || e.Graphics is null || e.CellStyle is null)
            return;

        e.Paint(e.ClipBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        string icon = e.ColumnIndex == 1 ? (enabled ? "★" : "☆") : (enabled ? "📎" : "");
        if (icon.Length > 0)
        {
            Color ink = (e.State & DataGridViewElementStates.Selected) != 0
                ? e.CellStyle.SelectionForeColor
                : e.CellStyle.ForeColor;
            var clip = Rectangle.Intersect(e.CellBounds, e.ClipBounds);
            if (!clip.IsEmpty)
            {
                var state = e.Graphics.Save();
                try
                {
                    e.Graphics.IntersectClip(clip);
                    TextRenderer.DrawText(e.Graphics, icon, flagIconFont, e.CellBounds, ink,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping);
                }
                finally
                {
                    e.Graphics.Restore(state);
                }
            }
        }

        e.Handled = true;
    }

    private IEnumerable<T> Sort<T, TKey>(IEnumerable<T> mail, Func<T, TKey> key, Func<T, MailSummary> summary)
    {
        var ordered = descending ? mail.OrderByDescending(key) : mail.OrderBy(key);
        return ordered.ThenByDescending(item => summary(item).Date);
    }

    private void RememberFolderSelection()
    {
        if (selectedFolder is not { Folder: { } folder } entry)
            return;
        var key = (entry.Account.Id, entry.Account.ConnectionKey(), folder);
        if (SelectedMessage is { } mail)
            folderSelections[key] = mail;
        else if (pendingFolderSelection is null)
            folderSelections.Remove(key);
    }

    private async Task SelectCurrentMessage()
    {
        if (rebuildingRows)
            return;

        if (messages.SelectedRows.Count > 0)
            pendingFolderSelection = null;

        int selectedCount = messages.SelectedRows.Count;
        if (selectedCount > 0)
        {
            openedEml = null;
            openedEmlPath = null;
            ++emlOpenVersion;
        }
        selectionMade = selectedCount > 0;
        UpdateMessageSelectionCount();
        var id = SelectedMessage?.Id;
        if (id == selectedMessageId)
            return;
        selectedMessageId = id;
        await ShowPreview();
    }

    private async Task ShowPreview()
    {
        if (backgroundShutdown)
            return;
        if (openedEml is not null && SelectedMessage is null)
            return;
        previewLoad?.Cancel();
        ResetPreviewAttachments();
        previewSignature.ClearStatus();
        int request = ++previewRequest;
        previewContent = null;
        retryPreview.Hide();
        previewRemoteContentFailed = false;
        htmlPreview?.ClearDisplay();
        editDraft.Hide();
        moveMail.Enabled = deleteMail.Enabled = false;
        reply.Enabled = replyAll.Enabled = forward.Enabled = false;
        var selected = SelectedMessage;
        UpdateImagePreview(selected);
        if (SelectedFolder is not { } entry || selected is not { } mail)
        {
            preview.Hide();
            previewSubject.Text = "";
            previewDetails.Text = "";
            previewDetails.SetContactToolTip("");
            previewBody.Clear();
            return;
        }
        var mailbox = entry.Account.Mailbox;
        if (mailbox is ServerMailbox cachingMailbox)
        {
            int index = messages.SelectedRows[0].Index;
            var nearby = new List<Guid>(8);
            for (int distance = 1; distance <= 4; distance++)
            {
                if (index + distance < messages.Rows.Count && messages.Rows[index + distance].Tag is MailSummary next)
                    nearby.Add(next.Id);
                if (index >= distance && messages.Rows[index - distance].Tag is MailSummary previous)
                    nearby.Add(previous.Id);
            }
            cachingMailbox.NearbyMessages = nearby.ToArray();
        }
        preview.Show();
        previewSignature.BeginLoading(mail, mailbox as ServerMailbox);
        editDraft.Visible = entry.Folder == "Drafts" && !showingCachedFolder;
        moveMail.Enabled = deleteMail.Enabled = mailbox is not null;

        previewSubject.Text = mail.Subject;
        previewDetails.Text = MessagePreviewDetails(mail, hasAttachments: false);
        previewDetails.SetContactToolTip(WithTooltipContacts(mail, entry.Account).ContactToolTip);
        if (mail.Attachments && !showingCachedFolder)
            ShowPreviewAttachmentsLoading();

        string? connectionKey = database is not null && (mailbox is ServerMailbox || mailbox is null) ? entry.Account.ConnectionKey() : null;
        bool canLoadFromServer = mailbox is not null && !NetworkUnavailable() && (!showingCachedFolder ||
            mailbox is ServerMailbox server && server.KnowsMessage(mail.Id));
        bool displayedCachedBody = false;
        SetPreviewBody("Loading mail...", italic: true);
        using var load = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
        previewLoad = load;
        try
        {
            if (connectionKey is not null)
            {
                try
                {
                    var cached = await Task.Run(() =>
                        database!.LoadMessageBody(entry.Account.Id, mail.Folder, connectionKey, mail.Id), load.Token);
                    if (request != previewRequest || IsDisposed)
                        return;
                    if (cached is not null && (cached.InlineImages is not null ||
                        !string.IsNullOrWhiteSpace(cached.Body) || !string.IsNullOrWhiteSpace(cached.Html)))
                    {
                        // A non-null image list marks a downloaded preview, even when there were no embedded images.
                        bool cacheIsComplete = cached.InlineImages is not null || !mail.HasStandaloneImages && cached.Html is { } html &&
                            MailContent.ReferencedContentIds(html).Count == 0 && MailContent.ReferencedImageSources(html).Count == 0;
                        if (!canLoadFromServer || cacheIsComplete)
                        {
                            DisplayMessageBody(mail, cached);
                            CheckPreviewSignature(mail, cached, canLoadFromServer ? mailbox : null);
                            if (cached.AttachmentList is { } cachedAttachments)
                            {
                                if (mailbox is not null && canLoadFromServer && cachedAttachments.Any(file => file.IsTnef))
                                    _ = LoadPreviewAttachmentsAsync(mailbox, mail.Id, request, cachedAttachments);
                                else
                                    DisplayPreviewAttachments(cachedAttachments, canLoadFromServer);
                            }
                            else if (canLoadFromServer && mailbox is not null && mail.Attachments && !showingCachedFolder)
                                _ = LoadPreviewAttachmentsAsync(mailbox, mail.Id, request);
                            else if (!canLoadFromServer && mail.Attachments && !mail.TnefOnly)
                                ShowOfflineAttachments();
                            return;
                        }

                        DisplayMessageBody(mail, cached);
                        displayedCachedBody = true;
                    }
                }
                catch (Microsoft.Data.Sqlite.SqliteException)
                {
                    // The preview can still use the server if the cache is unavailable.
                }
            }

            if (!canLoadFromServer || mailbox is null)
            {
                SetPreviewBody("This message body is not saved on this computer. Connect to the mail server to read it.");
                return;
            }

            var content = await mailbox.LoadContentAsync(mail.Id, load.Token);
            if (request != previewRequest || IsDisposed)
                return;

            DisplayMessageBody(mail, content);
            CheckPreviewSignature(mail, content, mailbox);
            if (content.AttachmentList is { } attachments)
                _ = LoadPreviewAttachmentsAsync(mailbox, mail.Id, request, attachments);
            else if (mail.Attachments)
                _ = LoadPreviewAttachmentsAsync(mailbox, mail.Id, request);
            if (connectionKey is not null && !content.PreviewTooLarge)
                await SaveOpenedPreviewAsync(entry.Account, mail, connectionKey, content);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request != previewRequest || IsDisposed)
                return;

            if (!displayedCachedBody)
                SetPreviewBody(MailOperationError(error, "Could not load the message."));
            if (mailbox is not null && mail.Attachments)
                _ = LoadPreviewAttachmentsAsync(mailbox, mail.Id, request);
        }
        finally
        {
            if (request == previewRequest)
                previewSignature.FinishLoading(mail.Id);
            if (ReferenceEquals(previewLoad, load))
                previewLoad = null;
        }
    }

    private void CheckPreviewSignature(MailSummary mail, MailContent content, IMailbox? mailbox)
    {
        // A cached selection can predate the current IMAP summary.
        if (SelectedMessage is { SmimeSigned: true } current && current.Id == mail.Id)
            mail = current;
        if (!mail.SmimeSigned && mailbox is not ServerMailbox) return;
        _ = previewSignature.CheckAsync(mail, content, mailbox as ServerMailbox, null, mailboxLifetime.Token, enclosed =>
        {
            DisplayMessageBody(mail, enclosed with { AttachmentList = previewContent?.AttachmentList });
            return Task.CompletedTask;
        });
    }

    private void RefreshPreviewDetails(MailSummary mail, FolderEntry entry, IMailbox? mailbox)
    {
        if (mail.SmimeSigned && !previewSignature.HasStatus && previewContent is { } content)
            CheckPreviewSignature(mail, content, mailbox);
        editDraft.Visible = entry.Folder == "Drafts" && !showingCachedFolder;
        moveMail.Enabled = deleteMail.Enabled = mailbox is not null;
        if (previewSubject.Text != mail.Subject)
            previewSubject.Text = mail.Subject;
        string details = MessagePreviewDetails(mail, previewAttachmentPicker.Items.Count > 0);
        previewDetails.SetContactToolTip(WithTooltipContacts(mail, entry.Account).ContactToolTip);
        if (previewDetails.Text != details)
            previewDetails.Text = details;
        if (mail.Attachments && previewContent?.AttachmentList is not { Count: 0 } && previewAttachmentPicker.Items.Count == 0 &&
            previewAttachmentLoad is null && mailbox is not null)
            _ = LoadPreviewAttachmentsAsync(mailbox, mail.Id, previewRequest);
    }

    private static string MessagePreviewDetails(MailSummary mail, bool hasAttachments)
    {
        var details = new List<string>();
        if (mail.HasPreviewHeaders)
        {
            details.Add($"From: {mail.FromAddress}");
            details.Add($"To: {mail.ToAddresses}");
            if (mail.CcAddresses.Length > 0)
                details.Add($"Cc: {mail.CcAddresses}");
            if (!string.IsNullOrWhiteSpace(mail.BccAddresses))
                details.Add($"Bcc: {mail.BccAddresses}");
        }
        details.Add(mail.Date.ToString(DateFormat));
        if (hasAttachments)
            details.Add("Has attachments");
        return string.Join("  ·  ", details);
    }

    private void DisplayMessageBody(MailSummary mail, MailContent content)
    {
        var previous = previewContent;
        previewContent = content;
        retryPreview.Hide();
        bool showImagesForMessage = ShouldShowRemoteContent(mail.Id);
        if (string.IsNullOrEmpty(content.Html))
        {
            if (previous is null || !string.IsNullOrEmpty(previous.Html) || previous.Body != content.Body ||
                previous.PreviewTooLarge != content.PreviewTooLarge)
                SetPreviewBody(content.PreviewTooLarge ? "This message body is too large to preview. Press Ctrl+S to save the original email." :
                    string.IsNullOrWhiteSpace(content.Body) ? "No message body was available to preview." : content.Body);
        }
        else if (content.Html != previous?.Html || previous?.Body != content.Body && previewBody.Visible ||
            showImagesForMessage && !(content.InlineImages ?? []).SequenceEqual(previous?.InlineImages ?? []))
        {
            _ = DisplayHtmlBodyAsync(content, previewRequest, showImagesForMessage);
        }
        reply.Enabled = replyAll.Enabled = forward.Enabled = openedEml is null;
        RefreshComposeQuoteSource(mail, content);
        UpdateImagePreview(mail);
    }

    private async Task DisplayHtmlBodyAsync(MailContent content, int request, bool showRemoteImages,
        bool preserveDisplay = false)
    {
        int attempt = ++htmlDisplayAttempt;
        previewRemoteContentFailed = false;
        if (string.IsNullOrEmpty(content.Html))
        {
            SetPreviewBody(content.Body);
            return;
        }

        retryPreview.Hide();
        retryPreview.Enabled = false;
        EnsureHtmlPreview();
        if (!preserveDisplay || !htmlPreview!.Visible)
            SetPreviewBody("Loading mail...", italic: true);
        bool loaded = await htmlPreview!.DisplayAsync(content, showRemoteImages, preserveDisplay: preserveDisplay);
        if (!IsDisposed && request == previewRequest && attempt == htmlDisplayAttempt && !loaded)
        {
            // Recreate the browser control once to recover initialization or renderer failures.
            htmlPreview.Dispose();
            htmlPreview = null;
            EnsureHtmlPreview();
            loaded = await htmlPreview!.DisplayAsync(content, showRemoteImages);
        }
        if (IsDisposed || request != previewRequest || attempt != htmlDisplayAttempt ||
            previewContent is not { Html.Length: > 0 } currentContent)
            return;

        retryPreview.Visible = !loaded;
        retryPreview.Enabled = true;
        if (loaded)
            previewBody.Hide();
        else
        {
            SetPreviewBody(string.IsNullOrWhiteSpace(currentContent.Body)
                ? "The HTML body could not be displayed. Try Load remote content if the message uses external resources."
                : currentContent.Body);
            if (showRemoteImages)
            {
                imagePermission = null;
                previewRemoteContentFailed = true;
                UpdateImagePreview(PreviewMessage);
            }
        }
    }

    private readonly Button retryPreview = new() { Text = "Retry preview", AutoSize = true, Visible = false };

    private void EnsureHtmlPreview()
    {
        if (htmlPreview is not null) return;
        htmlPreview = new HtmlMailPreview
        {
            Dock = DockStyle.Fill, Visible = false, AccessibleName = "HTML email body"
        };
        htmlPreview.SaveEmailRequested += async (_, _) => await ExportMessagesAsync(true);
        htmlPreview.OpenMailtoRequested += OpenMailto;
        htmlPreview.PreviewPointerPressed += (_, _) => CloseMoveMenu();
        htmlPreview.ApplyScrollbarTheme(darkTitleBar);
        htmlPreview.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Delete)
                return;
            e.SuppressKeyPress = true;
            this.PostIfHandleAvailable(() => _ = DeleteSelectedMessages());
        };
        preview.Controls.Add(htmlPreview);
        preview.Controls.SetChildIndex(htmlPreview, preview.Controls.GetChildIndex(previewBody));
    }

    private void SetPreviewBody(string text, bool italic = false)
    {
        htmlPreview?.ClearDisplay();
        previewBody.Show();
        previewBody.Clear();
        using var italicFont = italic ? new Font(previewBody.Font, previewBody.Font.Style | FontStyle.Italic) : null;
        previewBody.SelectionFont = italicFont ?? previewBody.Font;
        previewBody.SelectedText = MailPreviewText.Format(text);
        previewBody.Select(0, 0);
    }

    private void InitializeRemoteContentSetting()
    {
        try { automaticRemoteContent.Checked = database?.LoadAutomaticRemoteContent() ?? true; }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load the remote content preference. {error.Message}");
            automaticRemoteContent.Checked = false;
        }

        preferredAutomaticRemoteContent = automaticRemoteContent.Checked;
        automaticRemoteContent.Paint += PaintButton;
        sidebar.ClientSizeChanged += (_, _) => FitRemoteContentToggle();
        automaticRemoteContent.LocationChanged += (_, _) => automaticRemoteContent.Invalidate();
        automaticRemoteContent.FontChanged += (_, _) => FitRemoteContentToggle();
        automaticRemoteContent.TextChanged += (_, _) => FitRemoteContentToggle();
        UpdateRemoteContentToggleAppearance();
        FitRemoteContentToggle();
        automaticRemoteContent.CheckedChanged += async (_, _) =>
        {
            if (applyingFolderRemoteContent)
                return;
            bool enabled = automaticRemoteContent.Checked;
            preferredAutomaticRemoteContent = enabled;
            UpdateRemoteContentToggleAppearance();
            imagePermission = null;
            if (previewContent is { Html.Length: > 0 } content)
                _ = DisplayHtmlBodyAsync(content, previewRequest, enabled);
            UpdateImagePreview(PreviewMessage);
            if (composeWindow is { Visible: true } && composeSession.QuoteImageSource is not null)
                DisplayComposeQuote();

            if (database is not { } store)
                return;
            savingRemoteContentPreference = true;
            UpdateFolderRemoteContentSetting();
            try { await Task.Run(() => store.SaveAutomaticRemoteContent(enabled)); }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                if (!IsDisposed)
                    ThemedPopup.Show(this, "Could not save the remote content setting. The change applies to this session.", Text);
            }
            finally
            {
                if (!IsDisposed)
                {
                    savingRemoteContentPreference = false;
                    UpdateFolderRemoteContentSetting();
                }
            }
        };
    }

    private void UpdateFolderRemoteContentSetting()
    {
        bool spam = IsSpamFolderSelected;
        applyingFolderRemoteContent = true;
        try
        {
            automaticRemoteContent.Checked = !spam && preferredAutomaticRemoteContent;
            automaticRemoteContent.Enabled = !spam && !savingRemoteContentPreference;
            if (spam)
                imagePermission = null;
        }
        finally { applyingFolderRemoteContent = false; }
        UpdateRemoteContentToggleAppearance();
    }

    private void UpdateRemoteContentToggleAppearance()
    {
        bool enabled = automaticRemoteContent.Checked;
        automaticRemoteContent.Text = (enabled ? "✓ " : "✕ ") + AutomaticRemoteContentLabel;
        automaticRemoteContent.BackColor = enabled ? selectedBackground : sidebar.BackColor;
        automaticRemoteContent.ForeColor = enabled ? selectedText : folders.ForeColor;
        automaticRemoteContent.FlatAppearance.MouseOverBackColor = automaticRemoteContent.BackColor;
        automaticRemoteContent.FlatAppearance.MouseDownBackColor = automaticRemoteContent.BackColor;
    }
    private void FitRemoteContentToggle()
    {
        int textWidth = Math.Max(1, sidebar.DisplayRectangle.Width - 12);
        int textHeight = TextRenderer.MeasureText(automaticRemoteContent.Text, automaticRemoteContent.Font,
            new Size(textWidth, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        int height = Math.Max(LogicalToDeviceUnits(30), textHeight + LogicalToDeviceUnits(10));
        foreach (ButtonBase button in new ButtonBase[] { automaticRemoteContent, exportMail, openEml, localDrafts, settings })
        {
            button.AutoSize = false;
            button.Height = height;
        }
        // Owner-drawn dropdowns allow their closed selection area to match the button height.
        int chromeHeight = sidebarTheme.Height - sidebarTheme.ItemHeight;
        int itemHeight = Math.Max(1, height - chromeHeight);
        if (sidebarTheme.ItemHeight != itemHeight)
            sidebarTheme.ItemHeight = itemHeight;
    }

    private bool ShouldShowRemoteContent(Guid messageId) =>
        imagePermission == messageId || !IsSpamFolderSelected && automaticRemoteContent.Checked;

    private void UpdateImagePreview(MailSummary? mail)
    {
        if (imagePermission != mail?.Id)
            imagePermission = null;

        imageActionSeparator.Visible = showImages.Visible = mail is not null && previewContent?.Html is { Length: > 0 } &&
            (previewRemoteContentFailed || !ShouldShowRemoteContent(mail.Id));
    }
}









