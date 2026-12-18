using System.Text.Json.Serialization;
using SkyCD.SDK.Capabilities.Sources;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Configuration;

internal sealed class PurchaseInboxSourceConfiguration : ILiveSourceConfigurationModel
{
    [JsonPropertyName(LiveSourceConfiguration.IsEnabledProperty)]
    public bool IsEnabled { get; init; } = true;

    [JsonPropertyName("skycd.purchase_inbox_state")]
    public string? State { get; init; }
}
