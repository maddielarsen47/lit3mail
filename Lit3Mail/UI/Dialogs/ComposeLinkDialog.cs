namespace Lit3Mail;

internal sealed class ComposeLinkDialog : Form
{
    private readonly TextBox label = new() { AccessibleName = "Display text", Dock = DockStyle.Fill };
    private readonly TextBox address = new() { AccessibleName = "Link address", Dock = DockStyle.Fill };

    internal string LabelText => string.IsNullOrWhiteSpace(label.Text) ? address.Text.Trim() : label.Text;
    internal string Target => address.Text.Trim();

    internal ComposeLinkDialog(string displayText, string target)
    {
        Text = "Link";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var fields = new TableLayoutPanel
        {
            AutoSize = true, ColumnCount = 1, Padding = new Padding(12), Dock = DockStyle.Fill
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
        label.Text = displayText;
        address.Text = target;
        fields.Controls.Add(new Label { Text = "&Display text (optional)", AutoSize = true });
        fields.Controls.Add(label);
        fields.Controls.Add(new Label { Text = "&Address (https://, http://, www. or mailto:)", AutoSize = true });
        fields.Controls.Add(address);
        var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right };
        var apply = new Button { Text = "Apply", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([apply, cancel]);
        fields.Controls.Add(buttons);
        Controls.Add(fields);
        AcceptButton = apply;
        CancelButton = cancel;
        apply.Enabled = MailBodyEditor.LinkTarget(Target) is not null;
        address.TextChanged += (_, _) => apply.Enabled = MailBodyEditor.LinkTarget(Target) is not null;
        ThemedPopup.ApplyTo(this);
        ActiveControl = address;
    }
}
