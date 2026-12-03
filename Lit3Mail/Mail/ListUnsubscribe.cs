namespace Lit3Mail;

internal static class ListUnsubscribe
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectCallback = RemoteMailImages.ConnectPublicAsync
    });

    internal static async Task SendOneClickAsync(Uri target, CancellationToken token)
    {
        if (target.Scheme != "https" || !RemoteMailImages.IsWebImageUrl(target))
            throw new InvalidOperationException("Only public HTTPS unsubscribe URLs are supported.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, target) {
            Content = new FormUrlEncodedContent(new Dictionary<string,string> { ["List-Unsubscribe"] = "One-Click" }) };
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        // RFC 8058 prohibits redirecting the POST; do not resend it elsewhere.
        response.EnsureSuccessStatusCode();
    }
}
