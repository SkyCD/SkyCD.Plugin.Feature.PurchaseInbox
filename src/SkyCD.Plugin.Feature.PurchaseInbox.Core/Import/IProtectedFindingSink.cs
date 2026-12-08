using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;

/// <summary>Host boundary for sensitive values. Operations MUST be durable and idempotent by scopedKey.
/// References must be opaque, never the input value. Implementations must not log the values.
/// Never called by preview. PDF contents can themselves contain license keys and personal data.</summary>
public interface IProtectedFindingSink
{
    Task<string> StoreCodeAsync(string scopedKey, ReadOnlyMemory<char> value, CancellationToken cancellationToken);
    Task<string> StorePdfAsync(string scopedKey, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);
}

/// <summary>The callback acknowledges durable catalog import. Upsert by Finding.Id and PurchaseId,
/// preserve corrections and dismissal, and save sensitive OriginalUrl values outside ordinary exports.
/// Throwing or cancellation leaves the checkpoint unchanged and causes at-least-once redelivery.</summary>
public delegate Task FindingHandler(PurchaseFinding finding, CancellationToken cancellationToken);
