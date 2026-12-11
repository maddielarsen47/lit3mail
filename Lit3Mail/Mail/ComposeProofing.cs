using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;

namespace Lit3Mail;

internal sealed record ProofingIssue(int Start, int Length, string Text, string Description, string[] Suggestions, bool Spelling)
{
    public override string ToString() => $"{Description}: {Text}";
}

internal static class ComposeProofing
{
    private static readonly ProofingPreferences preferences = new(Path.Combine(LocalDatabase.DefaultFolder, "proofing.json"));
    private static string? sessionLanguage;
    internal static string? PreferredLanguage
    {
        get => sessionLanguage ?? preferences.Language;
        set
        {
            sessionLanguage = value;
            try { preferences.Language = value; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
    }
    private static ISpellCheckerFactory Factory() => (ISpellCheckerFactory)Activator.CreateInstance(
        Type.GetTypeFromCLSID(new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC"), throwOnError: true)!)!;

    internal static string[] Languages()
    {
        var factory = Factory();
        try { return Strings(factory.GetSupportedLanguages()).ToArray(); }
        finally { Marshal.ReleaseComObject(factory); }
    }

    private static IEnumerable<string> Strings(IEnumString values)
    {
        var result = new List<string>();
        try
        {
            var item = new string[1];
            while (values.Next(1, item, IntPtr.Zero) == 0) result.Add(item[0]);
        }
        finally { Marshal.ReleaseComObject(values); }
        return result;
    }

    internal static IReadOnlyList<ProofingIssue> Check(string text, string language, bool includeSuggestions = true,
        ProofingPreferences? personalDictionary = null)
    {
        var result = new List<ProofingIssue>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var accepted = (personalDictionary ?? preferences).AcceptedWords();
        var factory = Factory();
        try
        {
            var checker = factory.CreateSpellChecker(language);
            try
            {
                // Keep the original offsets while excluding addresses, URLs and old plain-text quotes.
                string checkedText = MaskExcludedText(text);
                var errors = checker.Check(checkedText);
                try
                {
                    while (errors.Next(out var error) == 0 && error is not null)
                    {
                        try
                        {
                            int start = checked((int)error.GetStartIndex()), length = checked((int)error.GetLength());
                            if (length <= 0 || start < 0 || start > text.Length - length) continue;
                            string word = text.Substring(start, length);
                            if (accepted.Contains(word)) continue;
                            int action = error.GetCorrectiveAction();
                            string[] suggestions = !includeSuggestions ? [] : action == 2 ? [error.GetReplacement()] : action == 3 ? [""] :
                                Strings(checker.Suggest(word)).Take(8).ToArray();
                            result.Add(new(start, length, word, "Spelling", suggestions, true));
                        }
                        finally { Marshal.ReleaseComObject(error); }
                    }
                }
                finally { Marshal.ReleaseComObject(errors); }
            }
            finally { Marshal.ReleaseComObject(checker); }
        }
        finally { Marshal.ReleaseComObject(factory); }
        if (language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) result.AddRange(Grammar(text));
        return result.OrderBy(issue => issue.Start).ThenBy(issue => issue.Spelling).ToArray();
    }

    internal static string MaskExcludedText(string text)
    {
        int quote = text.IndexOf(ComposeHtmlQuote.OriginalHeader, StringComparison.Ordinal);
        var chars = text.ToCharArray();
        if (quote >= 0) Array.Fill(chars, ' ', quote, chars.Length - quote);
        string mask = new(chars);
        // RichEdit.Text includes invisible field instructions ahead of visible link labels.
        // Blank them rather than deleting them so correction offsets remain editor offsets.
        foreach (Match match in Regex.Matches(mask, "\\bHYPERLINK[ \\t]+\"(?:\\\\.|[^\"\\\\])*\"", RegexOptions.IgnoreCase))
            Array.Fill(chars, ' ', match.Index, match.Length);
        mask = new(chars);
        foreach (Match match in Regex.Matches(mask, @"(?:https?://|mailto:|tel:|cid:)\S+|www\.\S+|[\w.!#$%&'*+/=?^`{|}~\-]+@[\w.\-]+", RegexOptions.IgnoreCase))
            Array.Fill(chars, ' ', match.Index, match.Length);
        // Treat underscore-containing words as identifiers, not natural-language prose.
        mask = new(chars);
        foreach (Match match in Regex.Matches(mask, @"\w+"))
            if (match.Value.Contains('_')) Array.Fill(chars, ' ', match.Index, match.Length);
        return new(chars);
    }

    internal static IReadOnlyList<ProofingIssue> Grammar(string text)
    {
        string masked = MaskExcludedText(text);
        var result = new List<ProofingIssue>();
        foreach (Match match in Regex.Matches(masked, @"\b(?<word>[\p{L}']+)[^\S\r\n]+\k<word>\b", RegexOptions.IgnoreCase))
            result.Add(new(match.Index, match.Length, text.Substring(match.Index, match.Length),
                "Repeated word", [match.Groups["word"].Value], false));
        foreach (Match match in Regex.Matches(masked, @"\b(?<subject>I|he|she|it|we|they|you) +(?<verb>am|is|are)\b", RegexOptions.IgnoreCase))
        {
            string subject = match.Groups["subject"].Value;
            string expected = subject.ToLowerInvariant() switch { "i" => "am", "he" or "she" or "it" => "is", _ => "are" };
            if (match.Groups["verb"].Value.Equals(expected, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new(match.Index, match.Length, match.Value, "Check subject–verb agreement", [$"{subject} {expected}"], false));
        }
        foreach (Match match in Regex.Matches(masked, @"(?<![\p{L}'’])i(?![\p{L}'’])"))
            result.Add(new(match.Index, 1, "i", "Capitalise I", ["I"], false));
        return result;
    }

    internal static void AddWord(string language, string word)
    {
        // The app-owned copy is durable and shared across languages (e.g. company names).
        // Keep publishing to Windows too, but do not depend on its provider to retain the word.
        preferences.AddWord(word);
        try { AddWindowsWord(language, word); }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException) { }
    }

    private static void AddWindowsWord(string language, string word)
    {
        var factory = Factory();
        try
        {
            var checker = factory.CreateSpellChecker(language);
            try { checker.Add(word); }
            finally { Marshal.ReleaseComObject(checker); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellCheckerFactory
    {
        IEnumString GetSupportedLanguages();
        [return: MarshalAs(UnmanagedType.Bool)] bool IsSupported([MarshalAs(UnmanagedType.LPWStr)] string language);
        ISpellChecker CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string language);
    }

    [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellChecker
    {
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetLanguageTag();
        IEnumSpellingError Check([MarshalAs(UnmanagedType.LPWStr)] string text);
        IEnumString Suggest([MarshalAs(UnmanagedType.LPWStr)] string word);
        void Add([MarshalAs(UnmanagedType.LPWStr)] string word);
    }

    [ComImport, Guid("803E3BD4-2828-4410-8290-418D1D73C762"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumSpellingError
    {
        [PreserveSig] int Next(out ISpellingError error);
    }

    [ComImport, Guid("B7C82D61-FBE8-4B47-9B27-6C0D2E0DE0A3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellingError
    {
        uint GetStartIndex();
        uint GetLength();
        int GetCorrectiveAction();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetReplacement();
    }
}
