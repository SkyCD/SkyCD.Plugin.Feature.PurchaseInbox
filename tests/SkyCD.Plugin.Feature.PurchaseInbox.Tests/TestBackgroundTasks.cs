using System;
using System.Threading;
using System.Threading.Tasks;
using SkyCD.SDK.Plugins;
using SkyCD.SDK.Services;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Tests;

internal sealed class TestBackgroundTasks : IBackgroundTaskService
{
    public Task<IAsyncDisposable> AttachAsync(IBackgroundTask task, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lifetime = new CancellationTokenSource();
        return Task.FromResult<IAsyncDisposable>(new Registration(lifetime, Task.Run(async () =>
        {
            try
            {
                await task.RunAsync(lifetime.Token);
            }
            catch (Exception) when (!lifetime.IsCancellationRequested)
            {
                // These tests exercise one run. The app host owns fault logging and rescheduling.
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
