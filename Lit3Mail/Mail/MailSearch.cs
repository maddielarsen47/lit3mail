using System.Globalization;
using System.Text;
using MailKit.Search;

namespace Lit3Mail;

internal static class MailSearch
{
    internal sealed record Term(string Field, string Value, bool Exact);
    internal sealed record DateFilter(DateTime? Start, DateTime? End, bool InclusiveEnd);
    internal sealed class Query
    {
        internal readonly List<Term> Terms = [];
        internal readonly List<DateFilter> Dates = [];
        internal bool Valid = true;
        internal bool IsEmpty => Terms.Count == 0 && Dates.Count == 0 && Valid;
        internal bool HasEmptyPhrase;
        internal bool HasExact => HasEmptyPhrase || Terms.Any(term => term.Exact);

        internal bool MatchesHeaders(MailSummary mail)
        {
            if (!Valid || Dates.Any(date => date.Start is { } start && mail.Date.Date < start ||
                date.End is { } end && (date.InclusiveEnd ? mail.Date.Date > end : mail.Date.Date >= end)))
                return false;
            return Terms.Where(term => term.Field != "").All(term => term.Field switch
            {
                "from" => Contains(mail.FromAddress, term.Value) ||
                    mail.Folder is not ("Sent" or "Drafts") && Contains(mail.CorrespondentName, term.Value),
                "to" => Contains(mail.ToAddresses, term.Value) ||
                    mail.Folder is "Sent" or "Drafts" && Contains(mail.CorrespondentName, term.Value),
                "subject" => Contains(mail.Subject, term.Value),
                _ => false
            });
        }

        internal string[] MissingBodyTerms(MailSummary mail) => MissingHeaderTerms(mail,
            Terms.Where(term => term.Field == "").Select(term => term.Value));

        internal SearchQuery ServerCriteria()
        {
            SearchQuery criteria = SearchQuery.All;
            foreach (var term in Terms)
                criteria = criteria.And(term.Field switch
                {
                    "from" => SearchQuery.FromContains(term.Value),
                    "to" => SearchQuery.ToContains(term.Value),
                    "subject" => SearchQuery.SubjectContains(term.Value),
                    _ => SearchQuery.MessageContains(term.Value)
                });
            // Only MatchesHeaders knows the displayed date (Date header with an INTERNALDATE fallback).
            return criteria;
        }
    }

    internal static Query Parse(string input) => Parse(input, null);

    private static Query Parse(string input, List<(int Start, int End, string Field)>? spans)
    {
        var query = new Query();
        for (int position = 0; position < input.Length;)
        {
            while (position < input.Length && char.IsWhiteSpace(input[position])) position++;
            if (position == input.Length) break;
            string field = "";
            // "subject:" is the longest prefix. Avoid scanning and lowercasing
            // the remaining query for every word before a later filter.
            int colon = input.IndexOf(':', position, Math.Min("subject:".Length, input.Length - position));
            if (colon >= position)
            {
                string candidate = input[position..colon].ToLowerInvariant();
                if (candidate is "from" or "to" or "subject" or "after" or "before" or "date")
                {
                    field = candidate;
                    position = colon + 1;
                }
            }
            int startOfValue = position;
            bool quoted = position < input.Length && input[position] == '"';
            var value = new StringBuilder();
            if (quoted)
            {
                position++;
                bool closed = false;
                while (position < input.Length)
                {
                    char character = input[position++];
                    if (character == '"') { closed = true; break; }
                    if (character == '\\' && position < input.Length && input[position] is ('"' or '\\'))
                        character = input[position++];
                    value.Append(character);
                }
                if (!closed) query.Valid = false;
            }
            else
                while (position < input.Length && !char.IsWhiteSpace(input[position])) value.Append(input[position++]);
            string text = value.ToString();
            if (field is not ("after" or "before" or "date"))
                spans?.Add((startOfValue, position, field));
            if (string.IsNullOrWhiteSpace(text))
            {
                if (field != "") query.Valid = false;
                else if (quoted && query.Valid) query.HasEmptyPhrase = true;
                continue;
            }
            if (field is "after" or "before" or "date")
            {
                var range = text.Split("..", StringSplitOptions.None);
                if (!DateTime.TryParseExact(range[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                    range.Length > 2 || field != "date" && range.Length != 1)
                { query.Valid = false; continue; }
                DateTime end = start;
                if (range.Length == 2 && (!DateTime.TryParseExact(range[1], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out end) || end < start))
                { query.Valid = false; continue; }
                query.Dates.Add(field switch
                {
                    "after" => new(start, null, false),
                    "before" => new(null, start, false),
                    _ => new(start, end, true)
                });
            }
            else query.Terms.Add(new(field, text, quoted));
        }
        return query;
    }

    internal static string RelatedSubject(string subject)
    {
        subject = subject.Trim();
        while (true)
        {
            if (subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase))
                subject = subject[3..].TrimStart();
            else if (subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase))
                subject = subject[4..].TrimStart();
            else
                return subject;
        }
    }

