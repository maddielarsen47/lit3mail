namespace Lit3Mail;

public partial class MailForm
{
    internal sealed record SearchBatch(string Folder, string Title, IReadOnlyList<MailSummary> Matches, bool Failed);

    internal static async IAsyncEnumerable<SearchBatch> SearchAccountAsync(
        Guid accountId, string key, IReadOnlyDictionary<string, FolderCount> counts,
        LocalDatabase? database, IMailbox? mailbox, string query, Action<string, bool> searching,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        Task<IReadOnlyDictionary<string, FolderCount>>? refreshedCounts = null)
    {
        var parsed = MailSearch.Parse(query);
        if (!parsed.Valid || parsed.IsEmpty)
            yield break;

        static IEnumerable<string> Folders(IReadOnlyDictionary<string, FolderCount> source) =>
            DefaultFolders.Union(LabelFolders(source).Select(pair => pair.Key));

        var cached = new Dictionary<string, SearchBatch>();
        async Task<SearchBatch> ReadCacheAsync(string folder)
        {
            string title = counts.GetValueOrDefault(folder)?.LabelName ?? folder;
            searching($"Searching cached mail in {title}", false);
            try
            {
                var matches = await Task.Run(() => database!.SearchFolderCache(accountId, folder, key, parsed, token), token);
                return new(folder, title, matches, false);
            }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
            {
                return new(folder, title, [], mailbox is null);
            }
        }

        // Publish every known folder before waiting on folder discovery or IMAP.
        if (database is not null)
        {
            foreach (string folder in Folders(counts))
            {
                token.ThrowIfCancellationRequested();
                var batch = await ReadCacheAsync(folder);
                token.ThrowIfCancellationRequested();
                cached.Add(folder, batch);
                yield return batch;
            }
        }
        if (mailbox is null)
            yield break;

        if (refreshedCounts is not null)
        {
            searching("Checking folders", true);
            counts = await refreshedCounts.WaitAsync(token);
            foreach (string removed in cached.Keys.Except(Folders(counts)))
                yield return cached[removed] with { Matches = [] };
        }

        using var server = (mailbox as ServerMailbox)?.CreateAccountSearch();
        foreach (string folder in Folders(counts))
        {
            token.ThrowIfCancellationRequested();
            string title = counts.GetValueOrDefault(folder)?.LabelName ?? folder;
            if (!cached.TryGetValue(folder, out var batch) && database is not null)
            {
                batch = await ReadCacheAsync(folder);
                token.ThrowIfCancellationRequested();
                yield return batch;
            }
            searching($"Checking server for {title}", true);
            IReadOnlyList<MailSummary> matches = batch?.Matches ?? [];
            bool failed = false;
            try
            {
                matches = server is null
                    ? await mailbox.ListAsync(folder, query, token)
                    : await server.SearchAsync(folder, parsed, matches, token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // Retain cached matches and continue with the remaining folders.
                failed = true;
            }
            token.ThrowIfCancellationRequested();
            yield return new(folder, title, matches, failed);
        }
    }

    internal static (TextBox Input, Button Stop, ListView Results, Label Status, CheckBox Exact, Button Clear)
        BuildSearchAllControls(Form dialog)
    {
        var input = new TextBox { Font = dialog.Font,
            PlaceholderText = "Search all folders in this account", AccessibleName = "Search all folders" };
        var field = CreateTextField(input);
        field.AutoSize = false;
        var clear = CreateClearSearchButton();
        var exact = CreateExactButton();
        exact.AutoSize = true;
        var bar = new Panel { Dock = DockStyle.Top,
            Padding = new Padding(0, 0, 0, 8), Height = input.PreferredHeight + field.Padding.Vertical + 8 };
        bar.Controls.AddRange([field, clear, exact]);
        input.TextChanged += (_, _) =>
        {
            exact.Checked = MailSearch.Parse(input.Text).HasExact;
            clear.Visible = input.TextLength > 0;
        };
        var statusBar = new Panel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(0, 4, 0, 0) };
        var stop = CreateStopSearchButton();
        stop.Hide();
        var status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, UseMnemonic = false, Text = "Type to search all folders." };
        statusBar.Controls.AddRange([status, stop]);
        var results = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
            MultiSelect = false, HideSelection = false, AccessibleName = "Search results" };
        const int dateColumn = 3;
        int sortColumn = dateColumn;
        bool descending = true;
        results.ListViewItemSorter = Comparer<ListViewItem>.Create((left, right) =>
        {
            var a = (MailSummary)left.Tag!;
            var b = (MailSummary)right.Tag!;
            if (sortColumn != dateColumn)
            {
                int byText = StringComparer.CurrentCultureIgnoreCase.Compare(
                    left.SubItems[sortColumn].Text, right.SubItems[sortColumn].Text);
                if (byText != 0)
                    return descending ? -byText : byText;
            }
            int byDate = sortColumn == dateColumn && !descending
                ? a.Date.CompareTo(b.Date) : b.Date.CompareTo(a.Date);
            return byDate != 0 ? byDate : a.Id.CompareTo(b.Id);
        });
        foreach (string header in new[] { "Subject", "From / To", "Folder", "Date" })
            results.Columns.Add(header);
        results.ColumnClick += (_, e) =>
        {
            descending = e.Column == sortColumn ? !descending : e.Column == dateColumn;
            sortColumn = e.Column;
            results.Sort();
            results.Invalidate(true);
        };
        var headingFont = new Font("Segoe UI", 11, FontStyle.Bold);
        results.Disposed += (_, _) => headingFont.Dispose();
        results.OwnerDraw = true;
        results.DrawItem += (_, e) => e.DrawDefault = true;
        results.DrawSubItem += (_, e) => e.DrawDefault = true;
        results.DrawColumnHeader += (_, e) =>
        {
            using var background = new SolidBrush(clear.BackColor);
            e.Graphics.FillRectangle(background, e.Bounds);
            var direction = e.ColumnIndex != sortColumn ? SortOrder.None :
                descending ? SortOrder.Descending : SortOrder.Ascending;
            DrawColumnHeading(e.Graphics, Rectangle.Inflate(e.Bounds, -6, 0), e.Header?.Text ?? "",
                headingFont, headingFont, clear.ForeColor, direction);
        };
        void FitColumns()
        {
            int width = results.ClientSize.Width;
            if (width <= 0)
                return;
            int date = Math.Min(width / 3, results.LogicalToDeviceUnits(150));
            int remaining = width - date;
            int sender = remaining * 27 / 100;
            int folder = remaining * 21 / 100;
            results.Columns[0].Width = remaining - sender - folder;
            results.Columns[1].Width = sender;
            results.Columns[2].Width = folder;
            results.Columns[3].Width = date;
        }
        results.ClientSizeChanged += (_, _) => FitColumns();
        results.HandleCreated += (_, _) => FitColumns();
        dialog.Controls.Add(results);
        dialog.Controls.Add(statusBar);
        dialog.Controls.Add(bar);
        ThemedPopup.ApplyTo(dialog);
        return (input, stop, results, status, exact, clear);
    }

    internal static bool RefreshSearchRow(ListViewItem item, MailSummary mail, string title)
    {
        if (ReferenceEquals(item.Tag, mail) && item.SubItems[2].Text == title)
            return false;

        string name = string.IsNullOrWhiteSpace(mail.CorrespondentName)
            ? (mail.Folder is "Sent" or "Drafts" ? mail.ToAddresses : mail.FromAddress)
            : mail.CorrespondentName;
        item.Tag = mail;
        item.Text = mail.Subject;
        item.SubItems[1].Text = name;
        item.SubItems[2].Text = title;
        item.SubItems[3].Text = mail.Date.ToString("g");
        return true;
    }

    internal static string SearchExcerpt(string body)
    {
        const int limit = 500;
        string text = System.Text.RegularExpressions.Regex.Replace(
            MailPreviewText.ExcerptContent(body), @"[\s\p{Cc}]+", " ").Trim();
        if (text.Length <= limit)
            return text;

        int end = text.LastIndexOf(' ', limit);
        if (end < limit - 60)
            end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + "…";
    }

    private async Task<string?> LoadSearchExcerptAsync(MailAccount account, string key, MailSummary mail,
        CancellationToken token)
    {
        try
        {
            string? cached = await Task.Run(() => database?.LoadBodyExcerpt(account.Id, mail.Folder, key, mail.Id), token);
            if (cached is not null)
                return cached;
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }

        token.ThrowIfCancellationRequested();
        if (account.ConnectionKey() != key || account.Mailbox is not { } mailbox)
            return null;
        if (mailbox is ServerMailbox server)
            return NetworkUnavailable() ? null : await server.LoadBodyExcerptAsync(mail.Id, token);
        return (await mailbox.LoadContentAsync(mail.Id, token)).Body;
    }

    private void ShowAccountSearch()
    {
        if (SelectedFolder is not { } entry)
            return;
        var account = entry.Account;
        string key = account.ConnectionKey();
        var dialog = new Form
        {
            Text = $"Search All — {account.DisplayName} ({account.Email})", Font = Font,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
            ClientSize = new Size(900, 520), MinimumSize = new Size(550, 320), Padding = new Padding(12)
        };
        var (input, stop, results, status, toggle, clear) = BuildSearchAllControls(dialog);
        var hint = new ToolTip { StripAmpersands = false };
        ListViewItem? hovered = null;
        CancellationTokenSource? pendingHint = null;
        void HideHint()
        {
            hovered = null;
            pendingHint?.Cancel();
            pendingHint = null;
            if (results.IsHandleCreated)
                hint.Hide(results);
        }
        results.MouseLeave += (_, _) => HideHint();
        results.MouseWheel += (_, _) => HideHint();
        results.MouseDown += (_, _) => HideHint();
        dialog.Deactivate += (_, _) => HideHint();
        dialog.Disposed += (_, _) =>
        {
            pendingHint?.Cancel();
            hint.Dispose();
        };
        results.MouseMove += async (_, e) =>
        {
            var item = results.GetItemAt(e.X, e.Y);
            if (item == hovered)
                return;
            HideHint();
            if (item?.Tag is not MailSummary mail || e.Button != MouseButtons.None)
                return;

            hovered = item;
            using var load = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
            pendingHint = load;
            var token = load.Token;
            try
            {
                await Task.Delay(SystemInformation.MouseHoverTime, token);
                if (!AccountAvailable())
                    return;
                string? body = await LoadSearchExcerptAsync(account, key, mail, token);
                if (token.IsCancellationRequested || !AccountAvailable() || body is null)
                    return;
                var point = results.PointToClient(Cursor.Position);
                string text = SearchExcerpt(body);
                if (text.Length > 0 && results.GetItemAt(point.X, point.Y) == item)
                {
                    text = System.Text.RegularExpressions.Regex.Replace(text, @"(.{1,75})(?: |$)", "$1\r\n").TrimEnd();
                    hint.Show(text, results, point.X, point.Y + results.LogicalToDeviceUnits(20), 15000);
                }
            }
            catch (Exception) { /* A cancelled or unavailable preview should leave search undisturbed. */ }
            finally
            {
                if (pendingHint == load)
                    pendingHint = null;
            }
        };
        StyleButton(stop, stopSearch.BackColor, stopSearch.ForeColor, stopSearch.FlatAppearance.BorderColor,
            stopSearch.FlatAppearance.MouseOverBackColor);
        stop.TextAlign = stopSearch.TextAlign;
        StyleButton(toggle, exact.BackColor, exact.ForeColor, exact.FlatAppearance.BorderColor,
            exact.FlatAppearance.MouseOverBackColor);
        toggle.MinimumSize = exact.MinimumSize;
        toggle.TextAlign = exact.TextAlign;
        toggle.FlatAppearance.CheckedBackColor = exact.FlatAppearance.CheckedBackColor;
        StyleButton(clear, clearSearch.BackColor, clearSearch.ForeColor, clearSearch.FlatAppearance.BorderColor,
            clearSearch.FlatAppearance.MouseOverBackColor);
        input.Text = search.Text;
        input.Select(search.SelectionStart, search.SelectionLength);
        CancellationTokenSource? running = null;
        void ResetSearch()
        {
            HideHint();
            var previous = running;
            running = null;
            previous?.Cancel();
            stop.Hide();
            results.Items.Clear();
            status.Text = "Type to search all folders.";
        }
        clear.Click += (_, _) =>
        {
            input.Clear();
            input.Focus();
        };
        input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && input.TextLength > 0)
            {
                e.SuppressKeyPress = true;
                clear.PerformClick();
            }
        };
        toggle.Click += (_, _) => ToggleExactSearch(input);
        bool AccountAvailable()
        {
            if (!backgroundShutdown && accounts.Contains(account) && account.ConnectionKey() == key)
                return true;
            dialog.Close();
            return false;
        }
        results.ItemActivate += (_, _) =>
        {
            if (AccountAvailable() && results.SelectedItems.Count == 1 && results.SelectedItems[0].Tag is MailSummary mail)
                OpenPreviewWindow(mail, searchFolder: new FolderEntry(account, mail.Folder));
        };
        dialog.FormClosed += (_, _) => running?.Cancel();
        dialog.Shown += async (_, _) =>
        {
            input.Focus();
            if (running is null && !string.IsNullOrWhiteSpace(input.Text))
                await SearchAsync(debounce: false);
        };
        input.TextChanged += async (_, _) => await SearchAsync(debounce: true);
        stop.Click += (_, _) =>
        {
            stop.Hide();
            running?.Cancel();
        };

        async Task SearchAsync(bool debounce)
        {
            ResetSearch();
            if (!AccountAvailable())
                return;
            string query = input.Text.Trim();
            var parsed = MailSearch.Parse(query);
            if (!parsed.Valid || parsed.IsEmpty)
            {
                if (!parsed.Valid)
                    status.Text = "Check the quotes and dates in your search.";
                return;
            }
            using var load = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
            running = load;
            var token = load.Token;
            try
            {
                if (debounce)
                    await Task.Delay(SearchDelayMilliseconds, token);
                token.ThrowIfCancellationRequested();
                if (!AccountAvailable())
                    return;
                var mailbox = account.Mailbox is ServerMailbox && NetworkUnavailable() ? null : account.Mailbox;
                async Task<IReadOnlyDictionary<string, FolderCount>> RefreshAsync()
                {
                    await RefreshFolderCounts(account, mailbox, false, token);
                    return account.Counts;
                }

                var rows = new Dictionary<string, Dictionary<Guid, ListViewItem>>();
                int failed = 0;
                await foreach (var batch in SearchAccountAsync(account.Id, key, account.Counts,
                    database, mailbox, query, (phase, checkingServer) =>
                    {
                        if (token.IsCancellationRequested)
                            return;
                        stop.Visible = checkingServer;
                        status.Text = $"{phase}…  {results.Items.Count:N0} matches";
                    },
                    token, RefreshAsync()))
                {
                    token.ThrowIfCancellationRequested();
                    if (batch.Failed)
                        failed++;
                    if (batch.Matches.Count == 0 && !rows.ContainsKey(batch.Folder))
                        continue;

                    // Keep confirmed rows in place so selection survives server reconciliation.
                    var previous = rows.GetValueOrDefault(batch.Folder) ?? [];
                    var current = new Dictionary<Guid, ListViewItem>();
                    var added = new List<ListViewItem>();
                    bool updated = false;
                    results.BeginUpdate();
                    try
                    {
                        foreach (var mail in batch.Matches)
                        {
                            if (!previous.Remove(mail.Id, out var item))
                            {
                                item = new ListViewItem(new[] { "", "", "", "" });
                                RefreshSearchRow(item, mail, batch.Title);
                                added.Add(item);
                            }
                            else
                                updated |= RefreshSearchRow(item, mail, batch.Title);
                            current.Add(mail.Id, item);
                        }
                        foreach (var stale in previous.Values)
                            stale.Remove();
                        if (added.Count > 0)
                            results.Items.AddRange(added.ToArray());
                        else if (updated)
                            results.Sort();
                        rows[batch.Folder] = current;
                    }
                    finally { results.EndUpdate(); }
                    var pointer = results.PointToClient(Cursor.Position);
                    if (hovered is not null && results.GetItemAt(pointer.X, pointer.Y) != hovered)
                        HideHint();
                }
                token.ThrowIfCancellationRequested();
                status.Text = $"{results.Items.Count:N0} matches. Double-click to open." +
                    (mailbox is null ? " Cached mail only." : account.ConnectionFailed ? " Folder list may be incomplete." : "") +
                    (failed > 0 ? $" Incomplete results for {failed} folders." : "");
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                if (running == load && !dialog.IsDisposed)
                    status.Text = $"Stopped. {results.Items.Count:N0} matches so far.";
            }
            catch (Exception)
            {
                status.Text = "Search could not finish. Please try again.";
            }
            finally
            {
                if (running == load && !dialog.IsDisposed)
                {
                    running = null;
                    stop.Hide();
                }
            }
        }
        dialog.Show(this);
    }
}
