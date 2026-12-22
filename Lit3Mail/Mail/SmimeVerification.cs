using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailKit;
using MimeKit;
using MimeKit.Cryptography;
using X509KeyUsageFlags = System.Security.Cryptography.X509Certificates.X509KeyUsageFlags;

namespace Lit3Mail;

internal enum SignatureState { Verified, TrustUnconfirmed, Unverified, Invalid, Revoked }

internal sealed record SignatureResult(SignatureState State, string Details, MailContent? Encapsulated = null)
{
    internal static SignatureResult Unknown(string reason) => new(SignatureState.Unverified, reason);
}

internal static class SmimeVerification
{
    internal const int MaxBytes = 25 * 1024 * 1024;

    internal static bool HasSignature(IMessageSummary summary) =>
        HasSignature(summary.Body) ||
        (ContentType.TryParse(summary.Headers?[HeaderId.ContentType], out var header) && IsSigned(header, null, null));

    private static bool HasSignature(BodyPart? part)
    {
        if (part is null) return false;
        var group = part as BodyPartMultipart;
        var second = group?.BodyParts.Count == 2 ? group.BodyParts[1] as BodyPartBasic : null;
        return IsSigned(part.ContentType, second?.ContentType, second?.FileName) ||
            group is not null && group.BodyParts.Any(child => child switch
            {
                BodyPartMultipart nested => nested.ContentDisposition?.IsAttachment != true && HasSignature(nested),
                BodyPartBasic leaf => !leaf.IsAttachment && HasSignature(leaf),
                _ => false
            });
    }

    internal static MimeEntity? FindSignedBody(MimeEntity? part)
    {
        if (part is null) return null;
        var group = part as Multipart;
        var second = group?.Count == 2 ? group[1] : null;
        if (IsSigned(part.ContentType, second?.ContentType, second?.ContentDisposition?.FileName))
            return part;
        // Do not attribute a forwarded message or attached document's signature to the sender.
        if (group is not null)
            foreach (var child in group)
                if (!child.IsAttachment && FindSignedBody(child) is { } signed)
                    return signed;
        return null;
    }

