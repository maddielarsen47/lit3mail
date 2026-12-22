using Microsoft.Win32;
using System.Runtime.CompilerServices;

namespace Lit3Mail;

internal static class ThemedPopup
{
    private static readonly Color Surface = Color.FromArgb(24, 30, 42);
    private static readonly Color Chrome = Color.FromArgb(32, 41, 57);
    private static readonly Color Ink = Color.FromArgb(232, 239, 249);
    private static readonly Color Border = Color.FromArgb(52, 65, 85);
    private static readonly Color Hover = Color.FromArgb(49, 78, 119);

    private static readonly ConditionalWeakTable<Form, object> ManagedWindows = new();

    internal static bool? UseDarkTheme { get; set; }

    private static bool IsDark => !SystemInformation.HighContrast && (UseDarkTheme ?? WindowsUsesDarkTheme());

    internal static bool WindowsUsesDarkTheme() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;

    internal static void ApplyTo(Form form)
    {
        using var stream = typeof(ThemedPopup).Assembly.GetManifestResourceStream("Lit3Mail.Envelope.ico")!;
        var appIcon = new Icon(stream);
        form.Icon = appIcon;
        form.ShowIcon = true;
        form.Disposed += (_, _) => appIcon.Dispose();
        ManagedWindows.GetValue(form, static _ => new object());
        WindowChromeTheme.Apply(form, IsDark);
        RefreshColors(form);
    }

    internal static void RefreshColors(Form form)
    {
        if (!ManagedWindows.TryGetValue(form, out _))
            return;
        bool dark = IsDark;
        Color surface = dark ? Surface : Color.White;
        Color chrome = dark ? Chrome : Color.FromArgb(239, 244, 251);
        Color ink = dark ? Ink : Color.FromArgb(25, 43, 69);
        Color border = dark ? Border : Color.FromArgb(215, 225, 238);
        Color hover = dark ? Hover : Color.FromArgb(216, 233, 255);
        if (SystemInformation.HighContrast)
        {
            surface = SystemColors.Window;
            chrome = SystemColors.Control;
            ink = border = SystemColors.WindowText;
            hover = SystemColors.Highlight;
        }
        ApplyColors(form, surface, chrome, ink, border, hover);
        EntryBorderTheme.Apply(form, border, chrome, ink);
    }

    private static void ApplyColors(Control control, Color surface, Color chrome, Color ink, Color border, Color hover)
    {
        control.BackColor = control is Button or ComboBox ? chrome : surface;
        control.ForeColor = ink;
        if (control is Button button)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.UseVisualStyleBackColor = false;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = border;
            button.FlatAppearance.MouseOverBackColor = hover;
            button.FlatAppearance.MouseDownBackColor = hover;
            button.Paint -= PaintButton;
            button.Paint += PaintButton;
            button.Invalidate();
        }
        foreach (Control child in control.Controls)
            ApplyColors(child, surface, chrome, ink, border, hover);
    }

    private static void PaintButton(object? sender, PaintEventArgs args)
    {
        if (sender is not Button button || button.Width < 2 || button.Height < 2)
            return;
        var bounds = button.ClientRectangle;
        bool hovered = button.Enabled && bounds.Contains(button.PointToClient(Cursor.Position));
        Color background = hovered ? button.FlatAppearance.MouseOverBackColor : button.BackColor;
        Color ink = button.Enabled ? button.ForeColor : SystemColors.GrayText;
        using var fill = new SolidBrush(background);
        using var border = new Pen(button.FlatAppearance.BorderColor);
        args.Graphics.FillRectangle(fill, bounds);
        args.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
        TextRenderer.DrawText(args.Graphics, button.Text, button.Font, Rectangle.Inflate(bounds, -6, -2), ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        if (button.Focused && button.Width > 8 && button.Height > 8)
            ControlPaint.DrawFocusRectangle(args.Graphics, Rectangle.Inflate(bounds, -4, -4), ink, background);
    }

    internal static DialogResult Show(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) =>
        Show(null, text, caption, buttons, icon);

    internal static IWin32Window? GetDialogOwner(IWin32Window? owner) =>
        owner is Control control && control.FindForm() is MailForm main ? main.ComposeDialogOwner : owner;

    internal static DialogResult Show(IWin32Window? owner, string text, string caption,
        MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None,
        MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1,
        IReadOnlyDictionary<DialogResult, string>? buttonLabels = null)
    {
        owner = GetDialogOwner(owner);

        using var dialogFont = new Font("Segoe UI", 10);
        using var dialog = new Form
        {
            Text = caption, Font = dialogFont, AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.FixedSingle, ShowInTaskbar = false,
            StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false
        };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 4, 12, 10)
        };
        var results = buttons switch
        {
            MessageBoxButtons.YesNo => new[] { DialogResult.Yes, DialogResult.No },
            MessageBoxButtons.YesNoCancel => [DialogResult.Yes, DialogResult.No, DialogResult.Cancel],
            _ => [DialogResult.OK]
        };
        var choices = results.Select(result => new Button
        {
            Text = buttonLabels?.GetValueOrDefault(result) ?? result.ToString(), DialogResult = result,
            AutoSize = true, MinimumSize = new Size(76, 28)
        }).ToArray();
        actions.Controls.AddRange(choices.Reverse().ToArray());

        Icon? symbol = icon switch
        {
            MessageBoxIcon.Error => SystemIcons.Error,
            MessageBoxIcon.Warning => SystemIcons.Warning,
            MessageBoxIcon.Information => SystemIcons.Information,
            MessageBoxIcon.Question => SystemIcons.Question,
            _ => null
        };
        using var bitmap = symbol?.ToBitmap();
        int inset = bitmap is null ? 16 : 60;
        int messageWidth = 380;
        var label = new Label
        {
            Text = text, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(messageWidth, 0),
            Location = new Point(inset, 16)
        };
        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        content.Controls.Add(label);
        if (bitmap is not null)
            content.Controls.Add(new PictureBox { Image = bitmap, Location = new Point(16, 16), Size = bitmap.Size });
        dialog.Controls.Add(content);
        dialog.Controls.Add(actions);

        int preferredHeight = label.GetPreferredSize(new Size(messageWidth, 0)).Height;
        int contentHeight = Math.Clamp(preferredHeight + 32, 64, 280);
        dialog.ClientSize = new Size(inset + messageWidth + 28, contentHeight + actions.PreferredSize.Height);
        int index = defaultButton switch
        {
            MessageBoxDefaultButton.Button2 => 1,
            MessageBoxDefaultButton.Button3 => 2,
            _ => 0
        };
        dialog.AcceptButton = choices[Math.Min(index, choices.Length - 1)];
        dialog.ActiveControl = (Control)dialog.AcceptButton;
        dialog.CancelButton = choices.FirstOrDefault(button => button.DialogResult is DialogResult.Cancel or DialogResult.OK);
        ApplyTo(dialog);
        return owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
    }
}
