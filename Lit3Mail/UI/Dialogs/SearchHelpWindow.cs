namespace Lit3Mail;

internal sealed class SearchHelpWindow : Form
{
    internal SearchHelpWindow()
    {
        Text = "Search guide";
        var textFont = new Font("Segoe UI", 10);
        var headingFont = new Font(textFont, FontStyle.Bold);
        var exampleFont = new Font("Consolas", 10);
        Font = textFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(800, 760);
        MinimumSize = new Size(660, 460);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(22, 20, 22, 12) };
        var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
        viewport.Controls.Add(table);
        AddText("Search this folder or use Search All for this account", true);
        AddText("Combine filters with spaces. All filters must match for a search result to appear. Use quotes to match an exact phrase.");
        AddText("Fields", true);
        AddExample("from:alex@example.com", "Mail from this sender");
        AddExample("to:sam@example.com", "Mail addressed to this recipient");
        AddExample("subject:invoice", "Find text in the subject only");
        AddExample("subject:\"Project update\"", "Match this phrase in the subject");
        AddExample("\"Project update\"", "Match the phrase in headers or message text");
        AddText("Dates", true);
        AddText("Use YYYY-MM-DD and the dates displayed in the email list.");
        AddExample("after:2026-11-01", "November 1 onward, including November 1");
        AddExample("before:2026-12-01", "Earlier than December 1");
        AddExample("date:2026-11-15", "Only November 15");
        AddExample("date:2026-11-01..2026-11-30", "November 1 through 30, including both dates");
        AddText("Combined example", true);
        AddText("from:alex@example.com subject:\"Project update\"\nafter:2026-11-01 before:2026-12-01", code: true);
        AddText("Other", true);
        AddText("For a literal quote inside a quoted phrase, type \\\". For a backslash, type \\\\.");
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 8, 16, 16) };
        var close = new Button { Text = "Close", AutoSize = true, MinimumSize = new Size(90, 32), DialogResult = DialogResult.Cancel };
        footer.Controls.Add(close);
        Controls.Add(viewport);
        Controls.Add(footer);
        AcceptButton = CancelButton = close;
        Disposed += (_, _) => { textFont.Dispose(); headingFont.Dispose(); exampleFont.Dispose(); };
        ThemedPopup.ApplyTo(this);

        void AddText(string text, bool heading = false, bool code = false)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var label = new Label { Text = text, AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
                Font = heading ? headingFont : code ? exampleFont : textFont,
                Margin = new Padding(0, heading ? 10 : 0, 0, 8) };
            table.Controls.Add(label, 0, row);
            table.SetColumnSpan(label, 2);
        }
        void AddExample(string example, string explanation)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label { Text = example, Font = exampleFont, AutoSize = true, Dock = DockStyle.Fill,
                UseMnemonic = false, Margin = new Padding(0, 0, 16, 8) }, 0, row);
            table.Controls.Add(new Label { Text = explanation, AutoSize = true, Dock = DockStyle.Fill,
                UseMnemonic = false, Margin = new Padding(0, 0, 0, 8) }, 1, row);
        }
    }

    internal static void ShowGuide(IWin32Window? owner)
    {
        using var guide = new SearchHelpWindow();
        owner = ThemedPopup.GetDialogOwner(owner);
        if (owner is null) guide.ShowDialog();
        else guide.ShowDialog(owner);
    }
}
