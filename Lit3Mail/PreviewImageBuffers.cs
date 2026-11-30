using System.Security.Cryptography;

namespace Lit3Mail;

// Share identical downloaded image bytes without keeping closed previews alive.
internal static class PreviewImageBuffers
{
    private const int MaxEntries = 256;
    private static readonly Dictionary<string, WeakReference<byte[]>> Buffers = new();
    private static readonly Queue<string> Order = new();

    internal static byte[] Share(byte[] bytes)
    {
        string key = Convert.ToHexString(SHA256.HashData(bytes));
        lock (Buffers)
        {
            if (Buffers.TryGetValue(key, out var weak) && weak.TryGetTarget(out var existing) &&
                bytes.AsSpan().SequenceEqual(existing))
                return existing;
            if (!Buffers.ContainsKey(key))
                Order.Enqueue(key);
            Buffers[key] = new(bytes);
            while (Order.Count > MaxEntries)
                Buffers.Remove(Order.Dequeue());
        }
        return bytes;
    }
}
