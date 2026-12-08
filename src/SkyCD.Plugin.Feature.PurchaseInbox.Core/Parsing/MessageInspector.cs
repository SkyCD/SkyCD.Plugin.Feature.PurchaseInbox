using System.Security.Cryptography;
using System.Text;
using AngleSharp.Html.Parser;
using MimeKit;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

public sealed class MessageInspector(IPdfInspector? pdfInspector = null)
{
    private readonly IPdfInspector pdf = pdfInspector ?? new PdfInspector();
    private readonly PurchaseClassifier classifier = new();
    private readonly LinkClassifier links = new();
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));

    public async Task<PurchaseFinding> InspectAsync(byte[] mime, MessageHeader header, Provenance provenance,
        ScanOptions options, IProtectedFindingSink? sink, bool preview, CancellationToken cancellationToken)
    {
        options.Validate();
        if (mime.Length > options.MaxMessageBytes || header.Subject.Length + header.Sender.Length > options.MaxHeaderCharacters)
            throw new InspectionLimitException();
        var headerEnd = mime.AsSpan().IndexOf("\r\n\r\n"u8);
        if (headerEnd < 0) headerEnd = mime.AsSpan().IndexOf("\n\n"u8);
        if (headerEnd < 0 || headerEnd > options.MaxHeaderCharacters) throw new InspectionLimitException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.InspectionTimeout);
        var ct = timeout.Token;
        using var input = new MemoryStream(mime, false);
        var parserOptions = ParserOptions.Default.Clone();
        parserOptions.MaxMimeDepth = 32;
        using var message = await MimeMessage.LoadAsync(parserOptions, input, ct);
        // Prefer one alternative. HTML is still parsed for links, never rendered or loaded.
        var plain = message.TextBody;
        var html = message.HtmlBody;
        if (plain?.Length > options.MaxTextCharacters || html?.Length > options.MaxTextCharacters) throw new InspectionLimitException();
        string text;
        if (plain != null) text = plain;
        else if (html != null)
        {
            using var document = new HtmlParser().ParseDocument(html);
            foreach (var active in document.QuerySelectorAll("script,style,template")) active.Remove();
            text = document.Body?.TextContent ?? "";
        }
        else text = "";
        var classification = classifier.Classify(header.Subject + "\n" + text);
        var bodyStart = mime.AsSpan().IndexOf("\r\n\r\n"u8);
        var bodyHash = Convert.ToHexString(SHA256.HashData(mime.AsSpan(bodyStart >= 0 ? bodyStart + 4 : 0)));
        var fingerprint = !string.IsNullOrWhiteSpace(message.MessageId) && message.MessageId.Contains('@')
            ? Hash("message-id:" + message.MessageId.Trim())
            : Hash("content:" + message.From + "\n" + message.Date.ToString("O") + "\n" + message.Subject + "\n" + bodyHash);
        provenance = provenance with
        {
            Fingerprint = fingerprint,
            SenderDomain = Sources.SenderDomains.FromMailbox(message.From.Mailboxes.FirstOrDefault()?.Address)
        };
        var scope = Hash(provenance.CatalogId + "\0" + provenance.AccountId);
        var id = Hash(scope + "\0" + fingerprint);
        var docs = new List<DocumentFinding>();
        var codes = new List<CodeFinding>();
        var detectedCodes = new HashSet<string>(StringComparer.Ordinal);
        var pendingCodes = new List<(int Index, string Value)>();
        var pendingPdfs = new List<(int Index, string Hash, byte[] Bytes)>();
        void CollectCodes(string source, bool purchase, string? product)
        {
            if (!options.CollectCodes) return;
            foreach (var value in CodeDetector.Detect(source, purchase).Take(32))
            {
                if (!detectedCodes.Add(value)) continue;
                if (!preview && sink != null) pendingCodes.Add((codes.Count, value));
                codes.Add(new(CodeDetector.Mask(value), null, product));
            }
        }
        CollectCodes(text, classification.Disposition != Disposition.Skip, classification.Product);
        var parts = message.BodyParts.Take(257).ToArray();
        if (parts.Length > 256) throw new InspectionLimitException();
        var candidates = parts.OfType<MimePart>().Where(p =>
            p.ContentType.IsMimeType("application", "pdf") || (p.FileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ?? false)
            || p.IsAttachment && p.ContentType.IsMimeType("text", "plain")).ToArray();
        if (candidates.Length > options.MaxAttachments) throw new InspectionLimitException();
        // Every PDF candidate is inspected, even when subject/filename/email score are weak.
        foreach (var part in candidates)
        {
            ct.ThrowIfCancellationRequested();
            using var decoded = new LimitedMemoryStream(options.MaxAttachmentBytes);
            try { if (part.Content != null) await part.Content.DecodeToAsync(decoded, ct); }
            catch (InspectionLimitException)
            {
                docs.Add(new(Hash(id + "\0oversized:" + docs.Count), new(DocumentType.Unknown, Disposition.Review, 0,
                    null, null, null, null, null, null, ["attachment-size-limit"]), null));
                continue;
            }
            var bytes = decoded.ToArray();
            var hash = Hash(bytes);
            var isText = part.ContentType.IsMimeType("text", "plain") && !(part.FileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ?? false);
            var inspection = isText
                ? bytes.Length <= options.MaxTextCharacters ? new PdfInspection(true, Encoding.UTF8.GetString(bytes), null) : new PdfInspection(false, "", "text-size-limit")
                : await pdf.InspectAsync(bytes, options, ct);
            var result = inspection.Parsed ? classifier.Classify(inspection.Text, true)
                : new Classification(DocumentType.Unknown, Disposition.Review, 0, null, null, null, null, null, null, [inspection.ReviewReason!]);
            CollectCodes(inspection.Text, result.Disposition != Disposition.Skip, result.Product);
            if (!isText && !preview && sink != null && result.Disposition != Disposition.Skip)
                pendingPdfs.Add((docs.Count, hash, bytes));
            docs.Add(new(hash, result, null));
        }
        var identities = docs.Select(d => d.Classification).Prepend(classification)
            .Where(c => c.Disposition != Disposition.Skip && c.Seller != null && c.OrderNumber != null)
            .Select(c => c.Seller!.ToUpperInvariant() + "\0" + c.OrderNumber!.ToUpperInvariant()).Distinct().ToArray();
        // Never merge by sender/payment-provider domain alone or guess among multiple orders.
        var purchaseId = identities.Length == 1 ? Hash(scope + "\0order:" + identities[0]) : id;
        if (identities.Length > 1)
            classification = classification with { Disposition = Disposition.Review, Evidence = [.. classification.Evidence, "multiple-order-associations"] };
        var classifiedLinks = links.Classify(text, html, classification.Disposition != Disposition.Skip);
        // Storage failures must not become permanent inspection-limit outcomes.
        ct.ThrowIfCancellationRequested();
        try
        {
            foreach (var pending in pendingCodes)
            {
                var reference = await sink!.StoreCodeAsync(Hash(scope + "\0code:" + pending.Value),
                    pending.Value.AsMemory(), cancellationToken);
                codes[pending.Index] = codes[pending.Index] with { ProtectedReference = reference };
            }
            foreach (var pending in pendingPdfs)
            {
                var reference = await sink!.StorePdfAsync(Hash(scope + "\0pdf:" + pending.Hash),
                    pending.Bytes, cancellationToken);
                docs[pending.Index] = docs[pending.Index] with { ArtifactReference = reference };
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new ProtectedFindingStorageException(e);
        }
        return new(id, purchaseId, provenance, classification, docs.DistinctBy(d => d.Hash).ToArray(),
            classifiedLinks, codes);
    }

    private sealed class LimitedMemoryStream(int limit) : MemoryStream
    {
        private void Check(int count) { if (Length + count > limit) throw new InspectionLimitException(); }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { Check(count); return base.WriteAsync(buffer, offset, count, cancellationToken); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Check(buffer.Length); return base.WriteAsync(buffer, cancellationToken); }
    }
}
