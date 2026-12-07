namespace Lit3Mail;

internal sealed class SettingsSectionHeading : Label
{
    private Color dividerColor = SystemColors.ControlDark;

    public SettingsSectionHeading() => UseMnemonic = false;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Color DividerColor
    {
        get => dividerColor;
        set { dividerColor = value; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(dividerColor);
        e.Graphics.DrawLine(pen, 0, Height - 1, Math.Max(0, Width - 1), Height - 1);
    }
}
