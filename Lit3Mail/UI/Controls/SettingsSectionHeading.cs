namespace Lit3Mail;

internal sealed class SettingsSectionHeading : CheckBox
{
    private Color dividerColor = SystemColors.ControlDark;
    private readonly List<Control> members = [];
    // The flat button has a slightly larger text inset than a row label.
    internal int CaptionIndent => Padding.Left + LogicalToDeviceUnits(3);

    internal SettingsSectionHeading(string title, bool expanded)
    {
        UseMnemonic = false;
        Text = title;
        AccessibleName = title;
        Appearance = Appearance.Button;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        TextAlign = ContentAlignment.MiddleLeft;
        Cursor = Cursors.Hand;
        Checked = expanded;
        UpdateCaption();
        CheckedChanged += (_, _) =>
        {
            UpdateCaption();
            Parent?.SuspendLayout();
            try
            {
                foreach (var control in members)
                    control.Visible = Checked;
            }
            finally { Parent?.ResumeLayout(true); }
        };

        void UpdateCaption()
        {
            AccessibleDescription = Checked ? "Expanded. Press Space to collapse." : "Collapsed. Press Space to expand.";
            Invalidate();
        }
    }

    internal void Include(Control control)
    {
        members.Add(control);
        control.Visible = Checked;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Color DividerColor
    {
        get => dividerColor;
        set { dividerColor = value; Invalidate(); }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var size = base.GetPreferredSize(proposedSize);
        // Reserve a full line inside the flat checkbox's drawing insets, above the divider.
        int lineHeight = TextRenderer.MeasureText(Text, Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Height;
        size.Height = Math.Max(size.Height, lineHeight + Padding.Vertical + LogicalToDeviceUnits(12));
        return size;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        // Give the arrow its own column so font fallback and spacing cannot shift the title.
        TextRenderer.DrawText(e.Graphics, Checked ? "▾" : "▸", Font,
            new Rectangle(0, 0, Padding.Left, Height), ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPadding);
        using var pen = new Pen(dividerColor);
        e.Graphics.DrawLine(pen, 0, Height - 1, Math.Max(0, Width - 1), Height - 1);
    }
}
