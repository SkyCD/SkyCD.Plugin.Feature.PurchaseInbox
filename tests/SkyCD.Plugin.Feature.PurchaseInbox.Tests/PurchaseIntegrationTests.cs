using System.Linq;
using SkyCD.Plugin.Feature.PurchaseInbox.Configuration;
using SkyCD.SDK.Collections;
using SkyCD.SDK.Models;
using SkyCD.SDK.Capabilities.FileFormats;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Views;
using SkyCD.SDK.Capabilities.Catalog;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.SDK.Capabilities;
using SkyCD.SDK.Services;
using SkyCD.SDK.Plugins;
using SkyCD.SDK.Localization;
using SkyCD.UI.Styles;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Tests;

public sealed class PurchaseIntegrationTests
{
    [Fact]
    public void SetupDefaultsToAllTimeAndDoesNotPersistAnything()
    {
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        Application.Current!.Styles.Add(new SkyCdTheme());
        using var fixture = new Fixture();
        using var view = new PurchaseSetupView(fixture.Plugin, "synthetic.catalog", "parent");
        var options = view.GetOptions(DateTimeOffset.UtcNow);
        Assert.Null(options.From);
        Assert.Equal(new[] { "INBOX" }, options.Folders);
        Assert.False(options.CollectCodes);
        Assert.Empty(fixture.Host.Folders);
        Assert.Equal(0, fixture.Plugin.DraftCount);

        var window = new Window { Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var inbox = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(),
                box => Equals(box.Content, "Inbox"));
            Assert.True(inbox.IsChecked);
            inbox.IsChecked = false;
            Assert.Throws<ArgumentOutOfRangeException>(() => view.GetOptions(DateTimeOffset.UtcNow));
            inbox.IsChecked = true;
            Assert.Equal(new[] { "INBOX" }, view.GetOptions(DateTimeOffset.UtcNow).Folders);
        }
        finally
        {
            window.Close();
        }

        var begin = typeof(PurchaseSetupView).GetMethod("Begin", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var isCurrent = typeof(PurchaseSetupView).GetMethod("IsCurrent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var first = (CancellationToken)begin.Invoke(view, null)!;
        var second = (CancellationToken)begin.Invoke(view, null)!;
        Assert.True(first.IsCancellationRequested);
        Assert.False((bool)isCurrent.Invoke(view, [first])!);
        Assert.True((bool)isCurrent.Invoke(view, [second])!);
        view.Dispose();
        Assert.False((bool)isCurrent.Invoke(view, [second])!);
    }

    [Fact]
    public void RangeAndSafePathsAreDeterministic()
    {
        var now = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Null(ScanRange.Start(InitialRange.AllTime, now, null));
        Assert.Equal(now.AddDays(-30), ScanRange.Start(InitialRange.Last30Days, now, null));
        Assert.Equal(now.AddYears(-1), ScanRange.Start(InitialRange.LastYear, now, null));
        Assert.Equal(now.AddDays(-2), ScanRange.Start(InitialRange.Custom, now, now.AddDays(-2)));
        Assert.Throws<ArgumentException>(() => ScanRange.Start(InitialRange.Custom, now, null));
        foreach (var input in new[] { "CON", "../seller", "NUL", "a:b?c*", "..", "" })
        {
            var safe = PurchaseInboxPlugin.SafeSegment(input);
            Assert.StartsWith("p-", safe);
            Assert.DoesNotContain("/", safe); Assert.DoesNotContain("\\", safe); Assert.DoesNotContain(":", safe);
            Assert.Equal(safe, PurchaseInboxPlugin.SafeSegment(input));
        }
    }

    [Fact]
    public async Task BackfillImportsThroughHostAndRemovalKeepsRecords()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.StopTasksAsync(fixture.Plugin);
        var batch = Assert.Single(fixture.Host.Imports);
        Assert.Equal("synthetic.catalog", batch.CatalogPath);
        Assert.Equal("parent", batch.CatalogParentId);
        Assert.Equal(source.SourceId, batch.SourceId);
        Assert.NotEmpty(batch.Records);
        Assert.All(batch.Records, record => Assert.Equal("Purchase Inbox", record.FolderSegments[0]));
        var review = (await fixture.Plugin.GetReviewAsync(Assert.Single(fixture.Plugin.ReviewKeys())))!;
        var ordinary = JsonSerializer.Serialize(batch) + JsonSerializer.Serialize(review);
        Assert.All(review.Finding.Links, link => Assert.Empty(link.OriginalUrl));
        var protectedLink = Assert.Single(review.LinkReferences);
        Assert.Contains("bearer-secret", await fixture.Plugin.RevealAsync(protectedLink));
        Assert.DoesNotContain("synthetic-password", ordinary);
        Assert.DoesNotContain("bearer-secret", ordinary);
        await fixture.Plugin.RemoveSourceAsync(source.SourceId);
        Assert.Empty(fixture.Plugin.Snapshot().Select(source => source.Source));
        Assert.Single(fixture.Host.Imports);
        Assert.Single(fixture.Plugin.ReviewKeys());
        var retained = Assert.Single(fixture.Host.Folders["synthetic.catalog"].Values).ConfigurationJson;
        Assert.DoesNotContain("synthetic-password", retained);
        Assert.Contains("bearer-secret", await fixture.Plugin.RevealAsync(protectedLink));
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fixture.Host.StartTasksAsync(fresh);
        Assert.Empty(fresh.Snapshot().Select(source => source.Source));
        Assert.Empty(fresh.Accounts());
        Assert.Single(fresh.ReviewKeys());
        Assert.Contains("bearer-secret", await fresh.RevealAsync(protectedLink));
        await fixture.Host.StopTasksAsync(fresh);
    }

