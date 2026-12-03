namespace Lit3Mail;

public partial class MailForm
{
    private (Guid Id, string Key)? tooltipContactAccount;
    private IReadOnlyDictionary<string, MailContact> tooltipContacts = new Dictionary<string, MailContact>(StringComparer.OrdinalIgnoreCase);

    private async Task LoadTooltipContactsAsync(MailAccount account, CancellationToken token)
    {
        if (database is null) return;
        string key = account.ConnectionKey();
        try
        {
            var contacts = await Task.Run(() => database.FindKnownContacts(account.Id, key, ""), token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed || SelectedFolder?.Account != account || account.ConnectionKey() != key) return;
            tooltipContactAccount = (account.Id, key);
            tooltipContacts = contacts.ToDictionary(contact => contact.Address, StringComparer.OrdinalIgnoreCase);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
    }

    private MailSummary WithTooltipContacts(MailSummary mail, MailAccount? account)
    {
        var known = account is not null && tooltipContactAccount == (account.Id, account.ConnectionKey())
            ? tooltipContacts : null;
        // Enrich presentation only: do not write older fallback names back into contacts.
        return mail with { Contacts = mail.TooltipContacts(known) };
    }
}
