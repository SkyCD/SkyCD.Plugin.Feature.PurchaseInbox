using System.Text.Json.Serialization;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;

public enum DocumentType { Unknown, Invoice, Receipt, CreditNote, OrderConfirmation, ProForma, Manual, Terms, Quote, Marketing }
public enum Disposition { Skip, Review, Import }
public enum LinkType { Irrelevant, Installer, DownloadPortal, Account, Invoice }
public sealed record Classification(DocumentType Type, Disposition Disposition, double Confidence,
    string? Seller, string? Product, string? OrderNumber, string? InvoiceNumber, string? Currency,
    decimal? Total, IReadOnlyList<string> Evidence);
public sealed record LinkFinding(LinkType Type, string Host, bool RequiresReview)
{
    // Signed values are intentionally excluded from ordinary JSON exports and record diagnostics.
    [JsonIgnore] public string OriginalUrl { get; init; } = "";
    public override string ToString() => $"{Type}: {Host} (review: {RequiresReview})";
}
public sealed record CodeFinding(string MaskedDisplay, string? ProtectedReference, string? Product = null, bool RequiresReview = true);
public sealed record DocumentFinding(string Hash, Classification Classification, string? ArtifactReference);
public sealed record Provenance(string AccountId, string CatalogId, string Folder, uint UidValidity,
    uint Uid, DateTimeOffset? Date, string Fingerprint, string? SenderDomain = null);
public sealed record PurchaseFinding(string Id, string PurchaseId, Provenance Provenance,
    Classification Message, IReadOnlyList<DocumentFinding> Documents,
    IReadOnlyList<LinkFinding> Links, IReadOnlyList<CodeFinding> Codes);
public sealed record ScanResult(int Processed, int Findings, bool Completed, bool Cancelled);
public sealed record MailFolderInfo(string FullName, string DisplayName, bool DefaultSelected);
public sealed record FolderSnapshot(uint UidValidity, uint LastUid);
public sealed record MessageHeader(uint Uid, uint Size, DateTimeOffset? Date, string Sender,
    string Subject, string? MessageId, bool HasPdf, bool HeaderUnavailable = false);
