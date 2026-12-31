using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using static Lit3Mail.MailAccountValidation;

namespace Lit3Mail;

public partial class MailForm
{
    private sealed class MailAccount(string name, string email, IMailbox? mailbox)
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public BoundedCache<Guid, bool> ResolvedPaperclips { get; set; } = new(4096);
        public string Name { get; set; } = name;
        public string ProfileName { get; set; } = name;
        public bool ProfileUsesAccountName { get; set; } = true;
        public bool IncomingUsesEmail { get; set; } = true;
        public bool OutgoingUsesEmail { get; set; } = true;
        public bool DesktopNotifications { get; set; } = true;
        public bool EnableHtmlSignature { get; set; } = true;
        public string Email { get; set; } = email;
        public string ReplyTo { get; set; } = "";
        public string Organisation { get; set; } = "";
        public string Signature { get; set; } = "";
        public string SignatureFilePath { get; set; } = "";
        public string IncomingHost { get; set; } = MailDefaults.IncomingHost;
        public string IncomingUser { get; set; } = "";
        public int IncomingPort { get; set; } = 993;
        public string OutgoingHost { get; set; } = MailDefaults.OutgoingHost;
        public string OutgoingUser { get; set; } = "";
        public int OutgoingPort { get; set; } = 465;
        public bool IncomingStartTls { get; set; }
        public bool OutgoingStartTls { get; set; }
        public IMailbox? Mailbox { get; set; } = mailbox;
        public bool HasSavedSignIn { get; set; }
        public SavedSignIn? SignIn { get; set; }
        public bool ConnectionFailed { get; set; }
        public string? ConnectionTestKey { get; set; }
        public DateTimeOffset? ConnectionTestTime { get; set; }
        public IReadOnlyList<ConnectionTestResult>? ConnectionTests { get; set; }
        public Action? PromptForPassword { get; set; }

        private static string Username(string user, string email) =>
            string.IsNullOrWhiteSpace(user) ? email.Trim() : user.Trim();

        public string EffectiveIncomingUser => Username(IncomingUsesEmail ? Email : IncomingUser, Email);
        public string EffectiveOutgoingUser => Username(OutgoingUsesEmail ? Email : OutgoingUser, Email);

        public bool RequiresOutlookSignIn =>
            MailAccountValidation.RequiresOutlookSignIn(Email, IncomingHost, EffectiveIncomingUser, OutgoingHost, EffectiveOutgoingUser);

        public (Field Field, string Message)? ValidateConnection() =>
            MailAccountValidation.Validate(Email, IncomingHost, IncomingPort, EffectiveIncomingUser, OutgoingHost, OutgoingPort, EffectiveOutgoingUser);

