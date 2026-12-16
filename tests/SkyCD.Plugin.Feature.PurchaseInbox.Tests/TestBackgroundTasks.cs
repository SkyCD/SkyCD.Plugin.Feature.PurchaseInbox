using System;
using System.Threading;
using System.Threading.Tasks;
using SkyCD.SDK.Plugins;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Tests;

internal static class TestBackgroundTasks
{
    public static Task<IAsyncDisposable> AttachAsync(IBackgroundTask task, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lifetime = new CancellationTokenSource();
        return Task.FromResult<IAsyncDisposable>(new Registration(lifetime, Task.Run(async () =>
        {
            try
            {
                do
                {
                    try
                    {
                        await task.RunAsync(lifetime.Token);
                    }
                    catch (Exception) when (!lifetime.IsCancellationRequested)
                    {
                        // The app host owns fault logging.
                    }

                    if (task.RescheduleInterval == 0)
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(task.RescheduleInterval), lifetime.Token);
                }
                while (!lifetime.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        })));
    }

    private sealed class Registration(CancellationTokenSource lifetime, Task execution) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            await execution;
            lifetime.Dispose();
        }
    }
}
