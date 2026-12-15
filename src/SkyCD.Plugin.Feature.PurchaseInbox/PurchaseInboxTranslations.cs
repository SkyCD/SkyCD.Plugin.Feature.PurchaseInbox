using SkyCD.SDK.Services;
using SkyCD.SDK.Capabilities;
using SkyCD.SDK.Localization;

namespace SkyCD.Plugin.Feature.PurchaseInbox;

public sealed class PurchaseInboxTranslations : IPluginCapability
{
    public PurchaseInboxTranslations(ITranslationService registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.RegisterCatalog(new EmbeddedTranslationCatalog(typeof(PurchaseInboxTranslations).Assembly,
            "SkyCD.Plugin.Feature.PurchaseInbox.Translations."));
    }
}
