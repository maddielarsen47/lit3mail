using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace Lit3Mail;

// Forward email links and EML files to the running app before opening its database.
internal sealed class MailtoActivation : IDisposable
{
    private static string PipeName => "Lit3Mail-mailto-" + WindowsIdentity.GetCurrent().User!.Value;
    private readonly CancellationTokenSource cancellation = new();
    private readonly NamedPipeServerStream pipe;

    private MailtoActivation(NamedPipeServerStream pipe, Action<string> receive)
    {
        this.pipe = pipe;
        _ = ListenAsync(receive);
    }

    public static MailtoActivation? Start(Action<string> receive, string? pipeName = null)
    {
        try
        {
            var pipe = new NamedPipeServerStream(pipeName ?? PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            return new(pipe, receive);
        }
        catch (IOException) { return null; }
    }

    public static async Task<bool> TryForwardAsync(string link, string? pipeName = null)
    {
        if (link.Length > 65536) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeout.Token);
            byte[] data = Encoding.UTF8.GetBytes(link);
            await client.WriteAsync(BitConverter.GetBytes(data.Length), timeout.Token);
            await client.WriteAsync(data, timeout.Token);
            await client.FlushAsync(timeout.Token);
            byte[] ack = new byte[1];
            await client.ReadExactlyAsync(ack, timeout.Token);
            return ack[0] == 1;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task ListenAsync(Action<string> receive)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(cancellation.Token);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                request.CancelAfter(TimeSpan.FromSeconds(5));
                byte[] size = new byte[4];
                await pipe.ReadExactlyAsync(size, request.Token);
                int length = BitConverter.ToInt32(size);
                if (length <= 0 || length > 262144) throw new IOException("Invalid email link size.");
                byte[] data = new byte[length];
                await pipe.ReadExactlyAsync(data, request.Token);
                string link = Encoding.UTF8.GetString(data);
                if (link.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                    MailtoRequest.Parse(link);
                else if (!Path.IsPathFullyQualified(link) ||
                    !string.Equals(Path.GetExtension(link), ".eml", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Invalid email file path.");
                receive(link);
                await pipe.WriteAsync(new byte[] { 1 }, request.Token);
                await pipe.FlushAsync(request.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or FormatException)
            {
                if (cancellation.IsCancellationRequested) break;
            }
            finally
            {
                try { if (pipe.IsConnected) pipe.Disconnect(); }
                catch (ObjectDisposedException) { }
                catch (IOException) { }
            }
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        pipe.Dispose();
    }
}
