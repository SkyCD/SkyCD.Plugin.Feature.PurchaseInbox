using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.SDK.Capabilities.Catalog;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.SDK.Services;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Tests;

public sealed class PurchaseLiveSourceTests
{
    [Fact]
    public async Task PurchaseSettingsAreOnlyPersistedThroughTheRegisteredFolderToken()
    {
        var catalog = new TestCatalog();
        var plugin = new PurchaseInboxPlugin(catalog);
        var source = Assert.IsAssignableFrom<ILiveSource>(plugin);
        var folderType = Assert.Single(source.SupportedFolderTypes);
        var account = new ImapAccount("test", "Purchases", "imap.example.test", 993,
            ImapTlsMode.ImplicitTls, "purchases@example.test");
        var settings = plugin.CreateLiveSettings(catalog.OpenedCatalogPath, "parent", account,
            new ScanOptions { Folders = ["INBOX"] }, "test-app-password", CancellationToken.None);
        Assert.Empty(plugin.Snapshot());
        Assert.Empty(catalog.Writes);
        Assert.Contains(PurchaseInboxPlugin.StateProperty, plugin.SecretPropertiesNames);

        var destination = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "purchase-integration"));
        var properties = settings.ToDictionary(entry => entry.Key, entry => (object?)entry.Value);
        properties["skycd.live_source_root"] = destination;
        var folder = new CatalogRecord("registered-folder", "Receipts", CatalogRecordKind.Folder)
        {
            ParentId = "parent",
            SourceType = folderType,
            Properties = properties
        };
        var token = new TestToken();
        await source.RegisterAsync(folder, token, CancellationToken.None);
        var registered = Assert.Single(plugin.Snapshot());
        Assert.Equal(destination, registered.Source.DestinationFolder);
        Assert.Equal("Receipts", registered.Source.Label);
        Assert.Equal("test-app-password", await plugin.CredentialAsync(registered.Account, CancellationToken.None));

        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => plugin.ConfirmDestinationAsync(
            registered.Source.SourceId, Path.Combine(destination, "different")));
        Assert.Empty(catalog.Writes);

        await plugin.PauseAsync(registered.Source.SourceId, true);
        var (writtenToken, writtenFolder) = Assert.Single(catalog.Writes);
        Assert.Same(token, writtenToken);
        Assert.Equal(folder.Id, writtenFolder.Id);
        Assert.Equal(CatalogRecordKind.Folder, writtenFolder.Kind);
        Assert.Single(writtenFolder.Properties);

        await source.UnregisterAsync(token, CancellationToken.None);
        Assert.Empty(plugin.Snapshot());
        Assert.Single(catalog.Writes);
    }

    private sealed class TestToken : ICatalogMediaToken;

    private sealed class TestCatalog : ICatalogService
    {
        public string OpenedCatalogPath => "purchase-test.catalog";
        public List<(ICatalogMediaToken Token, CatalogRecord Record)> Writes { get; } = [];

        public IAsyncEnumerable<CatalogRecord> ReadDocumentsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ReplaceDocumentsAsync(IAsyncEnumerable<CatalogRecord> documents, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task UpsertAsync(ICatalogMediaToken token, CatalogRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add((token, record));
            return Task.CompletedTask;
        }

        public Task DeleteAsync(ICatalogMediaToken token, string sourceRecordId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