    private static bool IsSigned(ContentType type, ContentType? secondPart, string? name)
    {
        if (type.IsMimeType("multipart", "signed"))
            return MailAttachmentInfo.IsSignaturePart(null, type.Parameters["protocol"] ?? "") ||
                secondPart is not null && MailAttachmentInfo.IsSignaturePart(name ?? secondPart.Name, secondPart.MimeType);
        return (type.IsMimeType("application", "pkcs7-mime") || type.IsMimeType("application", "x-pkcs7-mime")) &&
            string.Equals(type.Parameters["smime-type"], "signed-data", StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<SignatureResult> CheckAsync(Stream input, string from, MailContent preview, CancellationToken token)
    {
        if (input.Length > MaxBytes)
            return SignatureResult.Unknown("The original message exceeds the 25 MiB automatic verification limit.");
        using var message = await MimeMessage.LoadAsync(input, token);
        using var context = new VerificationContext { CheckCertificateRevocation = false };
        DigitalSignatureCollection signatures;
        MailContent? enclosed = null;
        var signedPart = FindSignedBody(message.Body);
        bool nested = signedPart != message.Body;
        if (signedPart is MultipartSigned signed && signed.Count == 2)
        {
            signatures = await signed.VerifyAsync(context, token);
            using var body = new MimeMessage { Body = signed[0] };
            var original = await ServerMailbox.ReadMessageContentAsync(body, token);
            if (!nested && !SamePreview(preview, original))
                return SignatureResult.Unknown("The displayed preview could not be matched to the signed content.");
        }
        else if (signedPart is ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.SignedData } opaque)
        {
            signatures = opaque.Verify(context, out var entity, token);
            using var body = new MimeMessage { Body = entity };
            if (!nested)
                enclosed = await ServerMailbox.ReadMessageContentAsync(body, token);
        }
        else
            return SignatureResult.Unknown("The S/MIME signature is incomplete or unsupported.");

        if (signatures.Count == 0)
            return SignatureResult.Unknown("No signer was found in the signature.") with { Encapsulated = enclosed };
        string? sender = message.Headers.Count(h => h.Id == HeaderId.From) == 1 &&
            message.From.Count == 1 && message.From[0] is MailboxAddress author &&
            MailboxAddress.TryParse(from, out var shown) && author.Address.Equals(shown.Address, StringComparison.OrdinalIgnoreCase)
            ? author.Address : null;
        var results = new List<SignatureResult>();
        foreach (var signature in signatures)
        {
            token.ThrowIfCancellationRequested();
            results.Add(CheckSigner(signature, sender, context));
        }
        var state = results.Max(r => r.State);
        string details = string.Join("\r\n\r\n", results.Select(r => r.Details));
        if (nested)
        {
            if (state is SignatureState.Verified or SignatureState.TrustUnconfirmed) state = SignatureState.Unverified;
            details = "Only part of this email is signed. The following details apply to the signed part only.\r\n\r\n" + details;
        }
        return new(state, details, enclosed);
    }

    private static bool SamePreview(MailContent shown, MailContent original)
    {
        if (shown.PreviewTooLarge || (shown.Html ?? "") != (original.Html ?? "") || shown.Body != original.Body)
            return false;
        return (shown.InlineImages ?? []).All(image => (original.InlineImages ?? []).Any(other =>
            other.ContentId == image.ContentId && other.MediaType == image.MediaType &&
            other.Bytes.AsSpan().SequenceEqual(image.Bytes)));
    }

    private sealed class VerificationContext : TemporarySecureMimeContext
    {
        // Certificates supplied by the sender can help build the chain, never establish trust.
        public void AddIntermediates(X509Chain chain)
        {
            foreach (var item in GetIntermediateCertificates().EnumerateMatches(null))
                chain.ChainPolicy.ExtraStore.Add(X509CertificateLoader.LoadCertificate(item.GetEncoded()));
        }
    }

    private static string CertificateDetails(SecureMimeDigitalCertificate signer, X509Certificate2 certificate) =>
        $"Signer: {signer.Email ?? signer.Name ?? "(unknown)"}\r\nIssuer: {certificate.Issuer}\r\n" +
        $"Valid from: {certificate.NotBefore:g}\r\nExpires: {certificate.NotAfter:g}\r\n" +
        $"SHA-256 fingerprint: {certificate.GetCertHashString(HashAlgorithmName.SHA256)}";

    private static SignatureResult CheckSigner(IDigitalSignature signature, string? sender, VerificationContext context)
    {
        if (signature.SignerCertificate is not SecureMimeDigitalCertificate signer)
            return SignatureResult.Unknown("The signer's certificate was not included.");
        using var certificate = X509CertificateLoader.LoadCertificate(signer.Certificate.GetEncoded());
        string details = CertificateDetails(signer, certificate);
        try
        {
            if (!signature.Verify(verifySignatureOnly: true))
                return new(SignatureState.Invalid, "The signature does not match the message body.\r\n\r\n" + details);
        }
        catch (DigitalSignatureVerifyException error)
        {
            if (error.InnerException is Org.BouncyCastle.Cms.CmsException)
                return new(SignatureState.Invalid, "The signed content has changed.\r\n\r\n" + details);
            return SignatureResult.Unknown("The signature could not be checked.\r\n\r\n" + details);
        }

        if (sender is null || !string.Equals(sender, signer.Email, StringComparison.OrdinalIgnoreCase))
            return SignatureResult.Unknown("The certificate could not be matched to the From address.\r\n\r\n" + details);
        if (signature.DigestAlgorithm is not (DigestAlgorithm.Sha256 or DigestAlgorithm.Sha384 or DigestAlgorithm.Sha512))
            return SignatureResult.Unknown("The signature uses a legacy or unsupported digest.\r\n\r\n" + details);
        if (certificate.Extensions.OfType<X509KeyUsageExtension>().Any(usage =>
            (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) == 0))
            return SignatureResult.Unknown("The certificate is not intended for signing.\r\n\r\n" + details);

        using var chain = new X509Chain();
        // Never contact URLs supplied by a sender when the reader opens a message.
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.4")); // Email protection
        bool trusted;
        try
        {
            context.AddIntermediates(chain);
            trusted = chain.Build(certificate);
        }
        finally
        {
            foreach (var extra in chain.ChainPolicy.ExtraStore) extra.Dispose();
        }
        if (!trusted)
        {
            var flags = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, status) => all | status.Status);
            if (flags.HasFlag(X509ChainStatusFlags.Revoked))
                return new(SignatureState.Revoked, "Windows reports that a certificate in the signing chain was revoked.\r\n\r\n" + details);
            const X509ChainStatusFlags unknownTrust = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain |
                X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.RevocationStatusUnknown;
            string reasons = string.Join("\r\n", chain.ChainStatus.Select(status => status.StatusInformation.Trim()).Distinct());
            if ((flags & ~unknownTrust) != 0 || flags == X509ChainStatusFlags.NoError)
                return SignatureResult.Unknown($"Windows could not validate the signing certificate.\r\n{reasons}\r\n\r\n{details}");
            return new(SignatureState.TrustUnconfirmed,
                $"The signature matches the message and the certificate matches the From address. Windows could not confirm certificate trust using local data.\r\n{reasons}\r\n\r\n{details}");
        }
        return new(SignatureState.Verified, "The signed body matches, the certificate matches the From address, and Windows trusts the certificate. Revocation was checked using local data.\r\n\r\n" + details);
    }
}

internal sealed partial class ServerMailbox
{
    // Keep just the most recent small original per connection. Always recheck the displayed preview.
    private sealed record SignedOriginal(Guid Id, byte[] Bytes);
    private volatile SignedOriginal? lastSignedOriginal;

    internal async Task<SignatureResult> CheckSignatureAsync(MailSummary mail, MailContent preview, CancellationToken token)
    {
        if (lastSignedOriginal is { } cached && cached.Id == mail.Id)
        {
            using var input = new MemoryStream(cached.Bytes, writable: false);
            return await SmimeVerification.CheckAsync(input, mail.FromAddress, preview, token);
        }
        using var client = CreateImapClient();
        var (folder, uid) = await OpenMessageFolderAsync(client, mail.Id, FolderAccess.ReadOnly, token);
        using var original = await folder.GetStreamAsync(uid, 0, SmimeVerification.MaxBytes + 1, token);
        if (original.Length <= MaxPreviewTextBytes)
        {
            var bytes = new byte[checked((int)original.Length)];
            await original.ReadExactlyAsync(bytes, token);
            lastSignedOriginal = new(mail.Id, bytes);
            original.Position = 0;
        }
        return await SmimeVerification.CheckAsync(original, mail.FromAddress, preview, token);
    }
}
