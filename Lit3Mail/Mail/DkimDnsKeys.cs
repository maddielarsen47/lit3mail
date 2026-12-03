using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;

namespace Lit3Mail;

// Uses the user's Windows DNS resolver, including its cache and configured servers.
internal sealed class DkimDnsKeys : DkimPublicKeyLocatorBase
{
    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery_W(string name, ushort type, uint options, nint extra, out nint records, nint reserved);
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsRecordListFree(nint records, int freeType);
    [StructLayout(LayoutKind.Sequential)]
    private struct Record
    {
        public nint Next, Name;
        public ushort Type, Length;
        public uint Flags, Ttl, Reserved;
    }
    private static readonly SemaphoreSlim Queries = new(2);

    public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!methods.Split(':').Contains("dns/txt", StringComparer.OrdinalIgnoreCase) ||
            !Regex.IsMatch(domain, @"\A[a-zA-Z0-9.-]{1,253}\z") || !Regex.IsMatch(selector, @"\A[a-zA-Z0-9_.-]{1,100}\z"))
            throw new FormatException("Unsupported DKIM key location.");
        int result = DnsQuery_W(selector + "._domainkey." + domain + ".", 16, 0, 0, out var records, 0);
        try
        {
            if (result != 0) throw new IOException("The DKIM signing key could not be retrieved from DNS.");
            var keys = new List<string>();
            for (nint cursor = records; cursor != 0;)
            {
                var record = Marshal.PtrToStructure<Record>(cursor);
                if (record.Type == 16)
                {
                    nint data = cursor + Marshal.SizeOf<Record>();
                    int count = Marshal.ReadInt32(data);
                    if (count is < 1 or > 1024) throw new FormatException("Invalid DNS TXT data.");
                    var text = new StringBuilder();
                    for (int index = 0; index < count; index++)
                        text.Append(Marshal.PtrToStringUni(Marshal.ReadIntPtr(data + IntPtr.Size + index * IntPtr.Size)));
                    if (text.Length > 65536) throw new FormatException("DKIM key is too large.");
                    keys.Add(text.ToString());
                }
                cursor = record.Next;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (keys.Count != 1) throw new FormatException("The DKIM key is missing or ambiguous.");
            return GetPublicKey(keys[0]);
        }
        finally { if (records != 0) DnsRecordListFree(records, 1); }
    }

    public override async Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector, CancellationToken cancellationToken = default)
    {
        await Queries.WaitAsync(cancellationToken);
        var work = Task.Run(() =>
        {
            try { return LocatePublicKey(methods, domain, selector, cancellationToken); }
            finally { Queries.Release(); }
        });
        return await work.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    }
}
