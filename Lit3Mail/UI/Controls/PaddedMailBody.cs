using System.Runtime.InteropServices;

namespace Lit3Mail;

// RichTextBox ignores Control.Padding. Set its native formatting rectangle so
// plain text and HTML fallbacks have the same reading inset as HTML previews.
internal sealed class PaddedMailBody : RichTextBox
{
    internal event Action<string>? OpenMailtoRequested;

    protected override void OnLinkClicked(LinkClickedEventArgs e)
    {
        base.OnLinkClicked(e);
        if (e.LinkText is { } address)
            HtmlMailPreview.OpenClickedLink(this, address, true, OpenMailtoRequested);
    }

    internal void ShowFind() => PreviewFind.Show(this);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F))
        {
            ShowFind();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateTextInset();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateTextInset();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateTextInset();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        UpdateTextInset();
    }

    private void UpdateTextInset()
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        int inset = LogicalToDeviceUnits(16);
        int left = Math.Min(inset, Math.Max(0, (ClientSize.Width - 1) / 2));
        int top = Math.Min(inset, Math.Max(0, (ClientSize.Height - 1) / 2));
        var rectangle = new TextRectangle
        {
            Left = left, Top = top,
            Right = Math.Max(left + 1, ClientSize.Width - inset),
            Bottom = Math.Max(top + 1, ClientSize.Height - inset)
        };
        SendMessage(Handle, 0x00B3 /* EM_SETRECT */, 0, ref rectangle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextRectangle { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, ref TextRectangle rectangle);
}
