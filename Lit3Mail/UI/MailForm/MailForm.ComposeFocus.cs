namespace Lit3Mail;

public partial class MailForm
{
    private Form? expandedComposeEditor;
    private Action? restoreComposeEditor;
    private Button? expandComposeButton;
    private ToolTip? composeToolbarHints;

    private void UpdateExpandButton(bool expanded)
    {
        if (expandComposeButton is not { IsDisposed: false } button) return;
        button.Text = expanded ? "Collapse" : "Expand";
        button.AccessibleName = expanded ? "Collapse editor (Esc)" : "Expand editor to full screen";
        composeToolbarHints?.SetToolTip(button, button.AccessibleName);
    }

    private void CollapseComposeEditor() => restoreComposeEditor?.Invoke();

    private void ExpandComposeEditor()
    {
        if (expandedComposeEditor is not null) { CollapseComposeEditor(); return; }
        if (composeWindow is not { } window || composeBody.Parent is not { } frame ||
            frame.Parent is not TableLayoutPanel fields || fields.Parent is not Panel scroll)
            return;

        // Keep controls and the native editor handle in place to retain RichEdit undo history.
        var state = window.WindowState;
        var bounds = state == FormWindowState.Normal ? window.Bounds : window.RestoreBounds;
        var border = window.FormBorderStyle;
        var rowStyles = fields.RowStyles.Cast<RowStyle>().Select(row => (Row: row, row.SizeType, row.Height)).ToArray();
        var visibility = fields.Controls.Cast<Control>().Select(control => (Control: control, control.Visible)).ToArray();
        var dock = fields.Dock;
        bool autoSize = fields.AutoSize, autoScroll = scroll.AutoScroll;
        Point scrollPosition = scroll.AutoScrollPosition;
        var padding = composePage.Padding;
        bool statusVisible = composeStatus.Visible;
        var back = new Button { Text = "Return to message (Esc)", AutoSize = true };
        if (expandComposeButton is { } template)
        {
            back.Font = template.Font;
            back.FlatStyle = template.FlatStyle;
            back.BackColor = template.BackColor;
            back.ForeColor = template.ForeColor;
            back.UseVisualStyleBackColor = template.UseVisualStyleBackColor;
            back.Padding = template.Padding;
            back.Margin = template.Margin;
            back.FlatAppearance.BorderColor = template.FlatAppearance.BorderColor;
            back.FlatAppearance.BorderSize = template.FlatAppearance.BorderSize;
            back.FlatAppearance.MouseOverBackColor = template.FlatAppearance.MouseOverBackColor;
            back.FlatAppearance.MouseDownBackColor = template.FlatAppearance.MouseDownBackColor;
            back.AutoSize = false;
            back.Size = new Size(TextRenderer.MeasureText(back.Text, back.Font).Width + 16, template.Height);
        }
        back.Click += (_, _) => CollapseComposeEditor();
        var escape = new ComposeFocusEscape(window, CollapseComposeEditor);
        EventHandler disposed = (_, _) => CollapseComposeEditor();
        window.Disposed += disposed;
        expandedComposeEditor = window;
        UpdateExpandButton(true);
        restoreComposeEditor = () =>
        {
            restoreComposeEditor = null;
            Application.RemoveMessageFilter(escape);
            window.Disposed -= disposed;
            if (window.IsDisposed) { expandedComposeEditor = null; back.Dispose(); return; }
            fields.SuspendLayout();
            composeFormatting.Controls.Remove(back);
            back.Dispose();
            foreach (var item in rowStyles) { item.Row.SizeType = item.SizeType; item.Row.Height = item.Height; }
            foreach (var item in visibility) item.Control.Visible = item.Visible;
            fields.AutoSize = autoSize;
            fields.Dock = dock;
            scroll.AutoScroll = autoScroll;
            composePage.Padding = padding;
            composeStatus.Visible = statusVisible;
            fields.ResumeLayout(true);
            window.FormBorderStyle = border;
            window.WindowState = FormWindowState.Normal;
            window.Bounds = bounds;
            window.WindowState = state;
            expandedComposeEditor = null;
            UpdateExpandButton(false);
            fields.PerformLayout();
            scroll.AutoScrollPosition = new Point(-scrollPosition.X, -scrollPosition.Y);
            composeBody.Focus();
        };
        fields.SuspendLayout();
        scroll.AutoScrollPosition = Point.Empty;
        scroll.AutoScroll = false;
        composePage.Padding = new Padding(16);
        composeStatus.Hide();
        foreach (var item in visibility)
            item.Control.Visible = item.Control == frame || item.Control == composeFormatting;
        foreach (var item in rowStyles) { item.Row.SizeType = SizeType.Absolute; item.Row.Height = 0; }
        fields.RowStyles[fields.GetRow(composeFormatting)].SizeType = SizeType.AutoSize;
        var bodyRow = fields.RowStyles[fields.GetRow(frame)];
        bodyRow.SizeType = SizeType.Percent;
        bodyRow.Height = 100;
        fields.AutoSize = false;
        fields.Dock = DockStyle.Fill;
        composeFormatting.Controls.Add(back);
        composeFormatting.Controls.SetChildIndex(back, 0);
        fields.ResumeLayout(true);
        window.FormBorderStyle = FormBorderStyle.None;
        window.WindowState = FormWindowState.Maximized;
        Application.AddMessageFilter(escape);
        composeBody.Focus();
    }

    private sealed class ComposeFocusEscape(Form window, Action collapse) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg != 0x0100 || (Keys)(int)message.WParam != Keys.Escape || Form.ActiveForm != window)
                return false;
            collapse();
            return true;
        }
    }
}
