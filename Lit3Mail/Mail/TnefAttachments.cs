using MimeKit;
using MimeKit.Tnef;

namespace Lit3Mail;

internal static class TnefAttachments
{
    public static async Task<IReadOnlyList<MailAttachmentInfo>> ResolveAsync(IMailbox? mailbox, Guid id,
        IReadOnlyList<MailAttachmentInfo> files, CancellationToken token)
    {
        if (!files.Any(file => file.IsTnef))
            return files;

        var result = new List<MailAttachmentInfo>();
        var cache = (mailbox as ServerMailbox)?.UnpackedParts;
        int remaining = ComposeAttachmentLimits.MaxTotalBytes;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.IsTnef)
            {
                try
                {
                    if (cache is not null && cache.TryGetValue((id, file.PartId), out var cached) && cached.Size <= remaining)
                    {
                        remaining -= cached.Size;
                        result.AddRange(cached.Files);
                        continue;
                    }
                    using var data = new ComposeAttachmentLimits.DecodeBuffer(remaining);
                    await file.CopyToAsync(mailbox, id, data, token).ConfigureAwait(false);
                    int size = (int)data.Length; // Extraction disposes the MIME content stream.
                    remaining -= size;
                    var unpacked = await Task.Run(() => Extract(data, file.PartId, token), token).ConfigureAwait(false);
                    // Keep small results, including empty Outlook wrappers, only for this mailbox session.
                    if (unpacked.Count <= 32 && unpacked.Sum(item => item.ExtractedBytes?.Length ?? 0) <= 256 * 1024)
                        cache?.TryAdd((id, file.PartId), (size, unpacked));
                    result.AddRange(unpacked);
                    continue;
                }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    // Keep the original downloadable if it cannot be fully unpacked.
                }
            }
            result.Add(file);
        }
        return result;
    }

    internal static List<MailAttachmentInfo> Extract(MemoryStream data, string partId, CancellationToken token)
    {
        // MimeKit's tolerant extraction can return zero files for invalid input.
        // Check the envelope before treating it as formatting only.
        using (var stream = new MemoryStream(data.GetBuffer(), 0, (int)data.Length, false))
        using (var reader = new TnefReader(stream, 0, TnefComplianceMode.Strict))
        {
            if (!reader.ReadNextAttribute())
                throw new InvalidDataException();
            do
            {
                token.ThrowIfCancellationRequested();
            } while (reader.ReadNextAttribute());
        }

        data.Position = 0;
        using var container = new TnefPart { Content = new MimeContent(data) };
        var files = new List<MailAttachmentInfo>();
        int remaining = ComposeAttachmentLimits.MaxTotalBytes;
        foreach (var entity in container.ExtractAttachments())
        {
            using var item = entity;
            token.ThrowIfCancellationRequested();
            string? name = item.ContentDisposition?.FileName ?? item.ContentType.Name;
            // ExtractAttachments can include the HTML body of a multipart/related message.
            // Keep named text files and parts explicitly marked as attachments.
            if (item is TextPart && !item.IsAttachment && string.IsNullOrWhiteSpace(name))
                continue;
            string mediaType = item.ContentType.MimeType;
            if (mediaType == "application/octet-stream" && name is not null)
                mediaType = MimeTypes.GetMimeType(name);
            if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                (item.ContentDisposition?.Disposition == ContentDisposition.Inline ||
                 !string.IsNullOrEmpty(item.ContentId) || item.ContentLocation is not null))
                continue;

            using var output = new ComposeAttachmentLimits.DecodeBuffer(remaining);
            if (item is MimePart { Content: { } content })
                content.DecodeTo(output, token);
            else if (item is MessagePart { Message: { } message })
            {
                message.WriteTo(output, token);
                name ??= "message.eml";
            }
            else
                throw new InvalidDataException();
            remaining -= (int)output.Length;
            files.Add(new(partId, name ?? "attachment", mediaType) { ExtractedBytes = output.ToArray() });
        }
        return files;
    }
}