        public string ConnectionKey() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Email = Email.Trim(),
            IncomingHost = IncomingHost.Trim(),
            IncomingPort,
            IncomingUser = EffectiveIncomingUser,
            IncomingStartTls,
            OutgoingHost = OutgoingHost.Trim(),
            OutgoingPort,
            OutgoingUser = EffectiveOutgoingUser,
            OutgoingStartTls
        })));

        public ServerMailbox CreateMailbox(SavedSignIn signIn) =>
            new ServerMailbox(
                new(IncomingHost.Trim(), IncomingPort, EffectiveIncomingUser, signIn.IncomingPassword, IncomingStartTls),
                new(OutgoingHost.Trim(), OutgoingPort, EffectiveOutgoingUser, signIn.OutgoingPassword, OutgoingStartTls));
        public bool Expanded { get; set; } = true;
        private string EffectiveProfileName => ProfileUsesAccountName ? Name : ProfileName;
        public string DisplayName => string.IsNullOrWhiteSpace(EffectiveProfileName) ? "Unnamed account" : EffectiveProfileName.Trim();
        public DateTimeOffset CountsUpdatedAt { get; set; }
        public IReadOnlyDictionary<string, FolderCount> Counts { get; set; } = new Dictionary<string, FolderCount>();
    }

    private sealed record FolderEntry(MailAccount Account, string? Folder)
    {
        public string? FolderTitle => Folder is { } folder && Account.Counts.GetValueOrDefault(folder)?.LabelName is { } label
            ? $"* {label}" : Folder;

        public override string ToString() => Folder is null
            ? $"{Account.DisplayName}, {(Account.Expanded ? "expanded" : "collapsed")}"
            : $"{Account.DisplayName}, {FolderTitle}";
    }

    private static readonly string[] DefaultFolders = ["Inbox", "Sent", "Drafts", "Archive", "Trash"];
    private readonly List<MailAccount> accounts = [];
    private readonly LocalDatabase? database;
    private Dictionary<Guid, AccountSettings> savedAccounts = new();

    private void LoadAccountSettings(LocalDatabase database)
    {
        var settings = database.LoadAccounts();
        savedAccounts = settings.ToDictionary(account => account.Id);
        foreach (var account in settings)
        {
            var restored = new MailAccount(account.Name, account.Email, null)
            {
                Id = account.Id,
                ProfileName = account.ProfileName,
                ProfileUsesAccountName = account.ProfileUsesAccountName,
                IncomingUsesEmail = account.IncomingUsesEmail,
                OutgoingUsesEmail = account.OutgoingUsesEmail,
                DesktopNotifications = account.DesktopNotifications,
                EnableHtmlSignature = account.EnableHtmlSignature,
                ReplyTo = account.ReplyTo,
                Organisation = account.Organisation,
                Signature = account.Signature,
                SignatureFilePath = account.SignatureFilePath,
                IncomingHost = account.IncomingHost,
                IncomingPort = account.IncomingPort,
                IncomingUser = account.IncomingUser,
                IncomingStartTls = account.IncomingStartTls,
                OutgoingHost = account.OutgoingHost,
                OutgoingPort = account.OutgoingPort,
                OutgoingUser = account.OutgoingUser,
                OutgoingStartTls = account.OutgoingStartTls,
                Expanded = account.Expanded
            };
            try
            {
                var signIn = WindowsCredentialStore.Read(restored.Id);
                restored.HasSavedSignIn = signIn is not null;
                if (signIn?.ConnectionKey == restored.ConnectionKey() && restored.ValidateConnection() is null &&
                    !string.IsNullOrEmpty(signIn.IncomingPassword) && !string.IsNullOrEmpty(signIn.OutgoingPassword))
                {
                    restored.Mailbox = restored.CreateMailbox(signIn);
                    restored.SignIn = signIn;
                }
            }
            catch (Exception error) when (error is Win32Exception or JsonException)
            {
                restored.HasSavedSignIn = true;
            }
            if (restored.ValidateConnection() is null)
            {
                try
                {
                    restored.Counts = database.LoadCachedFolderCounts(restored.Id, restored.ConnectionKey());
                }
                catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or JsonException) { }
            }
            accounts.Add(restored);
        }
    }

    private bool SaveAccountSettings(bool showError = true)
    {
        if (database is null)
            return true;

        var current = accounts.Select((account, position) => new AccountSettings(
            account.Id, account.Name, account.Email, account.ReplyTo, account.Organisation, account.Signature,
            account.IncomingHost, account.IncomingPort, account.IncomingUser, account.IncomingStartTls,
            account.OutgoingHost, account.OutgoingPort, account.OutgoingUser, account.OutgoingStartTls, account.Expanded,
            position, account.ProfileName, account.ProfileUsesAccountName, account.IncomingUsesEmail, account.OutgoingUsesEmail,
            account.DesktopNotifications, account.EnableHtmlSignature, account.SignatureFilePath, savedAccounts.GetValueOrDefault(account.Id)?.SenderName ?? ""))
            .ToDictionary(account => account.Id);
        var updated = current.Values.Where(account =>
            !savedAccounts.TryGetValue(account.Id, out var previous) || previous != account).ToArray();
        var removed = savedAccounts.Keys.Except(current.Keys).ToArray();
        if (updated.Length == 0 && removed.Length == 0)
            return true;

        try
        {
            database.SaveAccounts(updated, removed);
            savedAccounts = current;
            return true;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            if (showError)
                ThemedPopup.Show(this, "Could not save account settings to the local database. Try again.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }
    private readonly FlowLayoutPanel accountTabs = new()
    {
        Dock = DockStyle.Top, AutoSize = true, Margin = Padding.Empty, AllowDrop = true, AccessibleName = "Account tabs"
    };
    private const string AccountDragFormat = "Lit3Mail.AccountTab";
    private RadioButton? draggedAccountTab;
    private readonly Panel accountPages = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly FlowLayoutPanel settingsActions = new()
    {
        Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 10, 0, 0)
    };
    private Action? removeSelectedAccount;
    private readonly Button removeAccount = new()
    {
        Text = "Remove Account", Height = 36, FlatStyle = FlatStyle.Flat, Enabled = false
    };
    private readonly Button addAccount = new() { Text = "Add Account", Height = 36, FlatStyle = FlatStyle.Flat, };
    private bool rebuildingFolders;

    private FolderEntry? selectedFolder;
    private FolderEntry? SelectedFolder => selectedFolder;

    private void RebuildFolders(MailAccount? preferred, string? folder, bool preserveMessageList = false)
    {
        if (!preserveMessageList && folder is not null && accounts.Count > 0)
        {
            preferred ??= accounts.FirstOrDefault(item => item.Expanded) ?? accounts[0];
            preferred.Expanded = true;
        }

        rebuildingFolders = true;
        folders.BeginUpdate();
        folders.Items.Clear();
        foreach (var account in accounts)
        {
            folders.Items.Add(new FolderEntry(account, null));
            if (account.Expanded)
            {
                foreach (string name in DefaultFolders)
                    folders.Items.Add(new FolderEntry(account, name));
                foreach (var label in LabelFolders(account.Counts))
                    folders.Items.Add(new FolderEntry(account, label.Key));
            }
        }
        if (preserveMessageList && preferred is not null)
            folders.SelectedItem = new FolderEntry(preferred, preferred.Expanded ? folder : null);
        folders.EndUpdate();
        rebuildingFolders = false;
        if (preserveMessageList)
            return;

        if (accounts.Count > 0)
        {
            var account = preferred ?? accounts.FirstOrDefault(item => item.Expanded) ?? accounts[0];
            folders.SelectedItem = new FolderEntry(account, folder);
        }
        else
        {
            selectedFolder = null;
            UpdateFolderRemoteContentSetting();
            newEmail.Enabled = false;
            folderLoad?.Cancel();
            searchStatus.Hide();
            selectionMade = false;
            selectedMessageId = null;
            SetCachedFolder(false);
            messages.Rows.Clear();
            _ = ShowPreview();
        }
    }

    private void ToggleAccountFolders(MailAccount account)
    {
        account.Expanded = !account.Expanded;
        RebuildFolders(SelectedFolder?.Account ?? account, SelectedFolder?.Folder, preserveMessageList: true);
        if (account.Expanded && account.Mailbox is ServerMailbox { IsGmail: true } mailbox)
            _ = RefreshFolderCounts(account, mailbox, false, mailboxLifetime.Token);
    }

    private static IEnumerable<KeyValuePair<string, FolderCount>> LabelFolders(IReadOnlyDictionary<string, FolderCount> counts) =>
        counts.Where(item => item.Value.LabelName is not null)
            .OrderBy(item => item.Value.LabelName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Key, StringComparer.Ordinal);

    private void UpdateSidebarCounts(MailAccount account, IReadOnlyDictionary<string, FolderCount> counts)
    {
        counts = counts.ToDictionary(pair => pair.Key, pair => pair.Value with
        {
            Unread = Math.Clamp(pair.Value.Unread + PendingUnreadDelta(account, pair.Key), 0, pair.Value.Total)
        });
        if (pendingFolderRead is { Entry.Folder: { } pendingFolder } pending && pending.Entry.Account == account &&
            ReferenceEquals(account.Mailbox, pending.Mailbox) && counts.TryGetValue(pendingFolder, out var pendingCount))
        {
            pending.OriginalCount = pendingCount;
            counts = new Dictionary<string, FolderCount>(counts) { [pendingFolder] = pendingCount with { Unread = 0 } };
        }
        var changedFolders = counts.Where(pair => pair.Value.HasCounts &&
            (!account.Counts.TryGetValue(pair.Key, out var previous) || !previous.HasCounts ||
                pair.Value.Total != previous.Total || pair.Value.Unread != previous.Unread ||
                NeedsFolderListRetry(account, pair.Key)))
            .Select(pair => pair.Key).ToArray();
        counts = counts.ToDictionary(pair => pair.Key, pair => StageFolderCount(account, pair.Key, pair.Value));
        bool labelsChanged = !LabelFolders(account.Counts).Select(item => item.Key)
            .SequenceEqual(LabelFolders(counts).Select(item => item.Key));
        account.Counts = counts;
        if (account.Expanded && labelsChanged)
        {
            var selection = SelectedFolder;
            if (selection is { Folder: { } current } && selection.Account == account &&
                !DefaultFolders.Contains(current) && !counts.ContainsKey(current))
                RebuildFolders(account, "Inbox");
            else
                RebuildFolders(selection?.Account, selection?.Folder, preserveMessageList: true);
        }
        folders.Invalidate();
        foreach (string folder in changedFolders)
            QueueFolderListRefresh(account, folder);
    }

    private void SelectFolder(MailAccount account, string folder)
    {
        if (account.Expanded)
            folders.SelectedItem = new FolderEntry(account, folder);
        else
        {
            account.Expanded = true;
            RebuildFolders(account, folder);
        }
    }

    private void InitializeAccountSettings()
    {
        settingsActions.Controls.Add(backToMail);
        settingsActions.Controls.Add(addAccount);
        settingsActions.Controls.Add(removeAccount);
        removeAccount.Click += (_, _) => removeSelectedAccount?.Invoke();
        settingsPage.Controls.Add(accountPages);
        settingsPage.Controls.Add(accountTabs);
        settingsPage.Controls.Add(settingsActions);
        settingsPage.Controls.Add(settingsHeading);
        AddGeneralSettingsTab();
        foreach (var account in accounts)
            AddAccountTab(account);
        accountTabs.DragEnter += (_, e) => UpdateAccountDrop(e);
        accountTabs.DragOver += (_, e) => UpdateAccountDrop(e);
        accountTabs.DragDrop += (_, e) =>
        {
            if (draggedAccountTab is not { Tag: MailAccount account } tab || AccountDropIndex(e) is not { } index)
                return;

            accounts.Remove(account);
            accounts.Insert(index - 1, account);
            accountTabs.Controls.SetChildIndex(tab, index);
            var selection = folders.SelectedItem as FolderEntry;
            RebuildFolders(selection?.Account, selection?.Folder, preserveMessageList: true);
        };

        addAccount.Click += (_, _) =>
        {
            var account = new MailAccount("New account", "", null);
            var selected = SelectedFolder;
            accounts.Add(account);
            AddAccountTab(account);
            ((RadioButton)accountTabs.Controls[accountTabs.Controls.Count - 1]).Checked = true;
            RebuildFolders(selected?.Account ?? account, selected?.Folder ?? "Inbox");
            ApplyTheme();
        };
    }

    private void UpdateAccountDrop(DragEventArgs e) =>
        e.Effect = AccountDropIndex(e) is null ? DragDropEffects.None : DragDropEffects.Move;

    private int? AccountDropIndex(DragEventArgs e)
    {
        if (draggedAccountTab is null || e.Data?.GetDataPresent(AccountDragFormat, false) != true)
            return null;
        var point = accountTabs.PointToClient(new Point(e.X, e.Y));
        if (accountTabs.GetChildAtPoint(point) is not RadioButton { Tag: MailAccount } target)
            return null;

        int source = accountTabs.Controls.GetChildIndex(draggedAccountTab);
        int index = accountTabs.Controls.GetChildIndex(target);
        if (point.X >= target.Left + target.Width / 2)
            index++;
        if (index > source)
            index--;
        return index;
    }

    private (Panel Page, RadioButton Tab, TableLayoutPanel Fields) AddSettingsTab(string title)
    {
        var page = new Panel
        {
            Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(14),
            AutoScrollMargin = new Size(0, 14), Visible = false
        };
        var tab = new RadioButton
        {
            Text = title, Appearance = Appearance.Button, AutoSize = true,
            Padding = new Padding(8, 3, 8, 3), Margin = new Padding(0, 0, 4, 3)
        };
        var fields = new TableLayoutPanel
        {
            Location = new Point(page.Padding.Left, page.Padding.Top),
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.Controls.Add(fields);
        // Let the table's actual bounds determine the scroll range.
        page.SizeChanged += (_, _) => FitFields();
        page.Layout += (_, _) => FitFields();
        FitFields();

        void FitFields()
        {
            // The client width can still reflect the old scrollbar state during a window restore.
            int width = Math.Max(1, page.Width - page.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
            var size = new Size(width, 0);
            if (fields.MinimumSize != size || fields.MaximumSize != size)
            {
                fields.SuspendLayout();
                fields.MaximumSize = size;
                fields.MinimumSize = size;
                fields.Width = width;
                fields.ResumeLayout();
            }

            if (page.AutoScrollPosition.X != 0)
                page.AutoScrollPosition = new Point(0, -page.AutoScrollPosition.Y);
        }
        accountPages.Controls.Add(page);
        accountTabs.Controls.Add(tab);
        tab.CheckedChanged += (_, _) => page.Visible = tab.Checked;
        tab.Checked = accountTabs.Controls.Count == 1;

        return (page, tab, fields);
    }

    private static SettingsSectionHeading AddSettingsSection(TableLayoutPanel fields, string title, bool expanded = true)
    {
        int row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var headingFont = new Font(fields.Font.FontFamily, fields.Font.Size + 1, FontStyle.Bold);
        var heading = new SettingsSectionHeading(title, expanded)
        {
            AutoSize = true, Dock = DockStyle.Fill, Font = headingFont,
            Margin = new Padding(0, row == 0 ? 0 : 5, 0, 5), Padding = new Padding(fields.LogicalToDeviceUnits(24), 2, 0, 3)
        };
        heading.Disposed += (_, _) => headingFont.Dispose();
        fields.Controls.Add(heading, 0, row);
        fields.SetColumnSpan(heading, 2);
        return heading;
    }

    private static void AddSettingsRow(TableLayoutPanel fields, string label, Control field)
    {
        int row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var section = fields.Controls.OfType<SettingsSectionHeading>().Last();
        var caption = new Label { Text = label, AutoSize = true, Margin = new Padding(section.CaptionIndent, 6, 8, 0) };
        section.Include(caption);
        section.Include(field);
        fields.Controls.Add(caption, 0, row);
        field.Margin = new Padding(0, 2, 0, 4);
        fields.Controls.Add(field, 1, row);
    }

    private ReleaseUpdate.StagedRelease? pendingUpdate;
    private readonly Panel updateNoticeSpacing = new() { Dock = DockStyle.Bottom, Height = 6, Visible = false };
    private DateTimeOffset lastUpdateCheck;
    private Version? availableUpdate;
    private bool checkingForUpdate;
    private readonly Button checkForUpdates = new() { Text = "Check for Updates…", AutoSize = true };
    private readonly Button updateNotice = new()
    {
        Text = "Update available", Dock = DockStyle.Bottom, Height = 36, FlatStyle = FlatStyle.Flat, Visible = false
    };

    private void InitializeUpdateChecks()
    {
        try
        {
            if (database is { } store)
                (lastUpdateCheck, availableUpdate) = store.LoadUpdateCheck();
        }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            Debug.WriteLine($"Could not load update history. {error.Message}");
        }

        UpdateAvailableNotice();
        updateNotice.Click += async (_, _) => await CheckForUpdateAsync();
        var timer = new System.Windows.Forms.Timer(components!) { Interval = (int)TimeSpan.FromMinutes(15).TotalMilliseconds };
        timer.Tick += async (_, _) => await CheckForUpdateAsync(automatic: true);
        Shown += async (_, _) =>
        {
            timer.Start();
            bool installingAsAdministrator = ReleaseUpdate.IsAdministratorUpdate;
            await CheckForUpdateAsync(automatic: !installingAsAdministrator, onStartup: true);
        };
    }

    private void UpdateAvailableNotice() =>
        updateNoticeSpacing.Visible = updateNotice.Visible =
            availableUpdate is { } version && version > ReleaseUpdate.InstalledVersion;

    private async Task<ReleaseUpdate.Release?> CheckAndRecordUpdateAsync()
    {
        var release = await ReleaseUpdate.CheckAsync(mailboxLifetime.Token);
        lastUpdateCheck = DateTimeOffset.UtcNow;
        availableUpdate = release?.Version;
        if (!IsDisposed)
        {
            UpdateAvailableNotice();
            try { database?.SaveUpdateCheck(lastUpdateCheck, availableUpdate); }
            catch (Microsoft.Data.Sqlite.SqliteException error)
            {
                Debug.WriteLine($"Could not save update history. {error.Message}");
            }
        }
        return release;
    }

    private async Task CheckForUpdateAsync(bool automatic = false, bool onStartup = false)
    {
        if (backgroundShutdown || IsDisposed || Disposing || checkingForUpdate ||
            automatic && !onStartup && DateTimeOffset.UtcNow - lastUpdateCheck < TimeSpan.FromDays(1))
            return;

        checkingForUpdate = true;
        checkForUpdates.Enabled = updateNotice.Enabled = false;
        ReleaseUpdate.StagedRelease? staging = null;
        try
        {
            var release = await CheckAndRecordUpdateAsync();
            if (backgroundShutdown || IsDisposed || automatic)
                return;
            if (release is null)
            {
                ThemedPopup.Show(this, "Lit3Mail is up to date.", "Updates");
                return;
            }
            string permission = ReleaseUpdate.RequiresAdministrator()
                ? " Windows will ask for administrator permission to replace the program files." : "";
            if (ThemedPopup.Show(this, $"Download and install Lit3Mail {release.Version}? The app will restart.{permission}",
                    "Updates", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            checkForUpdates.Text = "Downloading update…";
            stagingUpdate = true;
            try { staging = await ReleaseUpdate.StageAsync(release, mailboxLifetime.Token); }
            finally { stagingUpdate = false; }
            if (IsDisposed)
                return;
            pendingUpdate = staging;
            Close();
            if (backgroundShutdown)
                await backgroundShutdownCompletion;
            if (IsDisposed)
                staging = null; // The updater owns the staged files after a successful close.
        }
        catch (OperationCanceledException) when (IsDisposed || Disposing) { }
        catch (Exception error)
        {
            if (automatic)
                Debug.WriteLine($"Automatic update check failed. {error.Message}");
            else if (!IsDisposed && !backgroundShutdown)
                ThemedPopup.Show(this, $"Could not prepare the update. {error.Message}", "Updates",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            pendingUpdate = null;
            staging?.Dispose();
            checkingForUpdate = false;
            if (!IsDisposed)
            {
                checkForUpdates.Text = "Check for Updates…";
                checkForUpdates.Enabled = updateNotice.Enabled = true;
            }
        }
    }

    private bool clearingLocalData;

    private void ClearLocalData()
    {
        if (database is not { } store || clearingLocalData)
            return;
        if (composeSession.OperationPending || sendingSessions.Count > 0 || updatingMessageFolders || exportCancellation is not null || checkingForUpdate)
        {
            ThemedPopup.Show(this, "Wait for sending, saving, moving, exporting, or updating to finish before clearing local data.",
                "Clear local data");
            return;
        }
        if (ThemedPopup.Show(this,
                "Clear all local data? This removes all accounts, saved sign-ins, settings, saved drafts, cached mail, " +
                "and recipient suggestions. Unsaved drafts will also be discarded. Mail stored on your mail server is kept.\n\n" +
                "Lit3Mail will close. The data will be cleared when you next open the app, and you will need to set up your accounts again.",
                "Clear local data", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            LocalDataReset.Schedule(store, accounts.Select(account => account.Id));
            clearingLocalData = true;
            Close();
            if (!IsDisposed)
            {
                clearingLocalData = false;
                LocalDataReset.Cancel();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            clearingLocalData = false;
            ThemedPopup.Show(this, $"Could not schedule clearing local data. {error.Message}",
                "Clear local data", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void AddGeneralSettingsTab()
    {
        var (page, tab, fields) = AddSettingsTab("General");
        tab.CheckedChanged += (_, _) =>
        {
            if (tab.Checked)
            {
                removeSelectedAccount = null;
                removeAccount.Enabled = false;
            }
        };
        AddSettingsSection(fields, "Appearance");
        AddSettingsRow(fields, "App theme", theme);
        AddSettingsSection(fields, "Windows integration", expanded: false);
        var installedApps = new Button { AutoSize = true };
        AddSettingsRow(fields, "Windows Installed apps", installedApps);
        AddSettingsRow(fields, "", new SettingsTextLabel
        {
            AutoSize = true,
            Text = "Also makes Lit3Mail available for mailto links in Windows Default apps. Unregistering keeps files and saved mail."
        });
        var installedLocation = new TextBox
        {
            ReadOnly = true, AccessibleName = "Installed location",
            Text = ReleaseUpdate.InstallDirectory
        };
        AddSettingsRow(fields, "Installed location", CreateTextField(installedLocation));

        void RefreshInstalledAppsButton()
        {
            try
            {
                installedApps.Text = InstalledAppsRegistration.IsRegistered
                    ? "Unregister from Installed apps" : "Register in Installed apps";
                installedApps.Enabled = true;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                installedApps.Text = "Installed apps registration unavailable";
                installedApps.Enabled = false;
                Debug.WriteLine($"Could not read Installed apps registration. {error.Message}");
            }
        }
        installedApps.Click += (_, _) =>
        {
            try
            {
                if (InstalledAppsRegistration.IsRegistered)
                    InstalledAppsRegistration.Unregister();
                else
                    InstalledAppsRegistration.Register();
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
            {
                ThemedPopup.Show(this, $"Could not change Installed apps registration. {error.Message}",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshInstalledAppsButton();
        };
        tab.CheckedChanged += (_, _) => { if (tab.Checked) RefreshInstalledAppsButton(); };
        RefreshInstalledAppsButton();

        if (database is { } store)
        {
            AddSettingsSection(fields, "Local data");
            var dataFile = new SettingsTextLabel { AutoSize = true, UseMnemonic = false, Padding = new Padding(0, 5, 0, 0) };
            AddSettingsRow(fields, "Current data file", dataFile);
            void RefreshDataFile()
            {
                var file = store.DataFile;
                try
                {
                    long bytes = file.Length;
                    string size = bytes switch
                    {
                        < 1024 => $"{bytes:N0} B",
                        < 1024 * 1024 => $"{bytes / 1024d:N1} KiB",
                        < 1024 * 1024 * 1024 => $"{bytes / (1024d * 1024):N1} MiB",
                        _ => $"{bytes / (1024d * 1024 * 1024):N1} GiB"
                    };
                    dataFile.Text = $"{file.Name} ({size})";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    dataFile.Text = $"{file.Name} (size unavailable)";
                }
            }
            page.VisibleChanged += (_, _) => { if (page.Visible) RefreshDataFile(); };
            RefreshDataFile();

            AddSettingsSection(fields, "Manage local data", expanded: store.PendingDataFolder is not null);
            var clearData = new Button
            {
                Text = "Clear local data...",
                AutoSize = true,
                AccessibleName = "Clear all local data"
            };
            clearData.Click += (_, _) => ClearLocalData();
            AddSettingsRow(fields, "Local data", clearData);
            var location = new TextBox { ReadOnly = true, AccessibleName = "Local data folder" };
            AddSettingsRow(fields, "Local data folder\n(shared by all accounts)", CreateTextField(location));
            var changeFolder = new Button { Text = "Choose folder...", AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
            var resetFolder = new Button { Text = "Reset to default", AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
            var folderActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            folderActions.Controls.AddRange([changeFolder, resetFolder]);
            AddSettingsRow(fields, "", folderActions);
            var locationStatus = new SettingsTextLabel { AutoSize = true };
            AddSettingsRow(fields, "", locationStatus);

            void RefreshDataFolder()
            {
                string? pending = store.PendingDataFolder;
                location.Text = pending ?? store.DataFolder;
                resetFolder.Enabled = !string.Equals(location.Text, LocalDatabase.DefaultFolder,
                    StringComparison.OrdinalIgnoreCase);
                locationStatus.Text = pending is null
                    ? ""
                    : "Changes apply the next time Lit3Mail opens.";
            }

            RefreshDataFolder();
            changeFolder.Click += (_, _) =>
            {
                using var picker = new FolderBrowserDialog
                {
                    Description = "Choose the local data folder for all accounts",
                    UseDescriptionForTitle = true,
                    SelectedPath = location.Text
                };
                if (picker.ShowDialog(ComposeDialogOwner) == DialogResult.OK)
                    SetDataFolder(picker.SelectedPath);
            };
            resetFolder.Click += (_, _) => SetDataFolder(LocalDatabase.DefaultFolder);

            void SetDataFolder(string folder)
            {
                try
                {
                    string? previousFolder = store.PendingDataFolder;
                    store.SetDataFolder(folder);
                    RefreshDataFolder();
                    if (store.PendingDataFolder is { } pending &&
                        !string.Equals(pending, previousFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        ThemedPopup.Show(this, "Restart Lit3Mail to apply the new local data folder.",
                            "Restart required", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    ThemedPopup.Show(this, error.Message, "Local data folder", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        AddUpdateAndSupportRows(fields);
    }

    private void AddUpdateAndSupportRows(TableLayoutPanel fields)
    {
        void AddValue(string caption, string value) => AddSettingsRow(fields, caption, new SettingsTextLabel
        {
            AutoSize = true, Text = value, UseMnemonic = false, Padding = new Padding(0, 4, 0, 0)
        });

        AddSettingsSection(fields, "Updates & support");
        var diagnostics = new Button { Text = "View / copy diagnostics...", AutoSize = true };
        diagnostics.Click += (_, _) => ShowDiagnostics();
        AddSettingsRow(fields, "Support", diagnostics);
        AddSettingsRow(fields, "", checkForUpdates);
        AddValue("App version", ReleaseUpdate.InstalledVersion.ToString());
        checkForUpdates.Click += async (_, _) => await CheckForUpdateAsync();

        const string repositoryUrl = ReleaseUpdate.RepositoryUrl;
        var repository = new LinkLabel { AutoSize = true, Text = repositoryUrl, UseCompatibleTextRendering = false };
        repository.LinkClicked += (_, _) =>
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(repositoryUrl) { UseShellExecute = true });
            }
            catch (Exception credentialError) when (credentialError is Win32Exception or InvalidOperationException)
            {
                ThemedPopup.Show(this, "Could not open the link in your default browser.", "Lit3Mail");
            }
        };
        // Clip the native link's leading text padding while keeping its focus and click handling.
        var linkHost = new Panel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        linkHost.Controls.Add(repository);
        void AlignRepository()
        {
            repository.Location = new Point(-(int)Math.Ceiling(repository.Font.Height / 6d), 0);
        }
        repository.FontChanged += (_, _) => AlignRepository();
        repository.DpiChangedAfterParent += (_, _) => AlignRepository();
        AlignRepository();
        AddSettingsRow(fields, "Repository", linkHost);
        linkHost.Margin = new Padding(0, 6, 0, 4);
        AddValue("Author:", "Maddie Larsen, 2026+");
    }

    private void AddAccountTab(MailAccount account)
    {
        var (page, tab, fields) = AddSettingsTab(account.DisplayName);
        tab.Tag = account;
        Point? dragStart = null;
        tab.MouseDown += (_, e) => dragStart = e.Button == MouseButtons.Left ? e.Location : null;
        tab.MouseUp += (_, _) => dragStart = null;
        tab.MouseMove += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || dragStart is not { } start)
                return;
            var threshold = SystemInformation.DragSize;
            if (Math.Abs(e.X - start.X) < threshold.Width / 2 &&
                Math.Abs(e.Y - start.Y) < threshold.Height / 2)
                return;

            dragStart = null;
            var data = new DataObject();
            data.SetData(AccountDragFormat, false, "move");
            draggedAccountTab = tab;
            try
            {
                tab.DoDragDrop(data, DragDropEffects.Move);
            }
            finally
            {
                draggedAccountTab = null;
            }
        };

        void AddRow(string label, Control field) => AddSettingsRow(fields, label, field);

        SettingsSectionHeading AddSection(string title, bool expanded = true) => AddSettingsSection(fields, title, expanded);

        TextBox AddText(string label, string value, Action<string> save, bool multiline = false, bool password = false)
        {
            var input = new TextBox { AccessibleName = label, Text = value, Multiline = multiline, UseSystemPasswordChar = password };
            if (multiline)
                input.ScrollBars = ScrollBars.Vertical;
            input.TextChanged += (_, _) => save(input.Text);
            var frame = CreateTextField(input);
            if (multiline)
                frame.Height = 156;
            AddRow(label, frame);
            return input;
        }

        TextBox AddLinkedText(string label, TextBox source, string checkboxLabel, bool linked,
            Func<string> getValue, Action<string> save, Action<bool> saveLinked)
        {
            var input = AddText(label, linked ? source.Text : getValue(), value =>
            {
                if (!linked)
                    save(value);
            });
            var checkbox = new CheckBox { Text = checkboxLabel, AutoSize = true, Checked = linked };
            var readOnlyFont = new Font(input.Font, input.Font.Style | FontStyle.Italic);
            input.Disposed += (_, _) => readOnlyFont.Dispose();
            input.ReadOnly = linked;
            input.Font = linked ? readOnlyFont : null;
            checkbox.CheckedChanged += (_, _) =>
            {
                linked = checkbox.Checked;
                saveLinked(linked);
                input.ReadOnly = linked;
                input.Font = linked ? readOnlyFont : null;
                ApplyTheme();
                input.Text = linked ? source.Text : getValue();
            };
            source.TextChanged += (_, _) =>
            {
                if (linked)
                    input.Text = source.Text;
            };
            AddRow("", checkbox);
            return input;
        }

        NumericUpDown AddPort(string label, int value, Action<int> save)
        {
            var port = new NumericUpDown
            {
                AccessibleName = label, Minimum = 1, Maximum = 65535,
                Value = Math.Clamp(value, 1, 65535), Width = 100
            };
            if (port.Value != value)
                save((int)port.Value);
            port.MouseWheel += (_, e) =>
            {
                if (e is HandledMouseEventArgs wheel)
                    wheel.Handled = true;
            };
            port.ValueChanged += (_, _) => save((int)port.Value);
            AddRow(label, port);
            return port;
        }

        void RefreshProfileName()
        {
            tab.Text = account.DisplayName;
            folders.Invalidate();
        }

        var identity = AddSection("Account identity");
        var accountName = AddText("Account Name\n(e.g. Jane Doe)", account.Name, value =>
        {
            account.Name = value;
            RefreshProfileName();
        });
        AddLinkedText("Profile Name", accountName, "Same as Account Name", account.ProfileUsesAccountName,
            () => account.ProfileName, value =>
            {
                account.ProfileName = value;
                RefreshProfileName();
            }, linked =>
            {
                account.ProfileUsesAccountName = linked;
                RefreshProfileName();
            });
        AddText("Organisation", account.Organisation, value => account.Organisation = value);
        var email = AddText("Email Address", account.Email, value => account.Email = value);
        AddText("Reply-To Address", account.ReplyTo, value => account.ReplyTo = value);
        AddSection("Signature", expanded: false);
        var signatureText = AddText("Signature Text/HTML (if no file linked)", account.Signature, value => account.Signature = value, multiline: true);
        var enableHtmlSignature = new CheckBox { Text = "Written in HTML code", AutoSize = true, Checked = account.EnableHtmlSignature };
        enableHtmlSignature.CheckedChanged += (_, _) => account.EnableHtmlSignature = enableHtmlSignature.Checked;
        AddRow("", enableHtmlSignature);
        var signatureFile = new TextBox { ReadOnly = true, Text = account.SignatureFilePath,
            AccessibleName = "Signature file", PlaceholderText = "None" };
        AddRow("Signature file", CreateTextField(signatureFile));
        var chooseSignature = new Button { Text = "Choose signature file...", AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
        var useTypedSignature = new Button { Text = "Use typed signature", AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
        var signatureActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        signatureActions.Controls.AddRange([chooseSignature, useTypedSignature]);
        AddRow("", signatureActions);
        void RefreshSignatureSource()
        {
            signatureFile.Text = account.SignatureFilePath;
            useTypedSignature.Enabled = !string.IsNullOrWhiteSpace(account.SignatureFilePath);
        }
        RefreshSignatureSource();
        chooseSignature.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog
            {
                Title = "Choose a signature file",
                Filter = "Signature files (*.txt;*.html;*.htm)|*.txt;*.html;*.htm|Text files (*.txt)|*.txt|HTML files (*.html;*.htm)|*.html;*.htm",
                CheckFileExists = true, Multiselect = false
            };
            if (picker.ShowDialog(ComposeDialogOwner) != DialogResult.OK)
                return;
            try
            {
                SignatureFile.Read(picker.FileName);
                account.SignatureFilePath = picker.FileName;
                RefreshSignatureSource();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ThemedPopup.Show(this, $"Could not read the signature file. {error.Message}", "Signature file",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        useTypedSignature.Click += (_, _) =>
        {
            account.SignatureFilePath = "";
            RefreshSignatureSource();
            signatureText.Focus();
        };
        AddSection("Notifications");
        var notifications = new CheckBox
        {
            Text = "Notify me when new mail arrives", AutoSize = true, Checked = account.DesktopNotifications
        };
        notifications.CheckedChanged += (_, _) =>
        {
            account.DesktopNotifications = notifications.Checked;
            ResetDesktopNotificationCursor(account);
        };
        AddRow("Desktop notifications", notifications);

        var connection = AddSection("Connection");
        var connectionStateFont = new Font(Font, FontStyle.Bold);
        var connectionState = new SettingsTextLabel { AutoSize = true, Font = connectionStateFont };
        connectionState.Disposed += (_, _) => connectionStateFont.Dispose();
        AddRow("Connection status", connectionState);
        var status = new SettingsTextLabel
        {
            AutoSize = true,
            Text = account.RequiresOutlookSignIn ? OutlookSignInError : account.HasSavedSignIn
                ? account.Mailbox is null ? "Saved sign-in unavailable. Sign in again or forget it." : "Using a saved Windows sign-in."
                : ""
        };
        AddRow("", status);
        var connect = new Button { Text = "Connect to mail servers", AutoSize = true };
        AddRow("", connect);
        var incoming = AddSection("Incoming mail · IMAP", expanded: account.Mailbox is null);
        var gmailHelp = new SettingsTextLabel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            Text = "Enable 2-Step Verification (2FA) in your Google Account, then generate an App Password. " +
                "Enter that App Password in the IMAP and SMTP password fields below."
        };
        AddRow("Gmail", gmailHelp);
        fields.SizeChanged += (_, _) => WrapGmailHelp();
        WrapGmailHelp();

        void WrapGmailHelp()
        {
            int width = Math.Max(1, fields.ClientSize.Width - (int)fields.ColumnStyles[0].Width);
            gmailHelp.MaximumSize = new Size(width, 0);
        }
        var imapServer = AddText("IMAP Server", account.IncomingHost, value => account.IncomingHost = value);
        var imapPort = AddPort("IMAP Port", account.IncomingPort, value => account.IncomingPort = value);
        var imapUser = AddLinkedText("IMAP Username", email, "Same as Email Address", account.IncomingUsesEmail,
            () => account.IncomingUser, value => account.IncomingUser = value, linked => account.IncomingUsesEmail = linked);

        const string passwordMask = "••••••••";
        var imapPassword = AddText("IMAP Password", account.Mailbox is null ? "" : passwordMask, _ => { }, password: true);
        static ComboBox SecurityMode(bool startTls) => new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 220,
            Items = { "Implicit TLS (SSL/TLS)", "STARTTLS (required)" },
            SelectedIndex = startTls ? 1 : 0
        };
        var imapStartTls = SecurityMode(account.IncomingStartTls);
        imapStartTls.SelectedIndexChanged += (_, _) => account.IncomingStartTls = imapStartTls.SelectedIndex == 1;
        AddRow("IMAP Security", imapStartTls);
        var outgoing = AddSection("Outgoing mail · SMTP", expanded: account.Mailbox is null);
        var smtpServer = AddText("SMTP Server", account.OutgoingHost, value => account.OutgoingHost = value);
        var smtpPort = AddPort("SMTP Port", account.OutgoingPort, value => account.OutgoingPort = value);
        var smtpUser = AddLinkedText("SMTP Username", email, "Same as Email Address", account.OutgoingUsesEmail,
            () => account.OutgoingUser, value => account.OutgoingUser = value, linked => account.OutgoingUsesEmail = linked);

        AddRow("", new SettingsTextLabel
        {
            Text = "Use an SMTP provider authorized to send as your Email Address, including any alias. "
                + "For your own domain, configure SPF, DKIM and DMARC with your provider.",
            AutoSize = true, MaximumSize = new Size(420, 0)
        });

        var smtpPassword = AddText("SMTP Password", account.Mailbox is null ? "" : passwordMask, _ => { }, password: true);
        var samePassword = new CheckBox { Text = "Same as IMAP Password", AutoSize = true, Checked = account.SignIn?.UsesSamePassword ?? true };
        AddRow("", samePassword);
        smtpPassword.Enabled = !samePassword.Checked;
        samePassword.CheckedChanged += (_, _) => smtpPassword.Enabled = !samePassword.Checked;
        foreach (var input in new[] { imapPassword, smtpPassword })
            input.Enter += (_, _) =>
            {
                if (input.Text == passwordMask)
                    input.SelectAll();
            };
        var smtpStartTls = SecurityMode(account.OutgoingStartTls);
        smtpStartTls.SelectedIndexChanged += (_, _) => account.OutgoingStartTls = smtpStartTls.SelectedIndex == 1;
        AddRow("SMTP Security", smtpStartTls);
        AddSection("Connection tools & support", expanded: false);
        var testConnections = new Button { Text = "Test connections...", AutoSize = true };
        var cancelTest = new Button { Text = "Cancel test", AutoSize = true, Enabled = false };
        var accountDiagnostics = new Button { Text = "View / copy diagnostics...", AutoSize = true };
        var supportActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        foreach (var button in new[] { testConnections, cancelTest, accountDiagnostics })
            button.Margin = new Padding(0, 0, 6, 0);
        supportActions.Controls.AddRange([testConnections, cancelTest, accountDiagnostics]);
        AddRow("Support", supportActions);
        var testStatus = new SettingsTextLabel { AutoSize = true, MaximumSize = new Size(500, 0), Text = "Run tests for results here." };
        AddRow("", testStatus);
        AddRow("", new SettingsTextLabel { AutoSize = true, MaximumSize = new Size(500, 0),
            Text = "Tests secure connection and sign-in separately for IMAP and SMTP. No email is sent. Results are included in diagnostics." });
        CancellationTokenSource? connectionTest = null;
        page.Disposed += (_, _) => connectionTest?.Cancel();
        cancelTest.Click += (_, _) => connectionTest?.Cancel();
        accountDiagnostics.Click += (_, _) => ShowDiagnostics(account);

        var forget = new Button { Text = "Forget saved sign-in", AutoSize = true, Enabled = account.HasSavedSignIn };
        AddRow("", forget);

        var resetConnection = new Button { Text = "Reset connection settings", AutoSize = true, Enabled = account.Mailbox is not null };
        AddRow("", resetConnection);

        ConnectionSettingsSnapshot CaptureConnectionSettings() => new(account.Email,
            account.IncomingHost, account.IncomingPort, account.IncomingUser, account.IncomingUsesEmail, account.IncomingStartTls,
            account.OutgoingHost, account.OutgoingPort, account.OutgoingUser, account.OutgoingUsesEmail, account.OutgoingStartTls,
            account.Mailbox);
        var connectedSettings = account.Mailbox is null ? null : CaptureConnectionSettings();
        SavedSignIn? resetSignIn = account.SignIn;
        bool restoringConnectionSettings = false;

        string? activeKey = account.Mailbox is null ? null : account.ConnectionKey();

        SavedSignIn? sessionSignIn = account.SignIn;

        void UpdateConnectionState()
        {
            UpdateOfflineIndicator();
            connectionState.Text = account.Mailbox is null ? "Not connected" : $"Connected as {account.Email.Trim()}";
            connect.Text = account.Mailbox is null ? "Connect to mail servers" : "Reconnect to mail servers";
        }

        UpdateConnectionState();

        void ClearConnection()
        {
            StopInboxWatch(account);
            CancelBackgroundCache(account);
            account.ResolvedPaperclips = new(4096);
            activeKey = null;
            account.Mailbox = null;
            account.SignIn = null;
            sessionSignIn = null;
            if (imapPassword.Text == passwordMask) imapPassword.Clear();
            if (smtpPassword.Text == passwordMask) smtpPassword.Clear();
            UpdateConnectionState();
            account.Counts = new Dictionary<string, FolderCount>();
            account.CountsUpdatedAt = default;
            var selected = SelectedFolder;
            RebuildFolders(selected?.Account, selected?.Folder ?? "Inbox");
        }

        void ConnectionEdited(object? sender, EventArgs args)
        {
            if (restoringConnectionSettings)
                return;
            if (activeKey is not null && activeKey != account.ConnectionKey())
            {
                ClearConnection();
                status.Text = "Connection settings changed. Sign in to use the new settings.";
            }
            if (account.RequiresOutlookSignIn)
                status.Text = OutlookSignInError;
            else if (status.Text == OutlookSignInError)
                status.Text = "";
        }

        foreach (var input in new[] { email, imapServer, imapUser, smtpServer, smtpUser })
            input.TextChanged += ConnectionEdited;
        imapPort.ValueChanged += ConnectionEdited;
        smtpPort.ValueChanged += ConnectionEdited;
        imapStartTls.SelectedIndexChanged += ConnectionEdited;
        smtpStartTls.SelectedIndexChanged += ConnectionEdited;

        resetConnection.Click += (_, _) =>
        {
            if (connectedSettings is not { } saved)
                return;
            restoringConnectionSettings = true;
            try
            {
                email.Text = saved.Email;
                imapServer.Text = saved.IncomingHost;
                imapPort.Value = saved.IncomingPort;
                smtpServer.Text = saved.OutgoingHost;
                smtpPort.Value = saved.OutgoingPort;
                RestoreUsername(imapUser, saved.IncomingUsesEmail, saved.IncomingUser);
                RestoreUsername(smtpUser, saved.OutgoingUsesEmail, saved.OutgoingUser);
                imapStartTls.SelectedIndex = saved.IncomingStartTls ? 1 : 0;
                smtpStartTls.SelectedIndex = saved.OutgoingStartTls ? 1 : 0;
                StopInboxWatch(account);
                account.Mailbox = saved.Mailbox;
                StartInboxWatches();
                account.ConnectionFailed = false;
                activeKey = account.ConnectionKey();
                sessionSignIn = resetSignIn;
                account.SignIn = resetSignIn;
                imapPassword.Text = smtpPassword.Text = passwordMask;
                samePassword.Checked = resetSignIn?.UsesSamePassword ?? true;
                UpdateConnectionState();
                RebuildFolders(account, "Inbox");
                status.Text = "Connection settings restored to the last sign-in.";
            }
            finally { restoringConnectionSettings = false; }
        };

        void RestoreUsername(TextBox input, bool linked, string username)
        {
            int linkRow = fields.GetRow(input.Parent!) + 1;
            var link = fields.Controls.OfType<CheckBox>().Single(control => fields.GetRow(control) == linkRow);
            link.Checked = linked;
            if (ReferenceEquals(input, imapUser)) account.IncomingUser = username;
            else account.OutgoingUser = username;
            input.Text = linked ? account.Email : username;
        }

        bool ForgetSignIn()
        {
            try
            {
                if (database is not null)
                    WindowsCredentialStore.Delete(account.Id);
                account.HasSavedSignIn = false;
                return true;
            }
            catch (Win32Exception)
            {
                status.Text = "Windows could not delete this saved sign-in. Try again.";
                return false;
            }
        }

        forget.Click += (_, _) =>
        {
            if (!ForgetSignIn())
                return;
            connectedSettings = null;
            resetSignIn = null;
            resetConnection.Enabled = false;
            ClearConnection();
            imapPassword.Clear();
            smtpPassword.Clear();
            status.Text = "Saved sign-in removed.";
            forget.Enabled = account.HasSavedSignIn;
        };

        async Task ConnectAccountAsync(SavedSignIn signIn, CancellationToken token)
        {
            var mailbox = account.CreateMailbox(signIn);
            status.Text = "Checking IMAP and SMTP sign-in...";
            await mailbox.TestAsync(token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed)
                return;
            if (signIn.ConnectionKey != account.ConnectionKey())
            {
                status.Text = "Connection settings changed during sign-in. Try again.";
                return;
            }

            activeKey = signIn.ConnectionKey;
            StopInboxWatch(account);
            CancelBackgroundCache(account);
            account.Mailbox = mailbox;
            StartInboxWatches();
            account.SignIn = signIn;
            account.ConnectionFailed = false;
            sessionSignIn = signIn;
            resetSignIn = signIn;
            connectedSettings = CaptureConnectionSettings();
            resetConnection.Enabled = true;
            imapPassword.Text = smtpPassword.Text = passwordMask;
            samePassword.Checked = signIn.UsesSamePassword;
            UpdateConnectionState();
            account.Counts = new Dictionary<string, FolderCount>();
            account.CountsUpdatedAt = default;
            account.Expanded = true;
            status.Text = $"Connected as {account.Email.Trim()} for this session.";
            if (database is not null && SaveAccountSettings())
            {
                try
                {
                    WindowsCredentialStore.Write(account.Id, signIn);
                    account.HasSavedSignIn = true;
                    status.Text = "Connected. Sign-in saved in Windows Credential Manager.";
                }
                catch (Exception credentialError) when (credentialError is Win32Exception or InvalidOperationException)
                {
                    status.Text = "Connected for this session. Windows could not save the new sign-in.";
                }
            }
            RebuildFolders(account, "Inbox");
        }

        account.PromptForPassword = () => PromptForStartupPassword(account, ConnectAccountAsync);

        SavedSignIn? ReadConnectionSignIn()
        {
            string key = account.ConnectionKey();
            SavedSignIn? existing = sessionSignIn;
            if (existing is null && (imapPassword.Text == passwordMask ||
                !samePassword.Checked && smtpPassword.Text == passwordMask))
            {
                try
                {
                    existing = WindowsCredentialStore.Read(account.Id);
                }
                catch (Exception credentialError) when (credentialError is Win32Exception or InvalidOperationException)
                {
                    status.Text = "Windows could not read the saved sign-in. Enter the passwords again.";
                    incoming.Checked = outgoing.Checked = true;
                    return null;
                }
            }
            if (existing?.ConnectionKey != key)
                existing = null;

            string? incomingPassword = imapPassword.Text == passwordMask ? existing?.IncomingPassword : imapPassword.Text;
            string? outgoingPassword = samePassword.Checked ? incomingPassword :
                smtpPassword.Text == passwordMask ? existing?.OutgoingPassword : smtpPassword.Text;
            if (string.IsNullOrEmpty(incomingPassword) || string.IsNullOrEmpty(outgoingPassword))
            {
                bool missingIncoming = string.IsNullOrEmpty(incomingPassword);
                status.Text = missingIncoming ? "Enter the IMAP password." : "Enter the SMTP password.";
                (missingIncoming ? incoming : outgoing).Checked = true;
                (string.IsNullOrEmpty(incomingPassword) ? imapPassword : smtpPassword).Focus();
                return null;
            }

            return new SavedSignIn(key, incomingPassword, outgoingPassword);
        }

        void RevealInvalidField(Field field)
        {
            var section = field switch
            {
                Field.Email => identity,
                Field.ImapHost or Field.ImapPort => incoming,
                Field.SmtpHost or Field.SmtpPort => outgoing,
                _ => connection
            };
            section.Checked = true;
            Control? input = field switch
            {
                Field.Email => email,
                Field.ImapHost => imapServer,
                Field.ImapPort => imapPort,
                Field.SmtpHost => smtpServer,
                Field.SmtpPort => smtpPort,
                _ => null
            };
            input?.Focus();
        }

        testConnections.Click += async (_, _) =>
        {
            if (account.ValidateConnection() is { } validation)
            {
                testStatus.Text = validation.Message;
                RevealInvalidField(validation.Field);
                return;
            }
            var signIn = ReadConnectionSignIn();
            if (signIn is null) { testStatus.Text = status.Text; return; }
            var mailbox = account.CreateMailbox(signIn);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
            connectionTest = cancellation;
            testConnections.Enabled = connect.Enabled = forget.Enabled = resetConnection.Enabled = false;
            cancelTest.Enabled = true;
            try
            {
                var results = await mailbox.TestConnectionsAsync(cancellation.Token, progress =>
                {
                    if (!page.IsDisposed) testStatus.Text = progress + "...";
                });
                if (page.IsDisposed) return;
                account.ConnectionTests = results;
                account.ConnectionTestKey = signIn.ConnectionKey;
                account.ConnectionTestTime = DateTimeOffset.Now;
                testStatus.Text = string.Join(Environment.NewLine, results.Select(result =>
                    $"{result.Protocol}: {(result.Success ? "PASS" : "FAIL")} — {result.Stage}: {result.Description}"));
            }
            finally
            {
                connectionTest = null;
                if (!page.IsDisposed)
                {
                    cancelTest.Enabled = false;
                    testConnections.Enabled = connect.Enabled = true;
                    forget.Enabled = account.HasSavedSignIn;
                    resetConnection.Enabled = connectedSettings is not null;
                }
            }
        };

        connect.Click += async (_, _) =>
        {
            connection.Checked = true;
            if (account.ValidateConnection() is { } error)
            {
                status.Text = error.Message;
                RevealInvalidField(error.Field);
                return;
            }
            var signIn = ReadConnectionSignIn();
            if (signIn is null) return;
            connect.Enabled = forget.Enabled = resetConnection.Enabled = false;
            try
            {
                await ConnectAccountAsync(signIn, mailboxLifetime.Token);
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                    status.Text = ConnectionError(ex);
            }
            finally
            {
                if (!IsDisposed)
                {
                    connect.Enabled = true;
                    forget.Enabled = account.HasSavedSignIn;
                    resetConnection.Enabled = connectedSettings is not null;
                }
            }
        };

        connect.EnabledChanged += (_, _) =>
        {
            if (connectionTest is null) testConnections.Enabled = connect.Enabled;
        };
        tab.CheckedChanged += (_, _) => UpdateRemoveAccountAction();
        connect.EnabledChanged += (_, _) => UpdateRemoveAccountAction();

        void UpdateRemoveAccountAction()
        {
            if (!tab.Checked)
                return;
            removeSelectedAccount = connect.Enabled ? RemoveAccount : null;
            removeAccount.Enabled = connect.Enabled;
        }

        void RemoveAccount()
        {
            var selected = SelectedFolder;
            if (!ForgetSignIn())
                return;
            StopInboxWatch(account);
            CancelBackgroundCache(account);
            accounts.Remove(account);
            ((RadioButton)accountTabs.Controls[0]).Checked = true;
            accountTabs.Controls.Remove(tab);
            tab.Dispose();
            accountPages.Controls.Remove(page);
            page.Dispose();
            bool keepSelection = selected is not null && selected.Account != account;
            RebuildFolders(keepSelection ? selected!.Account : null, keepSelection ? selected!.Folder! : "Inbox");
            ApplyTheme();
        }
    }

    private static string ConnectionError(Exception error) => error switch
    {
        MailKit.Security.AuthenticationException => "Sign-in was rejected. Check your username and password or app password.",
        MailKit.Security.SslHandshakeException => "The TLS handshake failed. Check the server name, port, and STARTTLS setting.",
        TimeoutException => "The mail server took too long to respond. Check the server settings and try again.",
        System.Net.Sockets.SocketException => "Could not reach the mail server. Check the hostname, port, and network connection.",
        OperationCanceledException => "The connection check was canceled.",
        _ => "Could not connect to the mail servers. Check the server settings and network connection."
    };

    private sealed record ConnectionSettingsSnapshot(string Email,
        string IncomingHost, int IncomingPort, string IncomingUser, bool IncomingUsesEmail, bool IncomingStartTls,
        string OutgoingHost, int OutgoingPort, string OutgoingUser, bool OutgoingUsesEmail, bool OutgoingStartTls,
        IMailbox? Mailbox);

    private void ApplyAccountTheme(Color surface, Color chrome, Color ink, Color muted, Color border, Color hover)
    {
        accountPages.BackColor = accountTabs.Controls.Count > 0 ? border : surface;
        foreach (RadioButton tab in accountTabs.Controls)
        {
            StyleButton(tab, chrome, ink, border, hover);
            tab.FlatAppearance.CheckedBackColor = hover;
        }
        StyleButton(addAccount, chrome, ink, border, hover);
        StyleButton(removeAccount, chrome, ink, border, hover);
        foreach (Panel page in accountPages.Controls)
        {
            page.BackColor = surface;
            page.ForeColor = ink;
            foreach (Control field in page.Controls.OfType<TableLayoutPanel>().Single().Controls)
            {
                if (field is SettingsSectionHeading heading)
                {
                    heading.DividerColor = border;
                    heading.BackColor = heading.FlatAppearance.CheckedBackColor = surface;
                    heading.ForeColor = ink;
                    heading.FlatAppearance.MouseOverBackColor = chrome;
                    heading.FlatAppearance.MouseDownBackColor = hover;
                }
                else if (field is Panel { Controls.Count: 1 } frame && frame.Controls[0] is TextBox input)
                {
                    frame.BackColor = input.BackColor = surface;
                    input.ForeColor = input.ReadOnly ? muted : ink;
                }
                else if (field is NumericUpDown port)
                {
                    port.BackColor = surface;
                    port.ForeColor = ink;
                }
                else if (field is Panel { Controls.Count: 1 } linkHost && linkHost.Controls[0] is LinkLabel link)
                {
                    link.LinkColor = link.VisitedLinkColor = ink;
                    link.ActiveLinkColor = muted;
                }
                else if (field is Button button)
                    StyleButton(button, chrome, ink, border, hover);
                else if (field is FlowLayoutPanel actions)
                {
                    foreach (var action in actions.Controls.OfType<Button>())
                        StyleButton(action, chrome, ink, border, hover);
                }
            }
        }

    }
}













