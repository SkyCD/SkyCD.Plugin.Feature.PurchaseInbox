using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Models;

public sealed record SavedAccount(ImapAccount Account, string SecretReference)
{
    public override string ToString() => Account.Label;
}

public sealed record PurchaseSourceConfiguration(string SourceId, string DestinationFolder, string Label);

public sealed record PurchaseSource(PurchaseSourceConfiguration Source, string CatalogPath, string? ParentId,
    SavedAccount Account, ScanOptions Options)
{
    public bool Paused { get; set; }
    public bool DestinationNeedsConfirmation { get; set; }
    public string DestinationMachine { get; init; } = Environment.MachineName;
    public DateTimeOffset? LastScan { get; set; }
    public string Status { get; set; } = "Waiting";
    public string? Error { get; set; }
    public override string ToString() => $"{Source.Label} — {Account.Account.Label} — {Status}";
}

public enum InitialRange { AllTime, Last30Days, LastYear, Custom }
public static class ScanRange
{
    public static DateTimeOffset? Start(InitialRange range, DateTimeOffset now, DateTimeOffset? custom) => range switch
    {
        InitialRange.AllTime => null,
        InitialRange.Last30Days => now.AddDays(-30),
        InitialRange.LastYear => now.AddYears(-1),
        InitialRange.Custom when custom.HasValue => custom,
        _ => throw new ArgumentException("Choose a valid custom start date.")
    };
}
