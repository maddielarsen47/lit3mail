using System.Text.RegularExpressions;

namespace Lit3Mail;

internal static class MailPreviewText
{
    private static readonly Regex InlineImagePlaceholder = new(
        @"\[cid:[^\]\r\n]+\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Format(string text) =>
        InlineImagePlaceholder.Replace(text, "[Image unavailable in text preview]");
}
