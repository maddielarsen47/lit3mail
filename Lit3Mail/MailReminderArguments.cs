using System;

namespace Lit3Mail;

internal static class MailReminderArguments
{
    public static string Create(Guid? accountId, Guid? messageId, bool markAsRead = false, string folder = "Inbox")
    {
        string arguments = accountId is { } account ? $"action=open;account={account:D}" : "action=open";
        if (accountId is not null && messageId is { } message)
            arguments += $";message={message:D}";
        if (accountId is not null)
            arguments += $";folder={Uri.EscapeDataString(folder)}";
        return markAsRead ? arguments.Replace("action=open", "action=markRead") : arguments;
    }

    public static string ParseFolder(string arguments)
    {
        foreach (string pair in arguments.Split(new[] { ';', '&' }, StringSplitOptions.RemoveEmptyEntries))
            if (pair.StartsWith("folder=", StringComparison.Ordinal))
                return Uri.UnescapeDataString(pair[7..]);
        return "Inbox";
    }

    public static bool IsMarkAsRead(string arguments) => arguments
        .Split(new[] { ';', '&' }, StringSplitOptions.RemoveEmptyEntries).Contains("action=markRead");

    public static (Guid? AccountId, Guid? MessageId) Parse(string arguments)
    {
        Guid? account = null;
        Guid? message = null;
        // Accept the old query-string format too, for reminders already in Windows notification history.
        foreach (string pair in arguments.Split(new[] { ';', '&' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator < 0 || !Guid.TryParse(pair[(separator + 1)..], out var id))
                continue;
            if (pair[..separator] == "account")
                account = id;
            else if (pair[..separator] == "message")
                message = id;
        }
        return (account, message);
    }
}
