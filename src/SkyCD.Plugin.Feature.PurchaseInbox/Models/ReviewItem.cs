using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
namespace SkyCD.Plugin.Feature.PurchaseInbox.Models;

public sealed record ReviewItem(string SourceId, PurchaseFinding Finding, IReadOnlyList<string> LinkReferences)
{
    public string Decision { get; init; } = "Review";
    public string? Seller { get; init; }
    public string? Product { get; init; }
    public string? OrderId { get; init; }
    public DocumentType? Type { get; init; }
}
