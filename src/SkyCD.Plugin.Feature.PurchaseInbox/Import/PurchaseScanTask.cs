using SkyCD.SDK.Plugins;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Import;

internal sealed class PurchaseScanTask(Func<CancellationToken, Task> scan) : IBackgroundTask
{
    public int RescheduleInterval => 5 * 60;

    public Task RunAsync(CancellationToken cancellationToken) => scan(cancellationToken);
}
