using System.Buffers.Binary;
using System.Text;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;
using UglyToad.PdfPig;

// One document per process. The parent owns the deadline and forced termination.
// No diagnostic or document content is written outside the bounded stdout protocol.
try
{
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    Console.SetOut(TextWriter.Null);
    Console.SetError(TextWriter.Null);
    await PdfWorkerProtocol.WriteAsync(output, PdfWorkerProtocol.Hello, default);
    var limits = await PdfWorkerProtocol.ReadAsync(input, 8, default);
    if (limits.Length != 8) return 1;
    var pages = BinaryPrimitives.ReadInt32LittleEndian(limits);
    var characters = BinaryPrimitives.ReadInt32LittleEndian(limits.AsSpan(4));
    if (pages is < 1 or > 100 || characters is < 128 or > PdfWorkerProtocol.MaxCharacters) return 1;
    var bytes = await PdfWorkerProtocol.ReadAsync(input, PdfWorkerProtocol.MaxPdfBytes, default);
    if (bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) return 1;
    var (status, text) = Inspect(bytes, pages, characters);
    var result = new byte[1 + PdfWorkerProtocol.Utf8.GetByteCount(text)];
    result[0] = status;
    PdfWorkerProtocol.Utf8.GetBytes(text, result.AsSpan(1));
    await PdfWorkerProtocol.WriteAsync(output, result, default);
    return 0;
}
catch (Exception) { return 1; }

static (byte Status, string Text) Inspect(byte[] bytes, int pages, int characters)
{
    try
    {
        using var pdf = PdfDocument.Open(bytes, new ParsingOptions { MaxStackDepth = 64 });
        if (pdf.NumberOfPages > pages) return (1, "");
        var text = new StringBuilder();
        for (var page = 1; page <= pdf.NumberOfPages; page++)
        {
            var next = pdf.GetPage(page).Text;
            // Include every separator in the cap, using a platform-independent newline.
            if (next.Length > characters - text.Length - 1) return (2, "");
            text.Append(next).Append('\n');
        }
        var value = text.ToString();
        return string.IsNullOrWhiteSpace(value) ? ((byte)3, "") : ((byte)0, value);
    }
    catch (Exception) { return (4, ""); }
}
