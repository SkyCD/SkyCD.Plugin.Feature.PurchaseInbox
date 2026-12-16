using SkyCD.SDK.Plugins;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Import;

internal sealed class PurchaseScanTask(Func<CancellationToken, Task> scan) : IBackgroundTask
{
    private readonly TaskCompletionSource activated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim running = new(1, 1);
    private Task? requestedScan;

    public int RescheduleInterval => 5 * 60;

    public void RequestScan(CancellationToken cancellationToken)
    {
        if (!activated.TrySetResult() && requestedScan is not { IsCompleted: false })
        {
            requestedScan = Task.Run(() => ScanAsync(cancellationToken));
        }
    }

    public async Task WaitForIdleAsync()
    {
        if (requestedScan is { } pending)
        {
            try
            {
                await pending;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                requestedScan = null;
            }
        }

        await running.WaitAsync();
        running.Release();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await activated.Task.WaitAsync(cancellationToken);
        await ScanAsync(cancellationToken);
    }

    private async Task ScanAsync(CancellationToken cancellationToken)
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
    }
}
