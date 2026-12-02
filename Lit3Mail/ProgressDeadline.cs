namespace Lit3Mail;

internal sealed class ProgressDeadline : IDisposable
{
    private readonly TimeSpan? idleTimeout;
    public CancellationTokenSource Cancellation { get; }

    public ProgressDeadline(CancellationToken lifetime, TimeSpan? idleTimeout)
    {
        this.idleTimeout = idleTimeout;
        Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        ReportProgress();
    }

    public void ReportProgress()
    {
        if (idleTimeout is { } timeout && !Cancellation.IsCancellationRequested)
            Cancellation.CancelAfter(timeout);
    }

    public void Dispose() => Cancellation.Dispose();
}