    internal static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static string ToggleExact(string input) => ToggleExact(input, 0, 0).Text;

    internal static (string Text, int Start, int Length) ToggleExact(string input, int start, int length)
    {
        var spans = new List<(int Start, int End, string Field)>();
        var query = Parse(input, spans);
        if (!query.Valid) return (input, start, length);
        if (!query.HasExact && query.Dates.Count == 0 && query.Terms.All(term => term.Field == ""))
        {
            // Plain text becomes one phrase, including spaces between words.
            string phrase = input.Trim();
            int leading = input.Length - input.TrimStart().Length;
            int Map(int index)
            {
                var prefix = phrase.AsSpan(0, Math.Clamp(index - leading, 0, phrase.Length));
                return 1 + prefix.Length + prefix.Count('\\') + prefix.Count('"');
            }
            int mapped = Map(start);
            return (Quote(phrase), mapped, Map(start + length) - mapped);
        }

        // Edit field values in place so date filters and untouched text keep their positions.
        var output = new StringBuilder();
        var positions = new int[input.Length + 1];
        int cursor = 0;
        void CopyTo(int end)
        {
            while (cursor < end)
            {
                output.Append(input[cursor]);
                positions[++cursor] = output.Length;
            }
        }
        foreach (var (first, end, field) in spans)
        {
            if (query.HasExact && input[first] != '"') continue;
            CopyTo(first);
            if (query.HasExact)
            {
                positions[++cursor] = output.Length;
                while (cursor < end - 1 && char.IsWhiteSpace(input[cursor]))
                    positions[++cursor] = output.Length;
                int valueStart = cursor;
                while (cursor < end - 1)
                {
                    if (field != "" && cursor > valueStart && char.IsWhiteSpace(input[cursor - 1]) &&
                        !char.IsWhiteSpace(input[cursor]))
                    {
                        output.Append(field).Append(':');
                        positions[cursor] = output.Length;
                    }
                    if (input[cursor] == '\\' && input[cursor + 1] is '"' or '\\')
                        positions[++cursor] = output.Length;
                    CopyTo(cursor + 1);
                }
                positions[++cursor] = output.Length;
            }
            else
            {
                output.Append('"');
                positions[cursor] = output.Length;
                while (cursor < end)
                {
                    if (input[cursor] is '"' or '\\') output.Append('\\');
                    CopyTo(cursor + 1);
                }
                output.Append('"');
            }
        }
        CopyTo(input.Length);
        return (output.ToString(), positions[start], positions[start + length] - positions[start]);
    }

    private static bool Contains(string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase);

    internal static string[] MissingHeaderTerms(MailSummary mail, IEnumerable<string> terms)
    {
        string? addresses = null;
        List<string>? missing = null;
        foreach (string term in terms)
        {
            if (Contains(mail.Subject, term) || Contains(mail.CorrespondentName, term) ||
                Contains(mail.FromAddress, term) || Contains(mail.ToAddresses, term) ||
                Contains(mail.CcAddresses, term) || Contains(mail.ReplyToAddress, term))
                continue;
            // Only phrases spanning addresses can require the combined list.
            if (term.Contains(';') && Contains(addresses ??= mail.CorrespondentAddresses, term))
                continue;
            (missing ??= []).Add(term);
        }
        return missing?.ToArray() ?? [];
    }

    internal static bool BodyMatches(string body, IEnumerable<string> terms) =>
        terms.All(term => body.Contains(term, StringComparison.OrdinalIgnoreCase));
}
