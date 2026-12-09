using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Views;
using SkyCD.SDK.Capabilities.Catalog;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.SDK.Capabilities;
using SkyCD.SDK.Services;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Tests;

public sealed class PurchaseIntegrationTests
{
    [Fact]
    public void SetupDefaultsToAllTimeAndDoesNotPersistAnything()
    {
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        using var fixture = new Fixture();
        using var view = new PurchaseSetupView(fixture.Plugin, "synthetic.catalog", "parent");
        var options = view.GetOptions(DateTimeOffset.UtcNow);
        Assert.Null(options.From);
        Assert.Equal(new[] { "INBOX" }, options.Folders);
        Assert.False(options.CollectCodes);
        Assert.Empty(fixture.Host.Folders);
        Assert.Equal(0, fixture.Plugin.DraftCount);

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
        await fixture.Plugin.ActivateAsync();
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync();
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
        var retained = Assert.Single(fixture.Host.Folders["synthetic.catalog"].Values).Properties[PurchaseInboxPlugin.StateProperty];
        Assert.DoesNotContain("synthetic-password", retained);
        Assert.Contains("bearer-secret", await fixture.Plugin.RevealAsync(protectedLink));
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.ActivateAsync();
        Assert.Empty(fresh.Snapshot().Select(source => source.Source));
        Assert.Empty(fresh.Accounts());
        Assert.Single(fresh.ReviewKeys());
        Assert.Contains("bearer-secret", await fresh.RevealAsync(protectedLink));
        await fresh.DeactivateAsync();
    }

    [Fact]
    public async Task ApprovedCorrectionsKeepRecordIdentityAndUpdatePlacement()
    {
        using var fixture = new Fixture();
        await fixture.AddAsync();
        await fixture.Plugin.ActivateAsync();
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync();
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
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
        await fresh.DecideAsync(key, (await fresh.GetReviewAsync(key))!);
        Assert.Equal(updated.Records.Select(record => record.Id), fixture.Host.Imports.Last().Records.Select(record => record.Id));
        Assert.All(fixture.Host.Imports.Last().Records, record => Assert.Equal(updated.Records[0].FolderSegments, record.FolderSegments));
        await fresh.DeactivateAsync();
    }

