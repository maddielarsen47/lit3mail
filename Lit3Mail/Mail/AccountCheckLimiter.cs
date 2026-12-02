namespace Lit3Mail;

internal sealed class AccountCheckLimiter(int concurrency)
{
    private readonly SemaphoreSlim gate = new(concurrency, concurrency);

    public async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { return await action(); }
        finally { gate.Release(); }
    }

    public async Task RunAsync(Func<Task> action, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { await action(); }
        finally { gate.Release(); }
    }
}
