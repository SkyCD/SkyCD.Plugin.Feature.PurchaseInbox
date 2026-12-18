using SkyCD.SDK.Capabilities.Sources;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Configuration;

internal sealed class PurchaseInboxSourceConfiguration : ILiveSourceConfigurationModel
{
    public bool IsEnabled { get; init; } = true;

    public string? State { get; init; }
}
