using SkyCD.SDK.Plugins;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Import;

internal sealed class PurchaseScanTask(Func<CancellationToken, Task> scan) : IBackgroundTask
{
    private readonly SemaphoreSlim requested = new(0, 1);
    private readonly SemaphoreSlim running = new(1, 1);

    public int RescheduleInterval => 5 * 60;

    public void RequestScan()
    {
        if (requested.CurrentCount == 0)
        {
            requested.Release();
        }
    }

    public async Task WaitForIdleAsync()
    {
        await running.WaitAsync();
        running.Release();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await running.WaitAsync(cancellationToken);
            try
            {
                await scan(cancellationToken);
            }
            finally
            {
                running.Release();
            }

            await requested.WaitAsync(TimeSpan.FromSeconds(RescheduleInterval), cancellationToken);
        }
    }
}
