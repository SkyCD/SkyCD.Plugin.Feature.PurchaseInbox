using SkyCD.SDK.Plugins;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Import;

internal sealed class PurchaseScanTask(Func<CancellationToken, Task> scan) : IBackgroundTask
{
    private const int ScanIntervalSeconds = 5 * 60;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim running = new(1, 1);
    private bool initialRun = true;

    public int RescheduleInterval => 1;

    public void RequestScan()
    {
        if (wake.CurrentCount == 0)
        {
            wake.Release();
        }
    }

    public async Task WaitForIdleAsync()
    {
        await running.WaitAsync();
        running.Release();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (initialRun)
        {
            initialRun = false;
            wake.Wait(0, cancellationToken);
        }
        else
        {
            await wake.WaitAsync(TimeSpan.FromSeconds(ScanIntervalSeconds - RescheduleInterval), cancellationToken);
        }

        await running.WaitAsync(cancellationToken);
        try
        {
            await scan(cancellationToken);
        }
        finally
        {
            running.Release();
        }
    }
}
