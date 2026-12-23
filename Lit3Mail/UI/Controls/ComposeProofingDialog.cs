using System.Globalization;
using System.Runtime.InteropServices;

namespace Lit3Mail;

internal sealed class ComposeProofingDialog : Form
{
    private readonly MailBodyEditor editor;
    private readonly ComboBox language = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Dock = DockStyle.Fill, AccessibleName = "Proofing language" };
    private readonly ListBox issues = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true, AccessibleName = "Errors and grammar suggestions" };
    private readonly ComboBox replacement = new() { FlatStyle = FlatStyle.Flat, Dock = DockStyle.Fill, AccessibleName = "Suggestions or replacement text" };
    private readonly Label status = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly Button change = new() { Text = "Replace", AutoSize = true };
    private readonly Button ignore = new() { Text = "Ignore", AutoSize = true };
    private readonly Button add = new() { Text = "Add to dictionary", AutoSize = true };
    private readonly Button recheck = new() { Text = "Check again", AutoSize = true };
    private string snapshot = "";
    private bool busy;
    private bool checkQueued;
    private sealed record Language(string Tag)
    {
        public override string ToString()
        {
            try { return $"{CultureInfo.GetCultureInfo(Tag).DisplayName} ({Tag})"; }
            catch (CultureNotFoundException) { return Tag; }
        }
    }

    internal ComposeProofingDialog(MailBodyEditor editor)
    {
        this.editor = editor;
        Text = "Spelling and grammar";
        Font = editor.FindForm()?.Font ?? SystemFonts.MessageBoxFont!;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(760, 580);
        MinimumSize = new Size(560, 480);
        ShowInTaskbar = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 10 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(new RowStyle(row == 4 ? SizeType.Percent : SizeType.AutoSize, row == 4 ? 100 : 0));
        Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 8, 0, 6) };
        layout.Controls.Add(Caption("Language"), 0, 0);
        language.Margin = new Padding(0, 0, 0, 10);
        layout.Controls.Add(language, 0, 1);
        var description = new Label { Text = "Local spelling and basic English grammar checks. Select an issue below to review it.", AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        layout.Controls.Add(description, 0, 2);
        layout.Controls.Add(Caption("Errors and grammar suggestions"), 0, 3);
        issues.Margin = new Padding(0, 0, 0, 12);
        layout.Controls.Add(issues, 0, 4);
        layout.Controls.Add(Caption("Suggestions / replacement"), 0, 5);
        replacement.Margin = new Padding(0, 0, 0, 6);
        layout.Controls.Add(replacement, 0, 6);
        var replacementHelp = new Label { Text = "Choose a suggestion or type your own correction, then select Replace.", AutoSize = true, Margin = new Padding(0, 0, 0, 12) };
        layout.Controls.Add(replacementHelp, 0, 7);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 0, 0, 12) };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([change, ignore, add, recheck, close]);
        foreach (Button button in buttons.Controls)
        {
            button.Margin = new Padding(0, 0, 8, 6);
            button.Padding = new Padding(8, 4, 8, 4);
            button.MinimumSize = new Size(80, 32);
        }
        layout.Controls.Add(buttons, 0, 8);
        status.Margin = Padding.Empty;
        layout.Controls.Add(status, 0, 9);
        layout.ClientSizeChanged += (_, _) =>
        {
            int width = Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal);
            description.MaximumSize = replacementHelp.MaximumSize = status.MaximumSize = new Size(width, 0);
        };
        Controls.Add(layout);
        CancelButton = close;
        ActiveControl = issues;
        ThemedPopup.ApplyTo(this);
        issues.SelectedIndexChanged += (_, _) => SelectIssue();
        change.Click += async (_, _) =>
        {
            if (issues.SelectedItem is not ProofingIssue issue || !SnapshotMatches()) return;
            editor.Select(issue.Start, issue.Length);
            editor.SelectedText = replacement.Text;
            await CheckAsync();
        };
        ignore.Click += (_, _) =>
        {
            if (issues.SelectedItem is not ProofingIssue issue) return;
            editor.IgnoreIssue(issue);
            int index = issues.SelectedIndex;
            for (int i = issues.Items.Count - 1; i >= 0; i--)
                if (!editor.ShouldReport((ProofingIssue)issues.Items[i]!))
                    issues.Items.RemoveAt(i);
            UpdateStatus();
            if (issues.Items.Count > 0) issues.SelectedIndex = Math.Min(index, issues.Items.Count - 1);
            SelectIssue();
        };
        add.Click += async (_, _) =>
        {
            if (issues.SelectedItem is not ProofingIssue { Spelling: true } issue || language.SelectedItem is not Language selected) return;
            SetBusy(true);
            bool added = false;
            try { await Task.Run(() => ComposeProofing.AddWord(selected.Tag, issue.Text)); added = true; }
            catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { status.Text = "Could not save this word to your personal dictionary. Check access to Lit3Mail's settings folder."; }
            finally { if (!IsDisposed) SetBusy(false); }
            if (!IsDisposed && added) await CheckAsync();
        };
        recheck.Click += async (_, _) => await CheckAsync();
        language.SelectedIndexChanged += async (_, _) =>
        {
            ComposeProofing.PreferredLanguage = (language.SelectedItem as Language)?.Tag;
            await CheckAsync();
        };
        Shown += async (_, _) =>
        {
            SetBusy(true);
            try
            {
                var languages = await Task.Run(ComposeProofing.Languages);
                if (IsDisposed) return;
                language.Items.AddRange(languages.OrderBy(tag => tag).Select(tag => new Language(tag)).ToArray());
                string desired = ComposeProofing.PreferredLanguage ?? CultureInfo.CurrentCulture.Name;
                int index = Array.FindIndex(language.Items.Cast<Language>().ToArray(), item => item.Tag.Equals(desired, StringComparison.OrdinalIgnoreCase));
                if (index < 0) index = Array.FindIndex(language.Items.Cast<Language>().ToArray(), item => item.Tag.Equals("en-AU", StringComparison.OrdinalIgnoreCase));
                SetBusy(false);
                if (language.Items.Count > 0) language.SelectedIndex = Math.Max(0, index);
                else status.Text = "No Windows spelling dictionaries are installed. Add a language in Windows Settings > Time & language.";
            }
            catch (Exception error) when (error is COMException or TypeLoadException or UnauthorizedAccessException)
            {
                if (!IsDisposed) { SetBusy(false); status.Text = "Windows spell checking is unavailable. Check installed language dictionaries in Windows Settings."; }
            }
        };
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // Native handles and automatic Windows colours are ready before the first paint.
        ThemedPopup.RefreshColors(this);
    }

    private bool SnapshotMatches()
    {
        if (!editor.IsDisposed && editor.Text == snapshot) return true;
        status.Text = "The message changed. Choose Check again before applying a correction.";
        return false;
    }

    private async Task CheckAsync()
    {
        if (IsDisposed || language.SelectedItem is not Language selected || editor.IsDisposed) return;
        if (busy) { checkQueued = true; return; }
        checkQueued = false;
        snapshot = editor.Text;
        string text = snapshot;
        SetBusy(true);
        status.Text = "Checking…";
        try
        {
            var found = await Task.Run(() => ComposeProofing.Check(text, selected.Tag));
            if (IsDisposed || editor.IsDisposed || (language.SelectedItem as Language)?.Tag != selected.Tag) return;
            issues.Items.Clear();
            issues.Items.AddRange(found.Where(editor.ShouldReport).Cast<object>().ToArray());
            UpdateStatus();
            if (issues.Items.Count > 0) issues.SelectedIndex = 0;
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            if (!IsDisposed) status.Text = "Could not check this message with the selected Windows dictionary. Try another language.";
        }
        finally
        {
            if (!IsDisposed)
            {
                SetBusy(false);
                if (checkQueued) await CheckAsync();
            }
        }
    }

    private void UpdateStatus() => status.Text = issues.Items.Count == 0
        ? "No spelling or basic grammar suggestions."
        : $"{issues.Items.Count} suggestions. Changes are applied only when you choose Replace.";

    private void SetBusy(bool value)
    {
        busy = value;
        recheck.Enabled = !value;
        SelectIssue();
    }

    private void SelectIssue()
    {
        var issue = issues.SelectedItem as ProofingIssue;
        change.Enabled = ignore.Enabled = !busy && issue is not null;
        add.Enabled = !busy && issue?.Spelling == true && !issue.Text.Any(char.IsWhiteSpace);
        if (busy) return;
        replacement.Items.Clear();
        if (issue is null) { replacement.Text = ""; return; }
        replacement.Items.AddRange(issue.Suggestions);
        replacement.Text = issue.Suggestions.FirstOrDefault() ?? issue.Text;
        if (SnapshotMatches()) { editor.Select(issue.Start, issue.Length); editor.ScrollToCaret(); }
    }
}
