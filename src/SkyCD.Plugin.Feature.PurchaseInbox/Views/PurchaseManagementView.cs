using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Automation;
using Avalonia.Threading;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Views;

public sealed class PurchaseManagementView : UserControl, IDisposable
{
    private readonly PurchaseInboxPlugin plugin;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ComboBox sources = new(), reviews = new();
    private readonly TextBlock status = PurchaseControls.Text("");
    private readonly TextBlock detail = PurchaseControls.Text("");
    private readonly TextBlock domainRules = PurchaseControls.Text("");
    private readonly TextBox seller, product, order, folderNames, filter, from, password, destination;
    private readonly ComboBox documentType;
    private readonly StackPanel protectedActions = PurchaseControls.Panel();
    private readonly CheckBox confirmRemove;
    private ReviewItem? review;
    private string? reviewKey;

    public PurchaseManagementView(PurchaseInboxPlugin plugin)
    {
        this.plugin = plugin;
        var panel = PurchaseControls.Panel();
        panel.Children.Add(PurchaseControls.Text("Purchase Inbox sources"));
        panel.Children.Add(PurchaseControls.Text("Actions apply immediately. Removing a source stops monitoring and clears its credentials, but keeps its catalog folder, purchase links, protected findings, imported records and invoice files."));
        AutomationProperties.SetName(sources, "Saved purchase sources"); panel.Children.Add(sources);
        sources.SelectionChanged += (_, _) => ShowSource();
        panel.Children.Add(detail);
        destination = PurchaseControls.Field(panel, "Physical destination");
        destination.IsReadOnly = true;
        panel.Children.Add(PurchaseControls.Text(
            "To change the path, use Change source destination on the catalog folder. Confirm this destination before resuming a moved catalog."));
        PurchaseControls.Action(panel, "Confirm destination", () => RunAsync(() =>
            plugin.ConfirmDestinationAsync(Selected().Source.SourceId, destination.Text ?? "", lifetime.Token)));
        folderNames = PurchaseControls.Field(panel, "Folders (one server folder name per line)"); folderNames.AcceptsReturn = true;
        filter = PurchaseControls.Field(panel, "Optional sender filter (may hide legitimate receipts)");
        from = PurchaseControls.Field(panel, "Rescan start date yyyy-MM-dd (blank = All time)");
        password = PurchaseControls.Field(panel, "Replacement app password (leave blank to retain)", secret: true);
        PurchaseControls.Action(panel, "Save source edits / reconnect", () => RunAsync(async () =>
        {
            var source = Selected(); var account = source.Account;
            var options = Options(source, false);
            if (!string.IsNullOrEmpty(password.Text))
            {
                await plugin.TestAsync(account.Account, password.Text, lifetime.Token);
                account = await plugin.ProtectAccountAsync(account.Account, password.Text, lifetime.Token);
                password.Text = "";
            }
            await plugin.UpdateAsync(source.Source.SourceId, account, options, lifetime.Token);
        }));
        PurchaseControls.Action(panel, "Pause", () => RunAsync(() => plugin.PauseAsync(Selected().Source.SourceId, true, lifetime.Token)));
        PurchaseControls.Action(panel, "Resume", () => RunAsync(() => plugin.PauseAsync(Selected().Source.SourceId, false, lifetime.Token)));
        PurchaseControls.Action(panel, "Scan now", () => RunAsync(() => plugin.ScanNowAsync(Selected().Source.SourceId, lifetime.Token)));
        PurchaseControls.Action(panel, "Rescan date range", () => RunAsync(() =>
        {
            var source = Selected(); return plugin.UpdateAsync(source.Source.SourceId, source.Account, Options(source, true), lifetime.Token);
        }));
        confirmRemove = new CheckBox { Content = "I confirm removal of the selected source (keep all imported files and records)" }; panel.Children.Add(confirmRemove);
        PurchaseControls.Action(panel, "Remove source", () => RunAsync(async () =>
        {
            if (confirmRemove.IsChecked != true) { status.Text = "Confirm source removal first."; return; }
            await plugin.RemoveSourceAsync(Selected().Source.SourceId, lifetime.Token); confirmRemove.IsChecked = false;
        }));
        panel.Children.Add(PurchaseControls.Text("Merge seller names"));
        panel.Children.Add(PurchaseControls.Text("Applies only to the selected source. Use original seller names, not folder names. Updates approved purchases and future inferred sellers; explicit seller corrections, dismissed items and items awaiting review stay unchanged. If an import fails, retry the same merge."));
        var sellerFrom = PurchaseControls.Field(panel, "Original seller name (selected source)");
        var sellerTo = PurchaseControls.Field(panel, "Canonical seller name (selected source)");
        PurchaseControls.Action(panel, "Merge sellers in selected source", () => RunAsync(async () =>
        {
            await plugin.MergeSellersAsync(Selected().Source.SourceId, sellerFrom.Text ?? "", sellerTo.Text ?? "", lifetime.Token);
            status.Text = "Seller aliases saved and approved purchases updated.";
        }));
        panel.Children.Add(PurchaseControls.Text("Sender domain rules — selected source only"));
        panel.Children.Add(PurchaseControls.Text("Only the actual From mailbox domain is used, never links or publisher names. Explicit invoice/message sellers and individual corrections win. Unconfirmed domains stay Unknown seller. Confirm a mapping only when this domain represents one seller. Blank seller explicitly uses the normalized domain as its label."));
        panel.Children.Add(domainRules);
        var senderDomain = PurchaseControls.Field(panel, "From mailbox domain (selected source)");
        var domainSeller = PurchaseControls.Field(panel, "Confirmed seller (blank = domain label)");
        PurchaseControls.Action(panel, "Confirm domain seller", () => RunAsync(() =>
            plugin.SetSenderDomainAsync(Selected().Source.SourceId, senderDomain.Text ?? "", domainSeller.Text ?? "", false, lifetime.Token)));
        panel.Children.Add(PurchaseControls.Text("Mark shared to remove its mapping and block blanket grouping, including domain-label fallback. Individual seller corrections still apply. Clear the rule before confirming a previously excluded domain. Changes are saved before approved affected purchases are updated; retry the same action after an import failure."));
        PurchaseControls.Action(panel, "Mark domain shared / exclude", () => RunAsync(() =>
            plugin.SetSenderDomainAsync(Selected().Source.SourceId, senderDomain.Text ?? "", null, true, lifetime.Token)));
        PurchaseControls.Action(panel, "Clear domain rule (return to unknown)", () => RunAsync(() =>
            plugin.SetSenderDomainAsync(Selected().Source.SourceId, senderDomain.Text ?? "", null, false, lifetime.Token)));
        panel.Children.Add(PurchaseControls.Text("Review purchases"));
        AutomationProperties.SetName(reviews, "Purchase review queue"); panel.Children.Add(reviews);
        reviews.SelectionChanged += async (_, _) => await RunAsync(LoadReviewAsync);
        seller = PurchaseControls.Field(panel, "Correct seller"); product = PurchaseControls.Field(panel, "Correct product");
        order = PurchaseControls.Field(panel, "Link to existing stable purchase/order ID (blank keeps original)");
        documentType = new ComboBox { ItemsSource = Enum.GetValues<DocumentType>() }; panel.Children.Add(documentType);
        AutomationProperties.SetName(documentType, "Reclassify document type");
        PurchaseControls.Action(panel, "Approve / save corrections", () => RunAsync(() => DecideAsync("Approved")));
        PurchaseControls.Action(panel, "Dismiss", () => RunAsync(() => DecideAsync("Dismissed")));
        PurchaseControls.Action(panel, "Return to review", () => RunAsync(() => DecideAsync("Review")));
        panel.Children.Add(protectedActions);
        PurchaseControls.Action(panel, "Refresh", () => RunAsync(() => { Refresh(); return Task.CompletedTask; }));
        panel.Children.Add(status);
        Content = new ScrollViewer { Content = panel };
        plugin.SourcesChanged += Changed;
        Refresh();
    }
    private ScanOptions Options(PurchaseSource source, bool rescan)
    {
        DateTimeOffset? start = string.IsNullOrWhiteSpace(from.Text) ? null :
            new DateTimeOffset(DateTime.ParseExact(from.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime());
        var result = source.Options with
        {
            Folders = (folderNames.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            SenderFilter = string.IsNullOrWhiteSpace(filter.Text) ? null : filter.Text.Trim(),
            From = start,
            Rescan = rescan
        };
        result.Validate(); return result;
    }
    private PurchaseSource Selected() => sources.SelectedItem as PurchaseSource ?? throw new ArgumentException();
    private void ShowSource()
    {
        domainRules.Text = "";
        if (sources.SelectedItem is not PurchaseSource source) return;
        domainRules.Text = plugin.SenderDomainRules(source.Source.SourceId);
        detail.Text = $"Account: {source.Account.Account.Label}\nFolders: {string.Join(", ", source.Options.Folders)}\nLast successful scan: {source.LastScan?.ToString("u") ?? "Never"}\n{source.Status}\n{source.Error}";
        destination.Text = source.Source.DestinationFolder;
        folderNames.Text = string.Join("\n", source.Options.Folders); filter.Text = source.Options.SenderFilter;
        from.Text = source.Options.From?.ToString("yyyy-MM-dd"); password.Text = "";
    }
    private void Changed(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() => { if (!lifetime.IsCancellationRequested) Refresh(); });
    private void Refresh()
    {
        var id = (sources.SelectedItem as PurchaseSource)?.Source.SourceId;
        var snapshot = plugin.Snapshot(); sources.ItemsSource = snapshot;
        sources.SelectedItem = snapshot.FirstOrDefault(s => s.Source.SourceId == id) ?? snapshot.FirstOrDefault();
        reviews.ItemsSource = plugin.ReviewKeys();
    }
    private async Task LoadReviewAsync()
    {
        reviewKey = reviews.SelectedItem as string; review = null; protectedActions.Children.Clear();
        if (reviewKey == null) return;
        var key = reviewKey;
        var loaded = await plugin.GetReviewAsync(key, lifetime.Token);
        if (reviewKey != key || loaded == null) return;
        review = loaded;
        seller.Text = review.Seller; product.Text = review.Product; order.Text = review.OrderId;
        documentType.SelectedItem = review.Type ?? review.Finding.Message.Type;
        protectedActions.Children.Add(PurchaseControls.Text($"{review.Decision} · {review.Finding.Message.Type} · {review.Finding.Provenance.Date:yyyy-MM-dd}\nMailbox: {review.Finding.Provenance.Folder}\nSender domain: {review.Finding.Provenance.SenderDomain ?? "Unavailable"}\n{review.Finding.Documents.Count} documents; {review.Finding.Links.Count} purchase links."));
        foreach (var code in review.Finding.Codes)
        {
            var display = PurchaseControls.Text(code.MaskedDisplay); protectedActions.Children.Add(display);
            if (code.ProtectedReference == null) continue;
            PurchaseControls.Action(protectedActions, "Reveal activation code", () => RunAsync(async () =>
            {
                display.Text = await plugin.RevealAsync(code.ProtectedReference, lifetime.Token) ?? "Protected value unavailable in this catalog.";
            }));
            PurchaseControls.Action(protectedActions, "Copy activation code", () => RunAsync(async () =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard == null) { status.Text = "Clipboard unavailable."; return; }
                var value = await plugin.RevealAsync(code.ProtectedReference, lifetime.Token);
                if (value != null) await clipboard.SetTextAsync(value);
            }));
            PurchaseControls.Action(protectedActions, "Hide activation code", () => { display.Text = code.MaskedDisplay; return Task.CompletedTask; });
        }
        for (var index = 0; index < review.Finding.Links.Count; index++)
        {
            var link = review.Finding.Links[index]; var reference = review.LinkReferences.ElementAtOrDefault(index);
            protectedActions.Children.Add(PurchaseControls.Text($"{link.Type}: {link.Host}{(link.RequiresReview ? " — verify destination" : "")}"));
            if (reference == null) continue;
            PurchaseControls.Action(protectedActions, "Open purchase link in browser", () => RunAsync(async () =>
            {
                var value = await plugin.RevealAsync(reference, lifetime.Token);
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) throw new ArgumentException();
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }));
        }
    }
    private async Task DecideAsync(string decision)
    {
        if (review == null || reviewKey == null) throw new ArgumentException();
        static string? Value(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
        review = review with { Decision = decision, Seller = Value(seller), Product = Value(product), OrderId = Value(order), Type = documentType.SelectedItem as DocumentType? };
        await plugin.DecideAsync(reviewKey, review, lifetime.Token);
        status.Text = "Review decision saved.";
    }
    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { status.Text = plugin.ErrorText("operation_cancelled", "Operation cancelled."); }
        catch { status.Text = plugin.ErrorText("operation_failed", "Operation failed. Check the selected source, date, connection, catalog and protected storage."); }
    }
    public void Dispose()
    {
        plugin.SourcesChanged -= Changed; lifetime.Cancel(); password.Text = ""; protectedActions.Children.Clear(); review = null;
    }
}
