using System.Linq;
using System.Text.Json;
using SkyCD.SDK.Collections;
using SkyCD.SDK.Models;
using System.Text.Json.Nodes;
using SkyCD.Plugin.Feature.PurchaseInbox.Configuration;
using SkyCD.SDK.Capabilities.FileFormats;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.SDK.Capabilities.Catalog;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.SDK.Services;
using SkyCD.SDK.Localization;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Tests;

public sealed class PurchaseLiveSourceTests
{
    [Fact]
    public void ConnectionFailureUsesSafeLocalizedTextAndPreservesTheUnderlyingException()
    {
        var registry = new RecordingRegistry();
        _ = new PurchaseInboxTranslations(registry);
        var catalog = Assert.IsType<EmbeddedTranslationCatalog>(registry.Catalog);
        Assert.Contains("authentication_failed:", catalog.GetCatalog("en"));
        Assert.Contains(LithuanianTranslations.Authentication, catalog.GetCatalog("lt"));

        var plugin = new PurchaseInboxPlugin(new TestCatalog(), new TestCatalog(), new LithuanianTranslations());
        var diagnostic = new IOException("Private server diagnostic.");
        var failure = new MailConnectionException(ConnectionFailure.Authentication, diagnostic);

        Assert.Same(diagnostic, failure.InnerException);
        Assert.Equal(LithuanianTranslations.Authentication, plugin.DescribeConnectionFailure(failure));
        Assert.DoesNotContain(diagnostic.Message, plugin.DescribeConnectionFailure(failure));
    }

    private sealed class RecordingRegistry : ITranslationService
    {
        public EmbeddedTranslationCatalog? Catalog { get; private set; }

        public void RegisterCatalog(EmbeddedTranslationCatalog catalog) => Catalog = catalog;

        public System.Collections.Generic.IReadOnlyList<SkyCD.SDK.Capabilities.AutoTranslation.ConfiguredAutomaticTranslator>
            ConfiguredAutomaticTranslators => [];

        public System.Threading.Tasks.Task<string> DoAutomaticTranslatationAsync(string serviceId, string text,
            string? langFrom, string langTo, System.Threading.CancellationToken cancellationToken = default)
            => throw new System.NotSupportedException();
    }

    private sealed class LithuanianTranslations : ITranslationService
    {
        internal const string Authentication = "Nepavyko prisijungti prie IMAP. Patikrinkite naudotojo vardą ir programos slaptažodį. Tik „OAuth“ palaikantys teikėjai reikalauja atskiros integracijos.";

        public IReadOnlyDictionary<string, string> GetTranslations() => new Dictionary<string, string>();

        public string Get(string key) => key == "errors.authentication_failed" ? Authentication : key;

        public void RegisterCatalog(SkyCD.SDK.Localization.EmbeddedTranslationCatalog catalog) { }

        public System.Collections.Generic.IReadOnlyList<SkyCD.SDK.Capabilities.AutoTranslation.ConfiguredAutomaticTranslator>
            ConfiguredAutomaticTranslators => [];

        public System.Threading.Tasks.Task<string> DoAutomaticTranslatationAsync(string serviceId, string text,
            string? langFrom, string langTo, System.Threading.CancellationToken cancellationToken = default)
            => throw new System.NotSupportedException();
    }

    [Fact]
    public async Task PurchaseSettingsAreOnlyPersistedThroughTheRegisteredFolderToken()
    {
        var catalog = new TestCatalog();
        var plugin = new PurchaseInboxPlugin(catalog, catalog);
        var source = Assert.IsAssignableFrom<ILiveSource>(plugin);
        var folderType = Assert.Single(source.SupportedFolderTypes);
        var account = new ImapAccount("test", "Purchases", "imap.example.test", 993,
            ImapTlsMode.ImplicitTls, "purchases@example.test");
        var settings = plugin.CreateLiveSettings(catalog.OpenedCatalogPath, "parent", account,
            new ScanOptions { Folders = ["INBOX"] }, "test-app-password", CancellationToken.None);
        Assert.Empty(plugin.Snapshot());
        Assert.Empty(catalog.Writes);
        Assert.Contains($"{SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration}.username", plugin.SecretPropertiesNames);
        Assert.Contains($"{SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration}.password", plugin.SecretPropertiesNames);
        Assert.Contains($"{SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration}.values", plugin.SecretPropertiesNames);
        Assert.Contains($"{SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration}.reviews", plugin.SecretPropertiesNames);
        Assert.Equal("imap.example.test", settings["host"]);
        Assert.Equal("993", settings["port"]);
        Assert.Equal("purchases@example.test", settings["username"]);
        Assert.Equal("test-app-password", settings["password"]);
        var configuration = JsonSerializer.Deserialize<PurchaseInboxSourceConfiguration>(SerializeSettings(settings), JsonSerializerOptions.Web)!;
        Assert.Equal(ImapTlsMode.ImplicitTls, configuration.TlsMode);
        Assert.Equal(new[] { "INBOX" }, configuration.Options.Folders);

        var destination = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "purchase-integration"));
        var properties = new Dictionary<string, object?> { [SkyCD.SDK.Properties.KnownPropertyKeys.LiveSourceConfiguration] = configuration };
        properties["skycd.live_source_root"] = destination;
        var folder = new CatalogItem("registered-folder", "Receipts", CatalogItemKind.Folder)
        {
            ParentId = "parent",
            SourceType = folderType,
            Properties = new SkyCD.SDK.Properties.PropertiesCollection(properties)
        };
        var token = new TestToken(catalog);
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
        Assert.Equal(CatalogItemKind.Folder, writtenFolder.Kind);
        Assert.Single(writtenFolder.Properties);

        await source.UnregisterAsync(token, CancellationToken.None);
        Assert.Empty(plugin.Snapshot());
        Assert.Single(catalog.Writes);
    }

    internal static string SerializeSettings(IReadOnlyDictionary<string, string?> settings)
    {
        var properties = JsonSerializerOptions.Web.GetTypeInfo(typeof(PurchaseInboxSourceConfiguration)).Properties
            .ToDictionary(property => property.Name, property => property.PropertyType);
        var json = new JsonObject();
        foreach (var (key, value) in settings)
        {
            json[key] = value is null || properties[key] == typeof(string) ? JsonValue.Create(value) : JsonNode.Parse(value);
        }
        return json.ToJsonString(JsonSerializerOptions.Web);
    }

    private sealed class TestToken(TestCatalog catalog) : ILiveSourceWriter
    {
        public Task UpsertAsync(CatalogItem record, CancellationToken cancellationToken = default) => catalog.UpsertAsync(this, record, cancellationToken);
        public Task DeleteAsync(string sourceRecordId, CancellationToken cancellationToken = default) => catalog.DeleteAsync(this, sourceRecordId, cancellationToken);
    }

    private sealed class TestCatalog : ICatalogCollection, ICatalog, ICatalogItemsCollection, IFileFormatService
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

        public string OpenedCatalogPath => "purchase-test.catalog";
        public List<(ILiveSourceWriter Token, CatalogItem Record)> Writes { get; } = [];

        public System.Linq.IQueryable<CatalogItem> QueryDocuments() => throw new System.NotSupportedException();

        public IAsyncEnumerable<CatalogItem> GetAll(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ReplaceAsync(IAsyncEnumerable<CatalogItem> documents, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task UpsertAsync(ILiveSourceWriter token, CatalogItem record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add((token, record));
            return Task.CompletedTask;
        }

        public Task DeleteAsync(ILiveSourceWriter token, string sourceRecordId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
