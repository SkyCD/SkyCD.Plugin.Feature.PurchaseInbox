using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using System.Buffers.Binary;
using System.Text;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

// Shared source, not a dependency on the host or its MIME libraries.
internal static class PdfWorkerProtocol
{
    internal const int MaxPdfBytes = 32 * 1024 * 1024;
    internal const int MaxCharacters = 1024 * 1024;
    internal static readonly byte[] Hello = "SKYPDF1"u8.ToArray();
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal static readonly string[] Reasons = ["", "pdf-page-limit", "pdf-text-limit", "image-only-pdf", "unreadable-or-encrypted-pdf"];

    internal static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, int maximum, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        // Validate the peer's length before allocating, including negative/overflow values.
        if (length < 1 || length > maximum) throw new InvalidPdfWorkerFrameLengthException();
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }
}
