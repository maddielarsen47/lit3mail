using System.Diagnostics;

namespace Lit3Mail;

public partial class MailForm
{
    private bool backgroundShutdown;
    private bool shutdownReady;
    private Task backgroundShutdownCompletion = Task.CompletedTask;
    private bool stagingUpdate;
    private Task responseFlagCompletion = Task.CompletedTask;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ShutdownCancellationGrace = TimeSpan.FromSeconds(10);

    private bool HasPendingShutdownWork => composeAutoSaveTask is { IsCompleted: false } || composeSession.OperationPending || sendingSessions.Count > 0 || updatingMessageFolders ||
        !messageFolderChange.IsCompleted || !exportCompletion.IsCompleted || flagUpdates.Count > 0 ||
        !responseFlagCompletion.IsCompleted || stagingUpdate;

    private async Task FinishBackgroundShutdownAsync()
    {
        backgroundShutdown = true;
        // Leave the original close message before entering COM cleanup or closing again.
        await Task.Yield();
        // Keep the form and message loop alive for existing async continuations, but remove all windows.
        Hide();
        ShowInTaskbar = false;
        composeWindow?.Hide();
        ClosePreviewWindows();
        var runningTimers = components.Components.OfType<System.Windows.Forms.Timer>()
            .Where(timer => timer.Enabled).ToArray();
        foreach (var timer in runningTimers)
            timer.Stop();
        folderLoad?.Cancel();
        previewLoad?.Cancel();
        wakeRefresh?.Cancel();
        activeCacheCancellation?.Cancel();
        cacheQueue.Clear();

        var elapsed = Stopwatch.StartNew();
        while (!IsDisposed && HasPendingShutdownWork && elapsed.Elapsed < ShutdownTimeout)
            await Task.Delay(100);
        if (IsDisposed)
            return;

        if (HasPendingShutdownWork)
        {
            // Give cancellation handlers a bounded opportunity to preserve drafts and clean up exports.
            mailboxLifetime.Cancel();
            elapsed.Restart();
            while (!IsDisposed && HasPendingShutdownWork && elapsed.Elapsed < ShutdownCancellationGrace)
                await Task.Delay(100);
        }
        if (IsDisposed)
            return;

        if (failedSends.Count > 0)
        {
            backgroundShutdown = false;
            ShowInTaskbar = true;
            Show();
            foreach (var timer in runningTimers)
                timer.Start();
            ReopenFailedCompose();
            return;
        }
        await AccessibilityShutdown.DisconnectAsync();
        if (IsDisposed)
            return;
        shutdownReady = true;
        Close();
        // An updater launch can still fail or be declined after the drain has finished.
        if (!IsDisposed)
        {
            AccessibilityShutdown.Restore();
            backgroundShutdown = false;
            shutdownReady = false;
            ShowInTaskbar = true;
            Show();
            foreach (var timer in runningTimers)
                timer.Start();
        }
    }
}
