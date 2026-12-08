namespace Lit3Mail;

internal sealed class EmailAddressTextBox : TextBox
{
    private const int WmPaste = 0x0302;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmPaste && !ReadOnly && Clipboard.ContainsText())
        {
            string text = Clipboard.GetText();
            string address = text.Replace("mailto:", "", StringComparison.OrdinalIgnoreCase);
            if (address != text)
            {
                SelectedText = address;
                return;
            }
        }
        base.WndProc(ref message);
    }
}
