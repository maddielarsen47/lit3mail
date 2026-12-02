namespace Lit3Mail;

internal sealed record MailtoRequest(string To, string Cc, string Bcc, string Subject, string Body)
{
    public static MailtoRequest Parse(string value)
    {
        if (value.Length > 65536 || !value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("The email link is invalid or too long.");
        string target = value[7..].Split('#')[0];
        int question = target.IndexOf('?');
        string to = Decode(question < 0 ? target : target[..question]);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (question >= 0)
            foreach (string pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                if (equals < 0) continue;
                string name = Decode(pair[..equals]);
                string text = Decode(pair[(equals + 1)..]);
                if (name.Equals("to", StringComparison.OrdinalIgnoreCase))
                    to = Join(to, text);
                else if (name.Equals("cc", StringComparison.OrdinalIgnoreCase) || name.Equals("bcc", StringComparison.OrdinalIgnoreCase))
                    fields[name] = Join(fields.GetValueOrDefault(name, ""), text);
                else if (name.Equals("subject", StringComparison.OrdinalIgnoreCase) || name.Equals("body", StringComparison.OrdinalIgnoreCase))
                    fields[name] = text;
            }
        string cc = fields.GetValueOrDefault("cc", ""), bcc = fields.GetValueOrDefault("bcc", ""), subject = fields.GetValueOrDefault("subject", "");
        if (new[] { to, cc, bcc, subject }.Any(text => text.Contains('\r') || text.Contains('\n') || text.Contains('\0')))
            throw new FormatException("Email link headers cannot contain line breaks.");
        return new(to, cc, bcc, subject, fields.GetValueOrDefault("body", "").Replace("\0", ""));
    }

    private static string Join(string first, string second) => string.IsNullOrEmpty(first) ? second : $"{first}; {second}";
    private static string Decode(string value) => Uri.UnescapeDataString(value);
}