    [Fact]
    public async Task ApprovedCorrectionsKeepRecordIdentityAndUpdatePlacement()
    {
        using var fixture = new Fixture();
        await fixture.AddAsync();
        await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.StopTasksAsync(fixture.Plugin);
        var original = Assert.Single(fixture.Host.Imports);
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var item = (await fixture.Plugin.GetReviewAsync(key))!;
        var corrected = item with
        {
            Decision = "Approved",
            Seller = "Corrected seller",
            Product = "Corrected product",
            OrderId = "CORRECTED-123"
        };
        await fixture.Plugin.DecideAsync(key, corrected);
        var updated = fixture.Host.Imports.Last();
        Assert.Equal(original.Records.Select(record => record.Id), updated.Records.Select(record => record.Id));
        Assert.All(updated.Records, record =>
        {
            Assert.Equal("CORRECTED-123", record.Properties["skycd.purchase_id"]);
            Assert.Equal("p-Corrected seller", record.FolderSegments[1]);
            Assert.StartsWith("p-Corrected product-", record.FolderSegments[2]);
        });
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fresh.DecideAsync(key, (await fresh.GetReviewAsync(key))!);
        Assert.Equal(updated.Records.Select(record => record.Id), fixture.Host.Imports.Last().Records.Select(record => record.Id));
        Assert.All(fixture.Host.Imports.Last().Records, record => Assert.Equal(updated.Records[0].FolderSegments, record.FolderSegments));
        await fixture.Host.StopTasksAsync(fresh);
    }

