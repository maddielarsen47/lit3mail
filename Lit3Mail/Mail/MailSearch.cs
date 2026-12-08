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
        internal bool HasExact => Terms.Any(term => term.Exact);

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
            // Widen server date bounds for timezone differences, then check displayed dates locally.
            foreach (var date in Dates)
            {
                if (date.Start is { } start && start > DateTime.MinValue.Date)
                    criteria = criteria.And(SearchQuery.DeliveredAfter(start.AddDays(-1)));
                if (date.End is { } end && end < DateTime.MaxValue.Date.AddDays(-2))
                    criteria = criteria.And(SearchQuery.DeliveredBefore(end.AddDays(date.InclusiveEnd ? 2 : 1)));
            }
            return criteria;
        }
    }

    internal static Query Parse(string input)
    {
        var query = new Query();
        for (int position = 0; position < input.Length;)
        {
            while (position < input.Length && char.IsWhiteSpace(input[position])) position++;
            if (position == input.Length) break;
            string field = "";
            int colon = input.IndexOf(':', position);
            if (colon >= position)
            {
                string candidate = input[position..colon].ToLowerInvariant();
                if (candidate is "from" or "to" or "subject" or "after" or "before" or "date")
                {
                    field = candidate;
                    position = colon + 1;
                }
            }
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
            if (string.IsNullOrWhiteSpace(text))
            {
                if (field != "") query.Valid = false;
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

    internal static string ToggleExact(string input)
    {
        var query = Parse(input);
        if (!query.Valid) return input;
        if (query.Dates.Count == 0 && query.Terms.All(term => term.Field == ""))
            return query.HasExact ? string.Join(" ", query.Terms.Select(term => term.Value)) : Quote(input.Trim());
        bool remove = query.HasExact;
        var parts = new List<string>();
        foreach (var term in query.Terms)
        {
            string prefix = term.Field == "" ? "" : term.Field + ":";
            if (remove)
                parts.AddRange(term.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(word => prefix + word));
            else parts.Add(prefix + Quote(term.Value));
        }
        foreach (var date in query.Dates)
        {
            if (date.Start is { } start && date.End is { } end)
                parts.Add($"date:{start:yyyy-MM-dd}..{end:yyyy-MM-dd}");
            else if (date.Start is { } since) parts.Add($"after:{since:yyyy-MM-dd}");
            else if (date.End is { } before) parts.Add($"before:{before:yyyy-MM-dd}");
        }
        return string.Join(" ", parts);
    }

    private static bool Contains(string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase);

    internal static string[] MissingHeaderTerms(MailSummary mail, IEnumerable<string> terms) => terms
        .Where(term => !new[] { mail.Subject, mail.CorrespondentName, mail.CorrespondentAddresses,
            mail.FromAddress, mail.ToAddresses, mail.CcAddresses, mail.ReplyToAddress }
            .Any(value => value.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();

    internal static bool BodyMatches(string body, IEnumerable<string> terms) =>
        terms.All(term => body.Contains(term, StringComparison.OrdinalIgnoreCase));
}
