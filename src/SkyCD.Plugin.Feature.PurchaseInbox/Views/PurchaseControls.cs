using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Views;

internal static class PurchaseControls
{
    internal static StackPanel Panel()
    {
        var panel = new StackPanel();
        panel.Bind(StackPanel.SpacingProperty, panel.GetResourceObservable("SkySpaceSm"));
        return panel;
    }
    internal static TextBlock Text(string text)
        => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    internal static TextBox Field(StackPanel panel, string name, string? value = null, bool secret = false)
    {
        panel.Children.Add(Text(name));
        var box = new TextBox { Text = value, PasswordChar = secret ? '●' : '\0' };
        AutomationProperties.SetName(box, name);
        panel.Children.Add(box);
        return box;
    }
    internal static Button Action(StackPanel panel, string name, Func<Task> action)
    {
        var button = new Button { Content = name, HorizontalAlignment = HorizontalAlignment.Right };
        button.Classes.Add("text-action");
        AutomationProperties.SetName(button, name);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await action(); }
            finally { button.IsEnabled = true; }
        };
        panel.Children.Add(button);
        return button;
    }
}
