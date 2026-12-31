using System.Reflection;
using Lit3Mail;
using MailKit.Net.Imap;

internal static partial class Program
{
    private static async Task CheckFlagRetries()
    {
        int attempts = 0;
        await ServerMailbox.RetryFlagUpdateAsync(() => ++attempts < 3
            ? Task.FromException(new IOException("Disconnected")) : Task.CompletedTask, CancellationToken.None);
        Check(attempts == 3, "Flag updates recover after two temporary connection failures");
        const string systemError = "System Error (Failure)";
        attempts = 0;
        await ServerMailbox.RetryFlagUpdateAsync(() => ++attempts == 1
            ? Task.FromException(new ImapCommandException(ImapCommandResponse.No, systemError, "STORE failed"))
            : Task.CompletedTask, CancellationToken.None);
        Check(attempts == 2, "Flag updates recover from Gmail's intermittent STORE system error");
        attempts = 0;
        try
        {
            await ServerMailbox.RetryFlagUpdateAsync(() => { attempts++; throw new TimeoutException(); }, CancellationToken.None);
            throw new Exception("Expected timeout");
        }
        catch (TimeoutException) { Check(attempts == 3, "Persistent connection failure stops after three attempts"); }
        foreach (Exception error in new Exception[] { new InvalidOperationException("Permission denied"),
            new ImapCommandException(ImapCommandResponse.No, "Permission denied", "STORE failed"),
            new ImapCommandException(ImapCommandResponse.Bad, systemError, "STORE failed"),
            new MailKit.Security.AuthenticationException("Sign-in rejected") })
        {
            attempts = 0;
            try
            {
                await ServerMailbox.RetryFlagUpdateAsync(() => { attempts++; return Task.FromException(error); }, CancellationToken.None);
                throw new Exception("Expected permanent failure");
            }
            catch (Exception actual) when (ReferenceEquals(actual, error))
            { Check(attempts == 1, "Permanent flag failure is reported without retrying"); }
        }
        using var cancellation = new CancellationTokenSource();
        attempts = 0;
        var retry = ServerMailbox.RetryFlagUpdateAsync(() => { attempts++; throw new IOException(); }, cancellation.Token);
        cancellation.Cancel();
        try { await retry; throw new Exception("Expected cancellation"); }
        catch (OperationCanceledException) { Check(attempts == 1, "Shutdown cancellation interrupts retry delay"); }

        var mail = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, "Project update", "", DateTime.Now,
            "sender@example.test", "me@example.test", "", "");
        var format = typeof(MailForm).GetMethod("MessageFlagFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
        string message = (string)format.Invoke(null, [new InvalidOperationException("Permission denied"), mail,
            "me@example.test", "Inbox", true, false])!;
        Check(message.Contains("Subject: Project update") && message.Contains("Account: me@example.test") &&
            message.Contains("Folder: Inbox") && message.Contains("mark the message as unread"),
            "Flag failures identify the affected subject, account, folder and action");
        message = (string)format.Invoke(null, [new IOException(), mail with { Subject = "" },
            "me@example.test", "Inbox", false, true])!;
        Check(message.Contains("Subject: (No subject)") && message.Contains("star the message"),
            "Flag failures identify subjectless messages and star updates");
    }
}
