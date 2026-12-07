using System.Diagnostics;
using System.Text;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using UglyToad.PdfPig;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

public sealed record PdfInspection(bool Parsed, string Text, string? ReviewReason);

/// <summary>Replace with a process-isolated implementation where hard CPU/memory isolation is required.</summary>
public interface IPdfInspector
{
    PdfInspection Inspect(byte[] bytes, ScanOptions options, CancellationToken cancellationToken);
}

/// <summary>In-process parser with input, page, text and cooperative elapsed-time limits.
/// It is not a sandbox: a single PdfPig parsing call cannot be forcibly interrupted.</summary>
public sealed class PdfInspector : IPdfInspector
{
    public PdfInspection Inspect(byte[] bytes, ScanOptions options, CancellationToken cancellationToken)
    {
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length > options.MaxAttachmentBytes || bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            return new(false, "", "invalid-or-oversized-pdf");
        var clock = Stopwatch.StartNew();
        try
        {
            using var pdf = PdfDocument.Open(bytes, new ParsingOptions { MaxStackDepth = 64 });
            if (pdf.NumberOfPages > options.MaxPdfPages) return new(false, "", "pdf-page-limit");
            var text = new StringBuilder();
            for (var page = 1; page <= pdf.NumberOfPages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clock.Elapsed > options.InspectionTimeout) return new(false, "", "pdf-time-limit");
                var next = pdf.GetPage(page).Text;
                if (text.Length + next.Length > options.MaxTextCharacters) return new(false, "", "pdf-text-limit");
                text.AppendLine(next);
            }
            if (clock.Elapsed > options.InspectionTimeout) return new(false, "", "pdf-time-limit");
            return string.IsNullOrWhiteSpace(text.ToString()) ? new(false, "", "image-only-pdf") : new(true, text.ToString(), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // Parser diagnostics may contain document text or passwords; never expose them.
            return new(false, "", "unreadable-or-encrypted-pdf");
        }
    }
}
