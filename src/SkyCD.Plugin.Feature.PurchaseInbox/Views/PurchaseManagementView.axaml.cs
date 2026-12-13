using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Views;

public sealed partial class PurchaseManagementView : UserControl, IDisposable
{
    private readonly PurchaseInboxPlugin plugin;
    private readonly CancellationTokenSource lifetime = new();
    private ReviewItem? review;
    private string? reviewKey;

    public PurchaseManagementView(PurchaseInboxPlugin plugin)
    {
        this.plugin = plugin;
        InitializeComponent();
        Sources.SelectionChanged += (_, _) => ShowSource();
        PurchaseControls.WireAction(ConfirmDestination, () => RunAsync(() =>
            plugin.ConfirmDestinationAsync(Selected().Source.SourceId, Destination.Text ?? "", lifetime.Token)));
        PurchaseControls.WireAction(SaveSource, () => RunAsync(async () =>
        {
            var source = Selected(); var account = source.Account;
            var options = Options(source, false);
            if (!string.IsNullOrEmpty(Password.Text))
            {
                await plugin.TestAsync(account.Account, Password.Text, lifetime.Token);
                account = await plugin.ProtectAccountAsync(account.Account, Password.Text, lifetime.Token);
                Password.Text = "";
            }
            await plugin.UpdateAsync(source.Source.SourceId, account, options, lifetime.Token);
        }));
        PurchaseControls.WireAction(PauseSource, () => RunAsync(() => plugin.PauseAsync(Selected().Source.SourceId, true, lifetime.Token)));
        PurchaseControls.WireAction(ResumeSource, () => RunAsync(() => plugin.PauseAsync(Selected().Source.SourceId, false, lifetime.Token)));
        PurchaseControls.WireAction(ScanNow, () => RunAsync(() => plugin.ScanNowAsync(Selected().Source.SourceId, lifetime.Token)));
        PurchaseControls.WireAction(Rescan, () => RunAsync(() =>
        {
            var source = Selected(); return plugin.UpdateAsync(source.Source.SourceId, source.Account, Options(source, true), lifetime.Token);
        }));
        PurchaseControls.WireAction(RemoveSource, () => RunAsync(async () =>
        {
            if (ConfirmRemove.IsChecked != true) { Status.Text = "Confirm source removal first."; return; }
            await plugin.RemoveSourceAsync(Selected().Source.SourceId, lifetime.Token); ConfirmRemove.IsChecked = false;
        }));
        PurchaseControls.WireAction(MergeSellers, () => RunAsync(async () =>
        {
            await plugin.MergeSellersAsync(Selected().Source.SourceId, SellerFrom.Text ?? "", SellerTo.Text ?? "", lifetime.Token);
            Status.Text = "Seller aliases saved and approved purchases updated.";
        }));
        PurchaseControls.WireAction(ConfirmDomain, () => RunAsync(() =>
            plugin.SetSenderDomainAsync(Selected().Source.SourceId, SenderDomain.Text ?? "", DomainSeller.Text ?? "", false, lifetime.Token)));
        PurchaseControls.WireAction(ExcludeDomain, () => RunAsync(() =>
            plugin.SetSenderDomainAsync(Selected().Source.SourceId, SenderDomain.Text ?? "", null, true, lifetime.Token)));
        PurchaseControls.WireAction(ClearDomain, () => RunAsync(() =>
            plugin.SetSenderDomainAsync(Selected().Source.SourceId, SenderDomain.Text ?? "", null, false, lifetime.Token)));
        Reviews.SelectionChanged += async (_, _) => await RunAsync(LoadReviewAsync);
        DocumentType.ItemsSource = Enum.GetValues<DocumentType>();
        PurchaseControls.WireAction(Approve, () => RunAsync(() => DecideAsync("Approved")));
        PurchaseControls.WireAction(Dismiss, () => RunAsync(() => DecideAsync("Dismissed")));
        PurchaseControls.WireAction(ReturnToReview, () => RunAsync(() => DecideAsync("Review")));
        PurchaseControls.WireAction(RefreshButton, () => RunAsync(() => { Refresh(); return Task.CompletedTask; }));
        plugin.SourcesChanged += Changed;
        Refresh();
    }
    private ScanOptions Options(PurchaseSource source, bool rescan)
    {
        DateTimeOffset? start = string.IsNullOrWhiteSpace(From.Text) ? null :
            new DateTimeOffset(DateTime.ParseExact(From.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime());
        var result = source.Options with
        {
            Folders = (FolderNames.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            SenderFilter = string.IsNullOrWhiteSpace(Filter.Text) ? null : Filter.Text.Trim(),
            From = start,
            Rescan = rescan
        };
        result.Validate(); return result;
    }
    private PurchaseSource Selected() => Sources.SelectedItem as PurchaseSource ?? throw new ArgumentException();
    private void ShowSource()
    {
        DomainRules.Text = "";
        if (Sources.SelectedItem is not PurchaseSource source) return;
        DomainRules.Text = plugin.SenderDomainRules(source.Source.SourceId);
        Detail.Text = $"Account: {source.Account.Account.Label}\nFolders: {string.Join(", ", source.Options.Folders)}\nLast successful scan: {source.LastScan?.ToString("u") ?? "Never"}\n{source.Status}\n{source.Error}";
        Destination.Text = source.Source.DestinationFolder;
        FolderNames.Text = string.Join("\n", source.Options.Folders); Filter.Text = source.Options.SenderFilter;
        From.Text = source.Options.From?.ToString("yyyy-MM-dd"); Password.Text = "";
    }
    private void Changed(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() => { if (!lifetime.IsCancellationRequested) Refresh(); });
    private void Refresh()
    {
        var id = (Sources.SelectedItem as PurchaseSource)?.Source.SourceId;
        var snapshot = plugin.Snapshot(); Sources.ItemsSource = snapshot;
        Sources.SelectedItem = snapshot.FirstOrDefault(s => s.Source.SourceId == id) ?? snapshot.FirstOrDefault();
        Reviews.ItemsSource = plugin.ReviewKeys();
    }
    private async Task LoadReviewAsync()
    {
        reviewKey = Reviews.SelectedItem as string; review = null; ProtectedActions.ItemsSource = null;
        if (reviewKey == null) return;
        var key = reviewKey;
        var loaded = await plugin.GetReviewAsync(key, lifetime.Token);
        if (reviewKey != key || loaded == null) return;
        review = loaded;
        Seller.Text = review.Seller; Product.Text = review.Product; Order.Text = review.OrderId;
        DocumentType.SelectedItem = review.Type ?? review.Finding.Message.Type;
        var rows = new List<ReviewActionRow>
        {
            new($"{review.Decision} · {review.Finding.Message.Type} · {review.Finding.Provenance.Date:yyyy-MM-dd}\nMailbox: {review.Finding.Provenance.Folder}\nSender domain: {review.Finding.Provenance.SenderDomain ?? "Unavailable"}\n{review.Finding.Documents.Count} documents; {review.Finding.Links.Count} purchase links.")
        };
        rows.AddRange(review.Finding.Codes.Select(code => new ReviewActionRow(code.MaskedDisplay, code.ProtectedReference)));
        for (var index = 0; index < review.Finding.Links.Count; index++)
        {
            var link = review.Finding.Links[index];
            rows.Add(new ReviewActionRow(
                $"{link.Type}: {link.Host}{(link.RequiresReview ? " — verify destination" : "")}",
                linkReference: review.LinkReferences.ElementAtOrDefault(index)));
        }
        ProtectedActions.ItemsSource = rows;
    }

    private async void RevealCode(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReviewActionRow { CodeReference: { } reference } row } button)
        {
            await PurchaseControls.RunActionAsync(button, () => RunAsync(async () =>
            {
                row.Display = await plugin.RevealAsync(reference, lifetime.Token)
                    ?? "Protected value unavailable in this catalog.";
            }));
        }
    }