    [Fact]
    public async Task DismissalAndCorrectionsSurviveRestartAndRescan()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Plugin.ActivateAsync();
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync();
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var item = (await fixture.Plugin.GetReviewAsync(key))!;
        await fixture.Plugin.DecideAsync(key, item with { Decision = "Dismissed", Seller = "Corrected seller", Product = "Corrected product" });
        var restored = (await fixture.Plugin.GetReviewAsync(key))!;
        Assert.Equal("Dismissed", restored.Decision); Assert.Equal("Corrected seller", restored.Seller);
        var state = Assert.Single(fixture.Plugin.Snapshot());
        await fixture.Plugin.UpdateAsync(source.SourceId, state.Account, state.Options with { Rescan = true });
        await fixture.Plugin.ActivateAsync();
        await fixture.TransportRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync();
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
    public async Task DisableCancelsWorkerBeforeReturning()
    {
        using var fixture = new Fixture(block: true);
        await fixture.AddAsync();
        await fixture.Plugin.ActivateAsync();
        await fixture.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Disposed.Task.IsCompletedSuccessfully);
        Assert.Empty(fixture.Host.Imports);
    }

    [Fact]
    public async Task ClosedCatalogRejectsStaleDraftAndDoesNotImport()
    {
        using var fixture = new Fixture(block: true);
        await fixture.AddAsync(); await fixture.Plugin.ActivateAsync();
        await fixture.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Host.CatalogPath = null;
        fixture.Plugin.OnCatalogLifecycle(CatalogLifecycle.Closed, null);
        await fixture.Plugin.DeactivateAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(fixture.Host.Imports);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.AddAsync());
    }

    [Fact]
    public void PublicConstructorRequiresOnlyScopedServices()
    {
        var constructor = Assert.Single(typeof(PurchaseInboxPlugin).GetConstructors());
        Assert.Contains(PurchaseInboxPlugin.StateProperty, new PurchaseInboxPlugin(new Host()).SecretPropertiesNames);
        Assert.True(typeof(IHasSecretProperties).IsAssignableFrom(typeof(PurchaseInboxPlugin)));
        Assert.Equal(new[] { typeof(ICatalogService) },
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
    public async Task CatalogSwitchRequiresExplicitLifecycleAndRestoresMatchingSources()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        fixture.Host.CatalogPath = "other.catalog";
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fixture.AddAsync());
        fixture.Plugin.OnCatalogLifecycle(CatalogLifecycle.Opened, "other.catalog");
        Assert.Empty(fixture.Plugin.Snapshot().Select(source => source.Source));
        fixture.Host.CatalogPath = "synthetic.catalog";
        fixture.Plugin.OnCatalogLifecycle(CatalogLifecycle.Opened, "synthetic.catalog");
        Assert.Equal(source.SourceId, Assert.Single(fixture.Plugin.Snapshot().Select(source => source.Source)).SourceId);
        await fixture.Plugin.DeactivateAsync();
    }

    [Fact]
    public async Task FreshInstanceLoadsMovedCatalogCredentialsReviewsAndArtifacts()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Plugin.ActivateAsync();
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync();
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var review = (await fixture.Plugin.GetReviewAsync(key))!;
        await fixture.Plugin.DecideAsync(key, review with { Decision = "Dismissed", Seller = "Corrected seller" });
        var folder = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        var saved = JsonSerializer.Deserialize<PersistedState>(folder.Properties[PurchaseInboxPlugin.StateProperty])!;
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
                Properties = new Dictionary<string, string>
                { [PurchaseInboxPlugin.StateProperty] = JsonSerializer.Serialize(saved) }
            }
        };
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.ActivateAsync();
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
        await fresh.DeactivateAsync();
        var destination = Path.Combine(fixture.Root, "confirmed");
        Assert.False(Directory.Exists(destination));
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
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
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
        var reloaded = new PurchaseInboxPlugin(fixture.Host);
        await reloaded.LoadAsync();
        Assert.True(Assert.Single(reloaded.Snapshot()).DestinationNeedsConfirmation);
    }

    [Fact]
    public async Task MovedCatalogRescanPreservesDismissalAndFindingIdentity()
    {
        using var fixture = new Fixture();
        var source = await fixture.AddAsync();
        await fixture.Plugin.ActivateAsync();
        await fixture.Host.Imported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Plugin.DeactivateAsync();
        var key = Assert.Single(fixture.Plugin.ReviewKeys());
        var review = (await fixture.Plugin.GetReviewAsync(key))!;
        await fixture.Plugin.DecideAsync(key, review with { Decision = "Dismissed" });
        fixture.Host.CatalogPath = "moved.catalog";
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        var fresh = new PurchaseInboxPlugin(fixture.Host, () => new Transport(fixture, false), Path.Combine(fixture.Root, "fresh-checkpoints"));
        await fresh.LoadAsync();
        await fresh.ConfirmDestinationAsync(source.SourceId, Path.Combine(fixture.Root, "moved-invoices"));
        var state = Assert.Single(fresh.Snapshot());
        await fresh.UpdateAsync(source.SourceId, state.Account, state.Options with { Rescan = true });
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fresh.SourcesChanged += (_, _) =>
        {
            if (fresh.Snapshot().Any(s => s.Status.StartsWith("Up to date", StringComparison.Ordinal))) scanned.TrySetResult();
        };
        try
        {
            await fresh.ActivateAsync();
            await scanned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await fresh.DeactivateAsync(); }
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
        var setup = new PurchaseSource(new("", "imap", "Draft", "", "Purchase Inbox", "Draft"), "synthetic.catalog", null, saved, new());
        var json = JsonSerializer.Serialize(setup);
        Assert.DoesNotContain("private-password", json);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Plugin.AddSourceAsync(
            new("imap", "Draft", fixture.Root, "Purchase Inbox", "Draft") { Settings = new Dictionary<string, string?> { ["purchase.setup"] = json } }, cancelled.Token));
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
        var state = JsonSerializer.Deserialize<PersistedState>(folder.Properties[PurchaseInboxPlugin.StateProperty])!;
        state = state with { Source = state.Source with { DestinationMachine = Environment.MachineName + "-other" } };
        fixture.Host.Folders["synthetic.catalog"][source.SourceId] = folder with
        {
            Properties = new Dictionary<string, string>
            { [PurchaseInboxPlugin.StateProperty] = JsonSerializer.Serialize(state) }
        };
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.ActivateAsync();
        Assert.True(Assert.Single(fresh.Snapshot()).DestinationNeedsConfirmation);
        Assert.Empty(fixture.Host.Imports);
        await fresh.DeactivateAsync();
    }

    [Fact]
    public async Task LockedCatalogFailsClosedWithoutReplacingState()
    {
        using var fixture = new Fixture();
        await fixture.AddAsync();
        var original = Assert.Single(fixture.Host.Folders["synthetic.catalog"].Values);
        fixture.Host.Locked = true;
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.LoadAsync());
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

        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
        await fresh.DecideAsync("future", SellerReview(first.SourceId, "future"));
        Assert.Equal("p-Canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        var incoming = SellerReview(first.SourceId, "incoming").Finding;
        incoming = incoming with { Documents = [], Message = incoming.Message with { Seller = "Raw" } };
        var receive = typeof(PurchaseInboxPlugin).GetMethod("ReceiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sink = new Import.ProtectedFindingSink(first.SourceId, (_, _, _) => Task.CompletedTask);
        await (Task)receive.Invoke(fresh, [fresh.Snapshot().Single(s => s.Source.SourceId == first.SourceId), incoming, sink, CancellationToken.None])!;
        Assert.Equal("p-Canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        var json = fixture.Host.Folders["synthetic.catalog"][first.SourceId].Properties[PurchaseInboxPlugin.StateProperty];
        using var state = JsonDocument.Parse(json);
        Assert.Equal("Canonical", state.RootElement.GetProperty("SellerAliases").GetProperty("Raw").GetString());
        await fresh.RemoveSourceAsync(first.SourceId);
        Assert.Contains("SellerAliases", fixture.Host.Folders["synthetic.catalog"][first.SourceId].Properties[PurchaseInboxPlugin.StateProperty]);
        fixture.Host.CatalogPath = "moved.catalog";
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        var moved = new PurchaseInboxPlugin(fixture.Host);
        await moved.LoadAsync();
        Assert.Equal("Approved", (await moved.GetReviewAsync("future"))!.Decision);
        Assert.Contains("Canonical", fixture.Host.Folders["moved.catalog"][first.SourceId].Properties[PurchaseInboxPlugin.StateProperty]);
        // The remaining active source carries its own aliases across a catalog move.
        fixture.Host.CatalogPath = "synthetic.catalog";
        await fixture.Plugin.MergeSellersAsync(second.SourceId, "Raw", "Other canonical");
        fixture.Host.Folders["moved.catalog"] = new(fixture.Host.Folders["synthetic.catalog"]);
        fixture.Host.CatalogPath = "moved.catalog";
        moved = new PurchaseInboxPlugin(fixture.Host);
        await moved.LoadAsync();
        await moved.ConfirmDestinationAsync(second.SourceId, Path.Combine(fixture.Root, "moved"));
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
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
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
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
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
        fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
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
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
        await fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", "Merchant", false);
        Assert.All(fixture.Host.Imports.TakeLast(2), b => Assert.Equal("p-Merchant", b.Records[0].FolderSegments[1]));
        fixture.Host.FailImportAt = fixture.Host.Imports.Count + 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.SetSenderDomainAsync(source.SourceId, "pay.example.test", null, true));
        fixture.Host.FailImportAt = null;
        fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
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
        var fresh = new PurchaseInboxPlugin(fixture.Host);
        await fresh.LoadAsync();
        await fresh.MergeSellersAsync(source.SourceId, "MIDDLE", "Canonical");
        await fresh.DecideAsync("one", SellerReview(source.SourceId, "one"));
        Assert.Equal("p-Canonical", fixture.Host.Imports.Last().Records[0].FolderSegments[1]);
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.MergeSellersAsync(source.SourceId, "CANONICAL", "RAW"));
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.MergeSellersAsync(source.SourceId, "Same", "SAME"));
        var folder = fixture.Host.Folders["synthetic.catalog"][source.SourceId];
        var json = folder.Properties[PurchaseInboxPlugin.StateProperty];
        // Deliberately corrupt the persisted map with conflicting case variants.
        json = json.Replace("\"raw\":\"Canonical\"", "\"raw\":\"Canonical\",\"RAW\":\"Different\"");
        fixture.Host.Folders["synthetic.catalog"][source.SourceId] = folder with
        { Properties = new Dictionary<string, string> { [PurchaseInboxPlugin.StateProperty] = json } };
        fresh = new PurchaseInboxPlugin(fixture.Host);
        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => fresh.LoadAsync());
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

    private sealed record PersistedState(PurchaseSource Source, string Credential,
        Dictionary<string, string> Values, Dictionary<string, ReviewItem> Reviews);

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
            Plugin = new(Host, () => new Transport(this, block), Path.Combine(Root, "checkpoints"));
        }
        public async Task<SourceConfiguration> AddAsync()
        {
            var account = await Plugin.ProtectAccountAsync(new("synthetic-account", "Test account", "imap.example.test", 993, ImapTlsMode.ImplicitTls, "test@example.test"), "synthetic-password", CancellationToken.None);
            var setup = new PurchaseSource(new("", "imap", "Test account", "", "Purchase Inbox", "Purchases"), "synthetic.catalog", "parent", account, new());
            return await Plugin.AddSourceAsync(new("imap", "Test account", Path.Combine(Root, "invoices"), "Purchase Inbox", "Purchases")
            { Settings = new Dictionary<string, string?> { ["purchase.setup"] = JsonSerializer.Serialize(setup) } });
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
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
    private sealed class Host : ISourceRecordImporter
    {
        public string? CatalogPath { get; set; } = "synthetic.catalog";
        public Dictionary<string, Dictionary<string, SourceFolderState>> Folders { get; } = [];
        public bool Locked { get; set; }
        public Task<IReadOnlyList<SourceFolderState>> ReadFoldersAsync(string catalogPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(CatalogPath, catalogPath);
            if (Locked) throw new InvalidOperationException("Locked catalog");
            return Task.FromResult<IReadOnlyList<SourceFolderState>>(Folders.GetValueOrDefault(catalogPath)?.Values.ToArray() ?? []);
        }
        public Task SaveFolderAsync(string catalogPath, SourceFolderState folder, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(CatalogPath, catalogPath);
            if (Locked) throw new InvalidOperationException("Locked catalog");
            if (!Folders.TryGetValue(catalogPath, out var folders)) Folders[catalogPath] = folders = [];
            folders[folder.SourceId] = folder;
            return Task.CompletedTask;
        }
        public int? FailImportAt { get; set; }
        public List<SourceRecordImport> Imports { get; } = [];
        public TaskCompletionSource Imported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ImportAsync(SourceRecordImport batch, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotNull(CatalogPath); Assert.Equal(CatalogPath, batch.CatalogPath);
            if (Imports.Count + 1 == FailImportAt) throw new InvalidOperationException("Synthetic import failure");
            Imports.Add(batch); Imported.TrySetResult(); return Task.CompletedTask;
        }
    }
}
