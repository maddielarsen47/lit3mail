using System.Runtime.CompilerServices;

namespace Lit3Mail;

internal static class PreviewFind
{
    private static readonly ConditionalWeakTable<RichTextBox, FindWindow> Windows = new();

    internal static void Show(RichTextBox body)
    {
        if (body.IsDisposed || body.FindForm() is not { } owner)
            return;
        if (!Windows.TryGetValue(body, out var window) || window.IsDisposed)
        {
            window = new FindWindow(body);
            Windows.Remove(body);
            Windows.Add(body, window);
        }
        if (!window.Visible)
            window.Show(owner);
        window.Activate();
        window.FocusQuery();
    }

    internal static int Match(string text, string query, int start, bool backwards)
    {
        if (query.Length == 0 || text.Length == 0)
            return -1;
        start = Math.Clamp(start, 0, text.Length);
        if (!backwards)
        {
            int index = text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
            return index >= 0 ? index : text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        }
        int previous = start > 0 ? text.LastIndexOf(query, start - 1, StringComparison.OrdinalIgnoreCase) : -1;
        return previous >= 0 ? previous : text.LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FindWindow : Form
    {
        private readonly RichTextBox body;
        private readonly TextBox query = new() { Width = 250, AccessibleName = "Find in email" };
        private readonly Label status = new() { AutoSize = true, AccessibleName = "Find result" };
        private string previousQuery = "";

        internal FindWindow(RichTextBox body)
        {
            this.body = body;
            Text = "Find in email";
            Font = body.Font;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var row = new FlowLayoutPanel { AutoSize = true, Padding = new Padding(12), WrapContents = false };
            var previous = new Button { Text = "Previous", AutoSize = true };
            var next = new Button { Text = "Next", AutoSize = true };
            var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
            row.Controls.AddRange([query, previous, next, close, status]);
            Controls.Add(row);
            AcceptButton = next;
            CancelButton = close;
            previous.Click += (_, _) => Find(true);
            next.Click += (_, _) => Find(false);
            close.Click += (_, _) => Close();
            body.Disposed += BodyDisposed;
            FormClosed += (_, _) =>
            {
                body.Disposed -= BodyDisposed;
                if (!body.IsDisposed && body.CanFocus)
                    body.Focus();
            };
            ThemedPopup.ApplyTo(this);
        }

        private void BodyDisposed(object? sender, EventArgs args) => Dispose();
        internal void FocusQuery() { query.Focus(); query.SelectAll(); }

        private void Find(bool backwards)
        {
            if (body.IsDisposed)
                return;
            string term = query.Text;
            int start = previousQuery == term ? body.SelectionStart + (backwards ? 0 : body.SelectionLength) : 0;
            int index = Match(body.Text, term, start, backwards);
            previousQuery = term;
            status.Text = index < 0 ? "No matches" : "";
            if (index >= 0)
            {
                body.HideSelection = false;
                body.Select(index, term.Length);
                body.ScrollToCaret();
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.F)) { FocusQuery(); return true; }
            if (keyData == (Keys.Shift | Keys.Enter)) { Find(true); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
