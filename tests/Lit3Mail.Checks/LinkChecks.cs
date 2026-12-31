using Lit3Mail;

internal static partial class Program
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendEditorMessage(nint window, uint message, nint buttons, nint position);

    private static void ClickLinkText(MailBodyEditor editor, int index)
    {
        editor.Select(0, 0);
        var point = editor.GetPositionFromCharIndex(index);
        int position = ((point.Y + editor.Font.Height / 2) << 16) | point.X;
        SendEditorMessage(editor.Handle, 0x0201, 1, position); // WM_LBUTTONDOWN
        SendEditorMessage(editor.Handle, 0x0202, 0, position); // WM_LBUTTONUP
        Check(editor.SelectionStart == index && editor.SelectionLength == 0,
            $"Clicking linked text places the caret at {index} (actual {editor.SelectionStart})");
    }

    private static void CheckLinks()
    {
        using var editor = new MailBodyEditor();
        const string text = "Go https://example.test/abc. www.example.org file:///C:/test";
        editor.SetPlainText(text);
        string Html() => MailBodyEditor.GetMessageContent(editor.Rtf!, editor.GetVisibleText()).Html!;
        string html = Html();
        Check(html.Contains("href=\"https://example.test/abc\"") &&
            html.Contains("href=\"https://www.example.org/\"") && !html.Contains("href=\"file:"),
            "Automatic web links exclude punctuation and unsupported schemes");
        editor.Select(10, 0);
        editor.RemoveLink();
        Check(editor.GetVisibleText() == text && !Html().Contains("href=\"https://example.test/abc\""),
            "Removing an automatic link keeps the visible text");
        editor.Select(3, 25);
        Check(editor.GetVisibleText(selectionOnly: true) == "https://example.test/abc",
            "Relinking a URL uses only its visible characters");
        editor.SetPlainText("See this document here.");
        editor.Select(4, 13);
        editor.InsertLink("this document", "https://example.test/a?x=1&b=2");
        Check(editor.GetVisibleText() == "See this document here." && Html().Contains("a?x=1&amp;b=2"),
            "Named links have escaped targets and plain-text labels");
        using var draft = new MailBodyEditor();
        draft.InsertHtmlOrText(Html());
        draft.Select(draft.Text.IndexOf("document") + 2, 0);
        Check(draft.SelectLink() == ("this document", "https://example.test/a?x=1&b=2"),
            "Caret finds a saved draft link");
        draft.InsertLink("new label", "https://example.org/test");
        draft.Select(draft.Text.IndexOf("label"), 2);
        draft.RemoveLink();
        Check(draft.GetVisibleText() == "See new label here." && !draft.Text.Contains("HYPERLINK") &&
            !MailBodyEditor.GetMessageContent(draft.Rtf!, draft.GetVisibleText()).Html!.Contains("<a "),
            "Removing a named link keeps its label and surrounding text");
        editor.SetPlainText("");
        editor.InsertHtmlOrText("<a href=\"https://one.test/\">One</a><a href=\"https://two.test/\">Two</a>");
        editor.Select(editor.Text.LastIndexOf("Two") + 1, 0);
        editor.RemoveLink();
        Check(editor.GetVisibleText() == "OneTwo" && Html().Contains("https://one.test/") &&
            !Html().Contains("https://two.test/"), "Unlink leaves adjacent named links intact");
        editor.SetPlainText("Try www.example.org!");
        editor.Select(7, 0);
        editor.RemoveLink();
        Check(editor.GetVisibleText() == "Try www.example.org!" && !Html().Contains("<a "),
            "Unlink suppresses automatic www detection without exposing hidden text");
        Check(MailBodyEditor.LinkTarget("javascript:alert(1)") is null &&
            MailBodyEditor.LinkTarget("https://lit3mail-preview.invalid/") is null &&
            MailBodyEditor.LinkTarget("mailto:user@example.test") == "mailto:user@example.test",
            "Link destinations support email and exclude unsupported and internal addresses");
    }
}
