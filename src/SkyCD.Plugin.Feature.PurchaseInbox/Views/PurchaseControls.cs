using Avalonia.Controls;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Views;

internal static class PurchaseControls
{
    internal static void WireAction(Button button, Func<Task> action) =>
        button.Click += async (_, _) => await RunActionAsync(button, action);

    internal static async Task RunActionAsync(Button button, Func<Task> action)
    {
        button.IsEnabled = false;
        try
        {
            await action();
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
