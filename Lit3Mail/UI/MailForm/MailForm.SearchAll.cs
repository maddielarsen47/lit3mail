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
                var matches = await Task.Run(() => database!.SearchFolderCache(accountId, folder, key, query, token), token);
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
                    results.BeginUpdate();
                    try
                    {
                        foreach (var mail in batch.Matches)
                        {
                            if (!previous.Remove(mail.Id, out var item))
                            {
                                string name = string.IsNullOrWhiteSpace(mail.CorrespondentName)
                                    ? (mail.Folder is "Sent" or "Drafts" ? mail.ToAddresses : mail.FromAddress)
                                    : mail.CorrespondentName;
                                item = new ListViewItem(new[] { mail.Subject, name, batch.Title, mail.Date.ToString("g") })
                                    { Tag = mail };
                                added.Add(item);
                            }
                            current.Add(mail.Id, item);
                        }
                        foreach (var stale in previous.Values)
                            stale.Remove();
                        if (added.Count > 0)
                            results.Items.AddRange(added.ToArray());
                        rows[batch.Folder] = current;
                    }
                    finally { results.EndUpdate(); }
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