    [Fact]
    public async Task DismissalAndCorrectionsSurviveRestartAndRescan()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.StopTasksAsync(fixture.Plugin);
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var item = (await fixture.Plugin.GetReviewAsync(key))!;
        await fixture.Plugin.DecideAsync(key, item with { Decision = "Dismissed", Seller = "Corrected seller", Product = "Corrected product" });
        var restored = (await fixture.Plugin.GetReviewAsync(key))!;
        Assert.Equal("Dismissed", restored.Decision); Assert.Equal("Corrected seller", restored.Seller);
        var state = Assert.Single(fixture.Plugin.Snapshot());
        await fixture.Plugin.UpdateAsync(source.SourceId, state.Account, state.Options with { Rescan = true });
        await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.TransportRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.StopTasksAsync(fixture.Plugin);
        Assert.Single(fixture.Host.Imports);
        Assert.Equal("Dismissed", (await fixture.Plugin.GetReviewAsync(key))!.Decision);
    }

    [Fact]
    public async Task MultipleOrdersRequireReviewEvenWhenEachDocumentIsHighConfidence()
    {
        using var fixture = new Fixture();
        await fixture.AddAsync();
        var source = Assert.Single(fixture.Plugin.Snapshot());
        var invoice = new Classification(DocumentType.Invoice, Disposition.Import, 1,
            "Seller", "Editor", "order-one", "invoice-one", "EUR", 20, []);
        var finding = new PurchaseFinding("ambiguous", "ambiguous",
            new("account", source.Source.SourceId, "INBOX", 1, 1, DateTimeOffset.UtcNow, "fingerprint"),
            invoice with { Disposition = Disposition.Review, Evidence = ["multiple-order-associations"] },
            [new("one", invoice, null), new("two", invoice with { OrderNumber = "order-two" }, null)], [], []);
        var receive = typeof(PurchaseInboxPlugin).GetMethod("ReceiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sink = new Import.ProtectedFindingSink(source.Source.SourceId, (_, _, _) => Task.CompletedTask);
        await (Task)receive.Invoke(fixture.Plugin, [source, finding, sink, CancellationToken.None])!;
        Assert.Empty(fixture.Host.Imports);
        Assert.Equal("Review", (await fixture.Plugin.GetReviewAsync(Assert.Single(fixture.Plugin.ReviewKeys())))!.Decision);
    }

    [Fact]
    public async Task LiveSourceRegistrationStartsWorkerAndUnregistrationCancelsIt()
    {
        using var fixture = new Fixture(block: true);
        fixture.Host.AutoStartTasks = true;
        await fixture.AddAsync();
        await fixture.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.UnregisterAsync(fixture.Plugin).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Disposed.Task.IsCompletedSuccessfully);
        Assert.Empty(fixture.Host.Imports);
    }

    [Fact]
    public async Task ClosedCatalogRejectsStaleDraftAndDoesNotImport()
    {
        using var fixture = new Fixture(block: true);
        await fixture.AddAsync(); await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Host.CatalogPath = null;
        await fixture.Host.UnregisterAsync(fixture.Plugin);
        await fixture.Host.StopTasksAsync(fixture.Plugin).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(fixture.Host.Imports);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.AddAsync());
    }

    [Fact]
    public void PublicConstructorRequiresOnlyScopedServices()
    {
        var constructor = Assert.Single(typeof(PurchaseInboxPlugin).GetConstructors());
        Assert.Contains($"{SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration}.password", new PurchaseInboxPlugin(new Host(), new Host()).SecretPropertiesNames);
        Assert.True(typeof(IHasSecretProperties).IsAssignableFrom(typeof(PurchaseInboxPlugin)));
        Assert.Equal(new[] { typeof(ICatalogCollection), typeof(IFileFormatService), typeof(ITranslationService) },
            constructor.GetParameters().Select(parameter => parameter.ParameterType));
    }

    [Fact]
    public async Task UnwritableCatalogRejectsDraftWithoutLifecycleNotification()
    {
        using var fixture = new Fixture();
        fixture.Host.CatalogPath = null;
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fixture.AddAsync());
        Assert.Empty(fixture.Plugin.Snapshot().Select(source => source.Source));
        Assert.Empty(fixture.Host.Imports);
    }

    [Fact]
    public async Task CatalogSwitchUnregistersOldScopesAndRestoresMatchingSources()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        fixture.Host.CatalogPath = "other.catalog";
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fixture.AddAsync());
        await fixture.Host.UnregisterAsync(fixture.Plugin);
        await fixture.Host.RegisterAsync(fixture.Plugin);
        Assert.Empty(fixture.Plugin.Snapshot().Select(source => source.Source));
        fixture.Host.CatalogPath = "synthetic.catalog";
        await fixture.Host.RegisterAsync(fixture.Plugin);
        Assert.Equal(source.SourceId, Assert.Single(fixture.Plugin.Snapshot().Select(source => source.Source)).SourceId);
        await fixture.Host.StopTasksAsync(fixture.Plugin);
    }

    [Fact]
    public async Task FreshInstanceLoadsMovedCatalogCredentialsReviewsAndArtifacts()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.StopTasksAsync(fixture.Plugin);
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var review = (await fixture.Plugin.GetReviewAsync(key))!;
        await fixture.Plugin.DecideAsync(key, review with { Decision = "Dismissed", Seller = "Corrected seller" });
        var folder = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        var saved = JsonSerializer.Deserialize<PurchaseInboxSourceConfiguration>(folder.ConfigurationJson, JsonSerializerOptions.Web)!;
        var sink = new Import.ProtectedFindingSink(source.SourceId, (reference, value, _) =>
        { saved.Values[reference] = value; return Task.CompletedTask; });
        var code = await sink.StoreCodeAsync("code", "ABCDE-FGHIJ".AsMemory(), CancellationToken.None);
        var pdf = await sink.StorePdfAsync("pdf", Encoding.UTF8.GetBytes("synthetic PDF buffer"), CancellationToken.None);
        Assert.Equal(code, await sink.StoreCodeAsync("code", "ABCDE-FGHIJ".AsMemory(), CancellationToken.None));
        saved.Reviews[key] = saved.Reviews[key] with
        {
            Finding = review.Finding with
            {
                Documents = [new("pdf-hash", review.Finding.Message with { Type = DocumentType.Invoice, Disposition = Disposition.Import }, pdf)],
                Codes = [new("*****-FGHIJ", code)]
            }
        };
        fixture.Host.CatalogPath = "moved.catalog";
        fixture.Host.Folders["moved.catalog"] = new()
        {
            [source.SourceId] = folder with
            {
                ConfigurationJson = JsonSerializer.Serialize(saved, JsonSerializerOptions.Web)
            }
        };
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fixture.Host.StartTasksAsync(fresh);
        var restored = Assert.Single(fresh.Snapshot());
        Assert.Equal("moved.catalog", restored.CatalogPath);
        Assert.True(restored.Paused);
        Assert.True(restored.DestinationNeedsConfirmation);
        Assert.Equal("synthetic-password", await fresh.CredentialAsync(restored.Account, CancellationToken.None));
        Assert.Equal("Corrected seller", (await fresh.GetReviewAsync(key))!.Seller);
        Assert.Contains("bearer-secret", await fresh.RevealAsync(Assert.Single(review.LinkReferences)));
        Assert.Equal("ABCDE-FGHIJ", await fresh.RevealAsync(code));
        Assert.Equal("synthetic PDF buffer", Encoding.UTF8.GetString(Convert.FromBase64String((await fresh.RevealAsync(pdf))!)));
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.ScanNowAsync(source.SourceId));
        var approval = (await fresh.GetReviewAsync(key))! with { Decision = "Approved" };
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.DecideAsync(key, approval));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.pdf", SearchOption.AllDirectories));
        Assert.Single(fixture.Host.Imports);
        await fixture.Host.StopTasksAsync(fresh);
        var destination = Path.Combine(fixture.Root, "confirmed");
        Assert.False(Directory.Exists(destination));
        await fixture.Host.RebindAsync(fresh, source.SourceId, destination);
        await fresh.ConfirmDestinationAsync(source.SourceId, destination);
        Assert.True(Directory.Exists(destination));
        Assert.Empty(Directory.GetFileSystemEntries(destination));
        Assert.False(Assert.Single(fresh.Snapshot()).DestinationNeedsConfirmation);
        await fresh.DecideAsync(key, approval);
        var imported = Assert.Single(Directory.GetFiles(destination, "*.pdf", SearchOption.AllDirectories));
        Assert.Equal("synthetic PDF buffer", await File.ReadAllTextAsync(imported));
        Assert.Equal("moved.catalog", fixture.Host.Imports.Last().CatalogPath);

        var importCount = fixture.Host.Imports.Count;
        await File.WriteAllTextAsync(imported, "untrusted PDF buffer");
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.DecideAsync(key, approval));
        Assert.Equal("untrusted PDF buffer", await File.ReadAllTextAsync(imported));
        Assert.Equal(importCount, fixture.Host.Imports.Count);
        File.Delete(imported);
        await fresh.DecideAsync(key, approval);
        Assert.Equal("synthetic PDF buffer", await File.ReadAllTextAsync(imported));
        Assert.Equal(importCount + 1, fixture.Host.Imports.Count);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("cancelled")]
    [InlineData("catalog")]
    [InlineData("source")]
    public async Task FailedDestinationConfirmationPreservesConfirmationAndAvoidsFilesystemChanges(string failure)
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        fixture.Host.CatalogPath = "moved.catalog";
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        var destination = Path.Combine(fixture.Root, "confirmation-target");
        var before = fixture.Host.Folders["moved.catalog"][source.SourceId];
        using var cancellation = new CancellationTokenSource();
        if (failure == "file") await File.WriteAllTextAsync(destination, "keep");
        if (failure == "cancelled") cancellation.Cancel();
        if (failure == "catalog") fixture.Host.CatalogPath = "other.catalog";
        var id = failure == "source" ? "missing-source" : source.SourceId;

        if (failure == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fresh.ConfirmDestinationAsync(id, destination, cancellation.Token));
        else
            await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.ConfirmDestinationAsync(id, destination, cancellation.Token));

        var state = Assert.Single(fresh.Snapshot());
        Assert.True(state.DestinationNeedsConfirmation);
        Assert.Equal(source.DestinationFolder, state.Source.DestinationFolder);
        Assert.False(Directory.Exists(destination));
        if (failure == "file") Assert.Equal("keep", await File.ReadAllTextAsync(destination));
        else
        {
            Assert.False(File.Exists(destination));
            Assert.Equal(before, fixture.Host.Folders["moved.catalog"][source.SourceId]);
        }
        fixture.Host.CatalogPath = "moved.catalog";
        var reloaded = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(reloaded);
        Assert.True(Assert.Single(reloaded.Snapshot()).DestinationNeedsConfirmation);
    }

    [Fact]
    public async Task MovedCatalogRescanPreservesDismissalAndFindingIdentity()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Host.StartTasksAsync(fixture.Plugin);
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Host.StopTasksAsync(fixture.Plugin);
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var review = (await fixture.Plugin.GetReviewAsync(key))!;
        await fixture.Plugin.DecideAsync(key, review with { Decision = "Dismissed" });
        fixture.Host.CatalogPath = "moved.catalog";
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host, () => new Transport(fixture, false), Path.Combine(fixture.Root, "fresh-checkpoints"));
        await fixture.Host.RegisterAsync(fresh);
        var destination = Path.Combine(fixture.Root, "moved-invoices");
        await fixture.Host.RebindAsync(fresh, source.SourceId, destination);
        await fresh.ConfirmDestinationAsync(source.SourceId, destination);
        var state = Assert.Single(fresh.Snapshot());
        await fresh.UpdateAsync(source.SourceId, state.Account, state.Options with { Rescan = true });
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fresh.SourcesChanged += (_, _) =>
        {
            if (fresh.Snapshot().Any(s => s.Status.StartsWith("Up to date", StringComparison.Ordinal))) scanned.TrySetResult();
        };
        try
        {
            await fixture.Host.StartTasksAsync(fresh);
            await scanned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await fixture.Host.StopTasksAsync(fresh); }
        Assert.Equal(key, Assert.Single(fresh.ReviewKeys()));
        Assert.Equal("Dismissed", (await fresh.GetReviewAsync(key))!.Decision);
        Assert.Single(fixture.Host.Imports);
    }

    [Fact]
    public async Task DraftCredentialsAreMemoryOnlyAndCancelledSaveCleansThem()
    {
        using var fixture = new Fixture();
        var account = new ImapAccount("draft", "Draft", "imap.example.test", 993, ImapTlsMode.ImplicitTls, "user@example.test");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Plugin.ProtectAccountAsync(account, "password", cancelled.Token));
        Assert.Equal(0, fixture.Plugin.DraftCount);
        var saved = await fixture.Plugin.ProtectAccountAsync(account, "private-password", CancellationToken.None);
        Assert.Empty(fixture.Host.Folders);
        Assert.DoesNotContain("private-password", JsonSerializer.Serialize(saved));
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Plugin.CreateLiveSettings(
            "synthetic.catalog", null, account, new(), "private-password", cancelled.Token));
        await fixture.Plugin.RemoveSecretAsync(saved.SecretReference, CancellationToken.None);
        Assert.Equal(0, fixture.Plugin.DraftCount);
        Assert.Empty(fixture.Host.Folders);
        saved = await fixture.Plugin.ProtectAccountAsync(account, "password", CancellationToken.None);
        await fixture.Plugin.RemoveSecretAsync(saved.SecretReference, CancellationToken.None);
        Assert.Equal(0, fixture.Plugin.DraftCount);
    }

    [Fact]
    public async Task DifferentMachineRequiresDestinationConfirmationEvenAtSameCatalogPath()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        var folder = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        var state = JsonNode.Parse(folder.ConfigurationJson)!.AsObject();
        state["destinationMachine"] = Environment.MachineName + "-other";
        fixture.Host.Folders["synthetic.catalog"][source.SourceId] = folder with
        {
            ConfigurationJson = state.ToJsonString(JsonSerializerOptions.Web)
        };
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fixture.Host.StartTasksAsync(fresh);
        Assert.True(Assert.Single(fresh.Snapshot()).DestinationNeedsConfirmation);
        Assert.Empty(fixture.Host.Imports);
        await fixture.Host.StopTasksAsync(fresh);
    }

    [Fact]
    public async Task LockedCatalogFailsClosedWithoutReplacingState()
    {
        using var fixture = new Fixture();
        await fixture.AddAsync();
        var original = Assert.Single(fixture.Host.Folders["synthetic.catalog"].Values);
        fixture.Host.Locked = true;
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Host.RegisterAsync(fresh));
        Assert.Empty(fresh.Snapshot());
        Assert.Equal(original, Assert.Single(fixture.Host.Folders["synthetic.catalog"].Values));
    }

    [Fact]
    public async Task SellerMergesAreSourceScopedFlattenedAndRespectReviewDecisions()
    {
        using var fixture = new Fixture();
        var first = await fixture.AddAsync();
        var second = await fixture.AddAsync();
        var approved = SellerReview(first.SourceId, "approved");
        await fixture.Plugin.DecideAsync("approved", approved);
        var ids = fixture.Host.Imports.Last().Records.Select(r => r.Id).ToArray();
        await fixture.Plugin.DecideAsync("corrected", SellerReview(first.SourceId, "corrected") with { Seller = "Raw" });
        await fixture.Plugin.DecideAsync("dismissed", SellerReview(first.SourceId, "dismissed") with { Decision = "Dismissed" });
        await fixture.Plugin.DecideAsync("review", SellerReview(first.SourceId, "review") with { Decision = "Review" });
        await fixture.Plugin.DecideAsync("other", SellerReview(second.SourceId, "other"));
        var count = fixture.Host.Imports.Count;
        await fixture.Plugin.MergeSellersAsync(first.SourceId, " Raw ", " Intermediate ");
        await fixture.Plugin.MergeSellersAsync(first.SourceId, "Intermediate", "Canonical");
        Assert.Equal(count + 2, fixture.Host.Imports.Count);
        Assert.Equal(ids, fixture.Host.Imports.Last().Records.Select(r => r.Id));
        Assert.All(fixture.Host.Imports.Last().Records, r => Assert.Equal("p-Canonical", r.FolderSegments[1]));
        Assert.Equal("Dismissed", (await fixture.Plugin.GetReviewAsync("dismissed"))!.Decision);
        Assert.Equal("Review", (await fixture.Plugin.GetReviewAsync("review"))!.Decision);
        Assert.All(fixture.Host.Imports.Single(b => b.SourceId == second.SourceId).Records, r => Assert.Equal("p-Raw", r.FolderSegments[1]));
        Assert.All(fixture.Host.Imports.Single(b => b.Records[0].Id == "purchase:corrected").Records, r => Assert.Equal("p-Raw", r.FolderSegments[1]));

        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fresh.DecideAsync("future", SellerReview(first.SourceId, "future"));
        Assert.Equal("p-Canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        var incoming = SellerReview(first.SourceId, "incoming").Finding;
        incoming = incoming with { Documents = [], Message = incoming.Message with { Seller = "Raw" } };
        var receive = typeof(PurchaseInboxPlugin).GetMethod("ReceiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sink = new Import.ProtectedFindingSink(first.SourceId, (_, _, _) => Task.CompletedTask);
        await (Task)receive.Invoke(fresh, [fresh.Snapshot().Single(s => s.Source.SourceId == first.SourceId), incoming, sink, CancellationToken.None])!;
        Assert.Equal("p-Canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        var json = fixture.Host.Folders["synthetic.catalog"][first.SourceId].ConfigurationJson;
        using var state = JsonDocument.Parse(json);
        Assert.Equal("Canonical", state.RootElement.GetProperty("sellerAliases").GetProperty("Raw").GetString());
        await fresh.RemoveSourceAsync(first.SourceId);
        Assert.Contains("sellerAliases", fixture.Host.Folders["synthetic.catalog"][first.SourceId].ConfigurationJson);
        fixture.Host.CatalogPath = "moved.catalog";
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        var moved = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(moved);
        Assert.Equal("Approved", (await moved.GetReviewAsync("future"))!.Decision);
        Assert.Contains("Canonical", fixture.Host.Folders["moved.catalog"][first.SourceId].ConfigurationJson);
        // The remaining active source carries its own aliases across a catalog move.
        fixture.Host.CatalogPath = "synthetic.catalog";
        await fixture.Plugin.MergeSellersAsync(second.SourceId, "Raw", "Other canonical");
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        fixture.Host.CatalogPath = "moved.catalog";
        moved = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(moved);
        var destination = Path.Combine(fixture.Root, "moved");
        await fixture.Host.RebindAsync(moved, second.SourceId, destination);
        await moved.ConfirmDestinationAsync(second.SourceId, destination);
        await moved.DecideAsync("other", (await moved.GetReviewAsync("other"))!);
        Assert.Equal("p-Other canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
    }

    [Fact]
    public async Task SellerMergeFailuresCanRetryWithoutNewRecordIdentities()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Plugin.DecideAsync("one", SellerReview(source.SourceId, "one"));
        await fixture.Plugin.DecideAsync("two", SellerReview(source.SourceId, "two"));
        var original = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        fixture.Host.Locked = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Plugin.MergeSellersAsync(source.SourceId, "Raw", "Canonical"));
        Assert.Equal(original, fixture.Host.Folders["synthetic.catalog"][source.SourceId]);
        fixture.Host.Locked = false;
        await fixture.Plugin.DecideAsync("one", SellerReview(source.SourceId, "one"));
        Assert.Equal("p-Raw", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        fixture.Host.FailImportAt = fixture.Host.Imports.Count + 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Plugin.MergeSellersAsync(source.SourceId, "Raw", "Canonical"));
        fixture.Host.FailImportAt = null;
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fresh.MergeSellersAsync(source.SourceId, "Raw", "Canonical");
        Assert.All(fixture.Host.Imports.TakeLast(2), b => Assert.Equal("p-Canonical", b.Records[0].FolderSegments[1]));
        Assert.Equal(2, fixture.Host.Imports.SelectMany(b => b.Records).Select(r => r.Id).Distinct().Count());
        foreach (var pair in new[] { ("", "Target"), ("Raw", " "), ("Same", "Same"), ("Canonical", "Raw") })
            await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.MergeSellersAsync(source.SourceId, pair.Item1, pair.Item2));
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.MergeSellersAsync("missing", "Raw", "Target"));
    }

    [Fact]
    public async Task DomainRulesAreConfirmedScopedAndRespectExplicitEvidenceAndSharedExceptions()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        var other = await fixture.AddAsync();
        var unknown = DomainReview(source.SourceId, "unknown");
        await fixture.Plugin.DecideAsync("unknown", unknown);
        var ids = fixture.Host.Imports.Last().Records.Select(r => r.Id).ToArray();
        Assert.Equal("p-Unknown seller", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await fixture.Plugin.DecideAsync("other", DomainReview(other.SourceId, "other"));
        await fixture.Plugin.DecideAsync("exception", DomainReview(source.SourceId, "exception") with { Seller = "Individual" });
        var invoice = SellerReview(source.SourceId, "invoice");
        invoice = invoice with { Finding = invoice.Finding with { Provenance = unknown.Finding.Provenance } };
        await fixture.Plugin.DecideAsync("invoice", invoice);
        var message = unknown with { Finding = unknown.Finding with { Id = "message", PurchaseId = "message", Message = unknown.Finding.Message with { Seller = "Message seller" } } };
        await fixture.Plugin.DecideAsync("message", message);
        await fixture.Plugin.DecideAsync("waiting", DomainReview(source.SourceId, "waiting") with { Decision = "Review" });
        await fixture.Plugin.DecideAsync("dismissed", DomainReview(source.SourceId, "dismissed") with { Decision = "Dismissed" });
        var count = fixture.Host.Imports.Count;
        await fixture.Plugin.SetSenderDomainAsync(source.SourceId, " PAY.Example.test. ", "Merchant", false);
        Assert.Equal(count + 1, fixture.Host.Imports.Count);
        Assert.Equal(ids, fixture.Host.Imports.Last().Records.Select(r => r.Id));
        Assert.Equal("p-Merchant", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        var incoming = DomainReview(source.SourceId, "future").Finding;
        var receive = typeof(PurchaseInboxPlugin).GetMethod("ReceiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sink = new Import.ProtectedFindingSink(source.SourceId, (_, _, _) => Task.CompletedTask);
        await (Task)receive.Invoke(fresh, [fresh.Snapshot().Single(s => s.Source.SourceId == source.SourceId), incoming, sink, CancellationToken.None])!;
        Assert.Equal("p-Merchant", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        Assert.Equal("purchase:future", fixture.Host.Imports.Last().Records[0].Id);
        await fresh.DecideAsync("invoice", invoice);
        Assert.Equal("p-Raw", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await fresh.DecideAsync("message", message);
        Assert.Equal("p-Message seller", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", null, true);
        Assert.All(fixture.Host.Imports.TakeLast(2), b => Assert.Equal("p-Unknown seller", b.Records[0].FolderSegments[1]));
        fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        Assert.Contains("shared / excluded", fresh.SenderDomainRules(source.SourceId));
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.SetSenderDomainAsync(source.SourceId, "PAY.EXAMPLE.TEST", "Blanket", false));
        await fresh.DecideAsync("future-shared", DomainReview(source.SourceId, "future-shared"));
        Assert.Equal("p-Unknown seller", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await fresh.DecideAsync("exception", (await fresh.GetReviewAsync("exception"))!);
        Assert.Equal("p-Individual", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await fresh.DecideAsync("other", (await fresh.GetReviewAsync("other"))!);
        Assert.Equal("p-Unknown seller", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", null, false);
        await fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", "", false);
        Assert.All(fixture.Host.Imports.TakeLast(3), b => Assert.Equal("p-pay_example_test", b.Records[0].FolderSegments[1]));
        Assert.Equal("Review", (await fresh.GetReviewAsync("waiting"))!.Decision);
        Assert.Equal("Dismissed", (await fresh.GetReviewAsync("dismissed"))!.Decision);
    }

    [Fact]
    public async Task DomainRuleStorageAndImportFailuresRetryWithStableIds()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Plugin.DecideAsync("one", DomainReview(source.SourceId, "one"));
        await fixture.Plugin.DecideAsync("two", DomainReview(source.SourceId, "two"));
        var original = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        fixture.Host.Locked = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Plugin.SetSenderDomainAsync(source.SourceId, "pay.example.test", "Merchant", false));
        Assert.Equal(original, fixture.Host.Folders["synthetic.catalog"][source.SourceId]);
        Assert.Equal("", fixture.Plugin.SenderDomainRules(source.SourceId));
        fixture.Host.Locked = false;
        fixture.Host.FailImportAt = fixture.Host.Imports.Count + 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Plugin.SetSenderDomainAsync(source.SourceId, "pay.example.test", "Merchant", false));
        fixture.Host.FailImportAt = null;
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", "Merchant", false);
        Assert.All(fixture.Host.Imports.TakeLast(2), b => Assert.Equal("p-Merchant", b.Records[0].FolderSegments[1]));
        fixture.Host.FailImportAt = fixture.Host.Imports.Count + 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", null, true));
        fixture.Host.FailImportAt = null;
        fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", null, true);
        Assert.All(fixture.Host.Imports.TakeLast(2), b => Assert.Equal("p-Unknown seller", b.Records[0].FolderSegments[1]));
        Assert.Equal(2, fixture.Host.Imports.SelectMany(b => b.Records).Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public async Task SellerAliasesRemainCaseInsensitiveAfterReloadAndRejectConflictsAndCycles()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Plugin.MergeSellersAsync(source.SourceId, "raw", "Middle");
        var fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await fixture.Host.RegisterAsync(fresh);
        await fresh.MergeSellersAsync(source.SourceId, "MIDDLE", "Canonical");
        await fresh.DecideAsync("one", SellerReview(source.SourceId, "one"));
        Assert.Equal("p-Canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.MergeSellersAsync(source.SourceId, "CANONICAL", "RAW"));
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.MergeSellersAsync(source.SourceId, "Same", "SAME"));
        var folder = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        var json = folder.ConfigurationJson;
        // Deliberately corrupt the persisted map with conflicting case variants.
        json = json.Replace("\"raw\":\"Canonical\"", "\"raw\":\"Canonical\",\"RAW\":\"Different\"");
        fixture.Host.Folders["synthetic.catalog"][source.SourceId] = folder with
        { ConfigurationJson = json };
        fresh = new PurchaseInboxPlugin(fixture.Host, fixture.Host);
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fixture.Host.RegisterAsync(fresh));
        Assert.Empty(fresh.Snapshot());
    }

    private static ReviewItem DomainReview(string sourceId, string id)
    {
        var review = SellerReview(sourceId, id);
        return review with
        {
            Finding = review.Finding with
            {
                Documents = [],
                Message = review.Finding.Message with { Seller = null },
                Provenance = review.Finding.Provenance with { SenderDomain = "pay.example.test" },
                Links = [new(LinkType.Irrelevant, "publisher.test", false)]
            }
        };
    }

    private static ReviewItem SellerReview(string sourceId, string id)
    {
        var message = new Classification(DocumentType.Invoice, Disposition.Import, 1,
            "Message seller", "Product", id, id, "EUR", 20, []);
        return new ReviewItem(sourceId, new PurchaseFinding(id, id,
            new("account", sourceId, "INBOX", 1, 1, DateTimeOffset.UtcNow, id), message,
            [new(id, message with { Seller = "Raw" }, null)], [], []), [])
        { Decision = "Approved" };
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "purchase-tests-" + Guid.NewGuid().ToString("N"));
        public Host Host { get; } = new();
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TransportRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PurchaseInboxPlugin Plugin { get; }
        public Fixture(bool block = false)
        {
            Plugin = new(Host, Host, () => new Transport(this, block), Path.Combine(Root, "checkpoints"));
        }
        public async Task<PurchaseSourceConfiguration> AddAsync()
        {
            const string catalogPath = "synthetic.catalog";
            var account = new ImapAccount("synthetic-account", "Test account", "imap.example.test", 993,
                ImapTlsMode.ImplicitTls, "test@example.test");
            var settings = Plugin.CreateLiveSettings(catalogPath, "parent", account, new(), "synthetic-password", CancellationToken.None);
            var configurationJson = PurchaseLiveSourceTests.SerializeSettings(settings);
            var id = JsonSerializer.Deserialize<PurchaseInboxSourceConfiguration>(configurationJson, JsonSerializerOptions.Web)!.SourceId!;
            var destination = Path.Combine(Root, "invoices");
            Directory.CreateDirectory(destination);
            if (!Host.Folders.TryGetValue(catalogPath, out var folders))
            {
                Host.Folders[catalogPath] = folders = [];
            }

            folders.Add(id, new TestFolder(id, "parent", "Purchases", destination,
                configurationJson));
            await Host.RegisterAsync(Plugin);
            return Plugin.Snapshot().Single(entry => entry.Source.SourceId == id).Source;
        }
        public void Dispose()
        {
            Task.Run(Host.StopTasksAsync).GetAwaiter().GetResult();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }
        }
    }
    private sealed class Transport(Fixture fixture, bool block) : IMailTransport
    {
        private static readonly byte[] Mail = Encoding.UTF8.GetBytes("From: seller@example.test\r\nTo: test@example.test\r\nDate: Mon, 01 Jan 2018 12:00:00 +0000\r\nMessage-Id: <purchase@example.test>\r\nSubject: Invoice\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nInvoice number: INV-123\r\nOrder number: ORD-123\r\nSeller: Example Software\r\nProduct: Synthetic Editor\r\nTotal: EUR 20.00\r\nPayment received\r\nDownload your software: https://example.test/download?token=bearer-secret\r\n");
        public async Task ConnectAsync(ImapAccount account, string credential, CancellationToken token)
        {
            fixture.Connected.TrySetResult();
            if (block) await Task.Delay(Timeout.Infinite, token);
        }
        public Task<IReadOnlyList<MailFolderInfo>> ListFoldersAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<MailFolderInfo>>([new("INBOX", "Inbox", true)]);
        public Task<FolderSnapshot> OpenReadOnlyAsync(string folder, CancellationToken token) => Task.FromResult(new FolderSnapshot(1, 1));
        public Task<IReadOnlyList<MessageHeader>> FetchHeadersAsync(uint first, uint last, int maximumHeaderBytes, CancellationToken token)
            => Task.FromResult<IReadOnlyList<MessageHeader>>([new(1, (uint)Mail.Length, new(2018, 1, 1, 12, 0, 0, TimeSpan.Zero), "seller@example.test", "Invoice", "<purchase@example.test>", false)]);
        public Task<byte[]> FetchMessageAsync(uint uid, int maximumBytes, CancellationToken token) { fixture.TransportRead.TrySetResult(); return Task.FromResult(Mail); }
        public ValueTask DisposeAsync() { fixture.Disposed.TrySetResult(); return ValueTask.CompletedTask; }
    }
    private sealed record TestFolder(string Id, string? ParentId, string Label, string Destination,
        string ConfigurationJson);

    private sealed record ImportBatch(string CatalogPath, string SourceId, string? CatalogParentId, List<ImportedRecord> Records);

    private sealed record ImportedRecord(string Id, IReadOnlyList<string> FolderSegments, string Name, string? FilePath,
        IReadOnlyDictionary<string, object?> Properties);

    private sealed record ScopedToken(string CatalogPath, string SourceId, Host Host) : ILiveSourceWriter
    {
        public Task UpsertAsync(CatalogItem record, CancellationToken cancellationToken = default) => Host.UpsertAsync(this, record, cancellationToken);
        public Task DeleteAsync(string sourceRecordId, CancellationToken cancellationToken = default) => Host.DeleteAsync(this, sourceRecordId, cancellationToken);
    }

    private sealed class Host : ICatalogCollection, ICatalog, ICatalogItemsCollection, IFileFormatService
    {
        public string Id => "test";
        public ICatalog Active => this;
        public ICatalog CreateTemporary() => throw new NotSupportedException();
        public ICatalogItemsCollection Items => this;
        public SkyCD.SDK.Properties.PropertiesCollection Properties { get; } = new();
        public Task SaveAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        ICatalog? ICatalogQueryableCollection<ICatalog>.FindById(string id) => id == Id ? this : null;
        Type IQueryable.ElementType => typeof(CatalogItem);
        System.Linq.Expressions.Expression IQueryable.Expression => QueryDocuments().Expression;
        IQueryProvider IQueryable.Provider => QueryDocuments().Provider;
        IEnumerator<ICatalog> IEnumerable<ICatalog>.GetEnumerator() => ((IEnumerable<ICatalog>)new ICatalog[] { this }).GetEnumerator();
        IEnumerator<CatalogItem> IEnumerable<CatalogItem>.GetEnumerator() => QueryDocuments().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => QueryDocuments().GetEnumerator();
        public void Dispose() { }

        public string? CurrentCatalogFilePath => OpenedCatalogPath;
        public IReadOnlyList<FileFormatDescriptor> ReadableFormats => [];
        public IReadOnlyList<FileFormatDescriptor> WritableFormats => [];
        public IReadOnlyList<FileFormatDescriptor> ExportOnlyFormats => [];
        public string? DefaultWritingFormatId => null;
        public string? DefaultExportFormatId => null;
        public IFileReader GetReader(string fileName) => throw new NotSupportedException();
        public IFileWriter GetWriter(string formatId) => throw new NotSupportedException();

        private readonly Dictionary<PurchaseInboxPlugin, List<ScopedToken>> registrations = [];
        private readonly Dictionary<ScopedToken, IReadOnlyList<IBackgroundTask>> backgroundTasks = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<ScopedToken, IAsyncDisposable[]> tasks = new(ReferenceEqualityComparer.Instance);
        public bool AutoStartTasks { get; set; }
        private readonly HashSet<ScopedToken> tokens = new(ReferenceEqualityComparer.Instance);
        public string? CatalogPath { get; set; } = "synthetic.catalog";
        public string? OpenedCatalogPath => CatalogPath;
        public Dictionary<string, Dictionary<string, TestFolder>> Folders { get; } = [];
        public bool Locked { get; set; }
        public int? FailImportAt { get; set; }
        public List<ImportBatch> Imports { get; } = [];
        public TaskCompletionSource Imported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RegisterAsync(PurchaseInboxPlugin plugin)
        {
            if (Locked)
            {
                throw new InvalidOperationException("Locked catalog");
            }

            if (CatalogPath is not { } path || !Folders.TryGetValue(path, out var folders))
            {
                return;
            }

            if (!registrations.TryGetValue(plugin, out var registered))
            {
                registrations[plugin] = registered = [];
            }

            foreach (var folder in folders.Values.ToArray())
            {
                if (registered.Any(token => token.CatalogPath == path && token.SourceId == folder.Id))
                {
                    continue;
                }

                var token = new ScopedToken(path, folder.Id, this);
                var properties = new Dictionary<string, object?> { [SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration] = JsonSerializer.Deserialize<PurchaseInboxSourceConfiguration>(folder.ConfigurationJson, JsonSerializerOptions.Web) };
                properties["skycd.live_source_root"] = folder.Destination;
                tokens.Add(token);
                try
                {
                    var record = new CatalogItem(folder.Id, folder.Label, CatalogItemKind.Folder)
                    {
                        ParentId = folder.ParentId,
                        SourceType = Assert.Single(plugin.SupportedFolderTypes),
                        Properties = new SkyCD.SDK.Properties.PropertiesCollection(properties)
                    };
                    await plugin.RegisterAsync(record, token, CancellationToken.None);
                    backgroundTasks.Add(token, plugin.CreateBackgroundTasks(record, token));
                    registered.Add(token);
                    if (AutoStartTasks)
                    {
                        await StartTasksAsync(plugin);
                    }
                }
                catch
                {
                    tokens.Remove(token);
                    throw;
                }
            }
        }

        public async Task UnregisterAsync(PurchaseInboxPlugin plugin)
        {
            if (registrations.Remove(plugin, out var registered))
            {
                foreach (var token in registered)
                {
                    await StopTasksAsync(token);
                    backgroundTasks.Remove(token);
                    tokens.Remove(token);
                    await plugin.UnregisterAsync(token, CancellationToken.None);
                }
            }
        }

        public async Task StartTasksAsync(PurchaseInboxPlugin plugin)
        {
            if (!registrations.TryGetValue(plugin, out var registered)) return;
            foreach (var token in registered)
            {
                if (!tasks.ContainsKey(token))
                {
                    tasks.Add(token, await Task.WhenAll(backgroundTasks[token]
                        .Select(task => TestBackgroundTasks.AttachAsync(task))));
                }
            }
        }

        public async Task StopTasksAsync(PurchaseInboxPlugin plugin)
        {
            if (!registrations.TryGetValue(plugin, out var registered)) return;
            foreach (var token in registered)
            {
                await StopTasksAsync(token);
            }
        }

        private async Task StopTasksAsync(ScopedToken token)
        {
            if (!tasks.Remove(token, out var attached)) return;
            foreach (var registration in attached)
            {
                await registration.DisposeAsync();
            }
        }

        public async Task StopTasksAsync()
        {
            foreach (var plugin in registrations.Keys.ToArray())
            {
                await UnregisterAsync(plugin);
            }
        }

        public async Task RebindAsync(PurchaseInboxPlugin plugin, string id, string destination)
        {
            Directory.CreateDirectory(destination);
            await UnregisterAsync(plugin);
            var folders = Folders[CatalogPath!];
            folders[id] = folders[id] with { Destination = destination };
            await RegisterAsync(plugin);
        }

        public Task UpsertAsync(ILiveSourceWriter token, CatalogItem record, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scope = Assert.IsType<ScopedToken>(token);
            Assert.Contains(scope, tokens);
            Assert.Equal(CatalogPath, scope.CatalogPath);
            var folders = Folders[scope.CatalogPath];
            var folder = folders[scope.SourceId];
            if (Locked)
            {
                throw new InvalidOperationException("Locked catalog");
            }

            if (record.Kind == CatalogItemKind.Folder)
            {
                Assert.Equal(folder.Id, record.Id);
                var configuration = JsonNode.Parse(folder.ConfigurationJson)!.AsObject();
                foreach (var (key, value) in Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(record.Properties[SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration]))
                {
                    if (value is null)
                        configuration.Remove(key);
                    else
                        configuration[key] = JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web);
                }
                folders[folder.Id] = folder with { ConfigurationJson = configuration.ToJsonString(JsonSerializerOptions.Web) };
                if (Imports.Count != 0)
                {
                    Imported.TrySetResult();
                }
                return Task.CompletedTask;
            }

            if (record.Id.StartsWith("purchase:", StringComparison.Ordinal))
            {
                if (Imports.Count + 1 == FailImportAt)
                {
                    throw new InvalidOperationException("Synthetic import failure");
                }

                Imports.Add(new ImportBatch(scope.CatalogPath, scope.SourceId, folder.ParentId, []));
            }

            var batch = Imports.Last();
            Assert.Equal(scope.SourceId, batch.SourceId);
            var segments = record.SourceFilePath is { } file
                ? Path.GetRelativePath(folder.Destination, file).Split(Path.DirectorySeparatorChar)
                : record.Path!.Split('/');
            batch.Records.Add(new ImportedRecord(record.Id, segments[..^1], record.Name, record.SourceFilePath, record.Properties));
            return Task.CompletedTask;
        }

        public System.Linq.IQueryable<CatalogItem> QueryDocuments() => throw new System.NotSupportedException();

        public IAsyncEnumerable<CatalogItem> GetAll(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ReplaceAsync(IAsyncEnumerable<CatalogItem> documents, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(ILiveSourceWriter token, string sourceRecordId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
