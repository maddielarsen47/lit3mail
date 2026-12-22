namespace Lit3Mail;

// Plain values and help text share the same left edge as the Settings inputs.
internal sealed class SettingsTextLabel : Label
{
    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = MaximumSize.Width > 0 ? MaximumSize.Width : proposedSize.Width;
        if (width <= 1) width = int.MaxValue;
        var size = TextRenderer.MeasureText(Text, Font,
            new Size(Math.Max(1, width - Padding.Horizontal), int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        return new Size(size.Width + Padding.Horizontal, size.Height + Padding.Vertical);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var bounds = Rectangle.FromLTRB(Padding.Left, Padding.Top,
            ClientSize.Width - Padding.Right, ClientSize.Height - Padding.Bottom);
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.WordBreak |
            TextFormatFlags.PreserveGraphicsClipping;
        if (!UseMnemonic) flags |= TextFormatFlags.NoPrefix;
        if (RightToLeft == RightToLeft.Yes)
            flags |= TextFormatFlags.RightToLeft | TextFormatFlags.Right;
        TextRenderer.DrawText(e.Graphics, Text, Font, bounds,
            Enabled ? ForeColor : SystemColors.GrayText, flags);
    }
}
