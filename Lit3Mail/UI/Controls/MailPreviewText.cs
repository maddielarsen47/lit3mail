using System.Text.RegularExpressions;

namespace Lit3Mail;

internal static class MailPreviewText
{
    internal const int ExcerptScanLength = 32768;

    private static readonly Regex HtmlMarkup = new(
        @"<!--|<!doctype\s+html|</?(?:html|head|title|style|script|body|div|span|table|tr|td|p|br|a|img|font|h[1-6]|strong|b|i|ul|li)(?=[\s/>])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Some plain-text alternatives contain the stylesheet without its <style> tags.
    // Match only at the start of the remaining excerpt so prose about CSS survives.
    private static readonly Regex CssPrefix = new(
        """
        \G [\s\uFEFF\u200B]* (?:
            /\* .*? (?:\*/|\z)
          | @import \s* (?:url\s*\([^)]*(?:\)|\z) | "[^"]*(?:"|\z) | '[^']*(?:'|\z)) (?:[^\r\n;{}]*;)?
          | (?<block>
                (?: @(?:media|font-face|supports|keyframes|page)\b
                  | [.#*:][\w-]
                  | (?:html|body|table|td|tr|div|span|p|a|img|h[1-6])\b )
                [^{};]* \{ (?= \s* (?: [\w-]+\s*: | [^{};]*\{ | \} | /\* ) )
            )
        )
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnorePatternWhitespace);

    internal static string ExcerptContent(string body)
    {
        string text = body[..Math.Min(body.Length, ExcerptScanLength)];
        if (HtmlMarkup.IsMatch(text))
            text = ServerMailbox.ReadHtmlAsText(text);

        int start = 0;
        while (CssPrefix.Match(text, start) is { Success: true } match)
        {
            start += match.Length;
            if (!match.Groups["block"].Success)
                continue;

            // Media queries can contain nested rules. A partial block at the
            // download boundary has no readable text to show.
            int depth = 1;
            while (start < text.Length && depth > 0)
            {
                char c = text[start++];
                if (c == '{') depth++;
                if (c == '}') depth--;
            }
        }
        return Format(text[start..]);
    }

    private static readonly Regex InlineImagePlaceholder = new(
        @"\[cid:[^\]\r\n]+\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Format(string text) =>
        InlineImagePlaceholder.Replace(text, "[Image unavailable in text preview]");
}