    private async void CopyCode(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReviewActionRow { CodeReference: { } reference } } button)
        {
            await PurchaseControls.RunActionAsync(button, () => RunAsync(async () =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard == null)
                {
                    Status.Text = "Clipboard unavailable.";
                    return;
                }
                var value = await plugin.RevealAsync(reference, lifetime.Token);
                if (value != null)
                    await clipboard.SetTextAsync(value);
            }));
        }
    }

    private void HideCode(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReviewActionRow row })
            row.Display = row.MaskedDisplay;
    }

    private async void OpenLink(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReviewActionRow { LinkReference: { } reference } } button)
        {
            await PurchaseControls.RunActionAsync(button, () => RunAsync(async () =>
            {
                var value = await plugin.RevealAsync(reference, lifetime.Token);
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                    throw new ArgumentException();
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }));
        }
    }

    private sealed class ReviewActionRow(string maskedDisplay, string? codeReference = null, string? linkReference = null)
        : INotifyPropertyChanged
    {
        private string display = maskedDisplay;
        public string MaskedDisplay { get; } = maskedDisplay;
        public string? CodeReference { get; } = codeReference;
        public string? LinkReference { get; } = linkReference;
        public bool HasCode => CodeReference is not null;
        public bool HasLink => LinkReference is not null;

        public string Display
        {
            get => display;
            set
            {
                display = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private async Task DecideAsync(string decision)
    {
        if (review == null || reviewKey == null) throw new ArgumentException();
        static string? Value(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
        review = review with { Decision = decision, Seller = Value(Seller), Product = Value(Product), OrderId = Value(Order), Type = DocumentType.SelectedItem as DocumentType? };
        await plugin.DecideAsync(reviewKey, review, lifetime.Token);
        Status.Text = "Review decision saved.";
    }
    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { Status.Text = plugin.ErrorText("operation_cancelled", "Operation cancelled."); }
        catch { Status.Text = plugin.ErrorText("operation_failed", "Operation failed. Check the selected source, date, connection, catalog and protected storage."); }
    }
    public void Dispose()
    {
        plugin.SourcesChanged -= Changed; lifetime.Cancel(); Password.Text = ""; ProtectedActions.ItemsSource = null; review = null;
    }
}
