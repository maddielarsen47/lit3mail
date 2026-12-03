using MimeKit;

namespace Lit3Mail;

internal sealed record MailContact(string Address, string Name = "", string Company = "", string Source = "Email header (unverified)", long ObservedAt = 0)
{
    public override string ToString() => string.Join(" · ", new[] { Address, Name, Company }
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));

    public string Hint => ToString() + (Name.Length > 0 || Company.Length > 0 ? Environment.NewLine + Source : "");

    internal static IEnumerable<MailContact> Parse(string list)
    {
        // App recipient lists use semicolons; MIME headers use commas and may contain quoted names.
        if (InternetAddressList.TryParse(list, out var parsed))
            return parsed.Mailboxes.Select(address => new MailContact(address.Address, address.Name ?? ""));
        return list.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(part => InternetAddressList.TryParse(part, out var addresses)
                ? addresses.Mailboxes.Select(address => new MailContact(address.Address, address.Name ?? "")) : []);
    }

    internal static MailContact[] FromHeaders(InternetAddressList from, InternetAddressList to,
        InternetAddressList cc, InternetAddressList bcc, InternetAddressList replyTo, HeaderList? headers,
        DateTimeOffset? receivedAt = null)
    {
        string company = headers?["Organization"] ?? headers?["X-Organization"] ?? headers?["X-Company"] ?? "";
        return from.Mailboxes.Select(address => new MailContact(address.Address, address.Name ?? "", company.Trim()))
            .Concat(new[] { to, cc, bcc, replyTo }.SelectMany(list => list.Mailboxes)
                .Select(address => new MailContact(address.Address, address.Name ?? "")))
            .GroupBy(contact => contact.Address, StringComparer.OrdinalIgnoreCase)
            .Select(group => new MailContact(group.Key,
                group.FirstOrDefault(contact => contact.Name.Length > 0)?.Name ?? "",
                group.FirstOrDefault(contact => contact.Company.Length > 0)?.Company ?? "",
                ObservedAt: receivedAt is { } received ? Math.Min(received.UtcTicks, DateTimeOffset.UtcNow.UtcTicks) : 0)).ToArray();
    }
}
