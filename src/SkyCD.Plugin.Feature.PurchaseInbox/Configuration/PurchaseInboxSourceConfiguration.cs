using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.SDK.Sources.Live.Configuration;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Configuration;

internal sealed record PurchaseInboxSourceConfiguration : ILiveSourceConfigurationModel
{
    public bool IsEnabled { get; init; } = true;

    public string? SourceId { get; init; }
    public string? CatalogPath { get; init; }
    public string? DestinationMachine { get; init; }
    public string? AccountId { get; init; }
    public string? AccountLabel { get; init; }
    public string? CredentialReference { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; }
    public ImapTlsMode TlsMode { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public ScanOptions Options { get; init; } = new();
    public bool Paused { get; init; }
    public bool DestinationNeedsConfirmation { get; init; }
    public DateTimeOffset? LastScan { get; init; }
    public string Status { get; init; } = "Waiting";
    public string? Error { get; init; }
    public bool Removed { get; init; }
    public Dictionary<string, string> Values { get; init; } = [];
    public Dictionary<string, ReviewItem> Reviews { get; init; } = [];
    public Dictionary<string, string> SellerAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SenderDomainSellers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SharedSenderDomains { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
