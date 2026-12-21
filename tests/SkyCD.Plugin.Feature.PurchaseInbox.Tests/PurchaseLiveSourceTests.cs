using System.Linq;
using System.Text.Json;
using SkyCD.SDK.Database.Catalog;
using SkyCD.SDK.Database.Catalog.Items;
using SkyCD.SDK.Database.Collections;
using System.Text.Json.Nodes;
using SkyCD.Plugin.Feature.PurchaseInbox.Configuration;
using SkyCD.SDK.FileFormats;
using SkyCD.SDK.FileFormats.Reading;
using SkyCD.SDK.FileFormats.Writing;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

using SkyCD.SDK.Sources.Live;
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

        public System.Collections.Generic.IReadOnlyList<SkyCD.SDK.Localization.AutomaticTranslation.ConfiguredAutomaticTranslator>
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

        public System.Collections.Generic.IReadOnlyList<SkyCD.SDK.Localization.AutomaticTranslation.ConfiguredAutomaticTranslator>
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
        var source = Assert.IsAssignableFrom<ILiveSourceCapability>(plugin);
        var folderType = Assert.Single(source.SupportedFolderTypes);
        var account = new ImapAccount("test", "Purchases", "imap.example.test", 993,
            ImapTlsMode.ImplicitTls, "purchases@example.test");
        var settings = plugin.CreateLiveConfiguration(catalog.OpenedCatalogPath, "parent", account,
            new ScanOptions { Folders = ["INBOX"] }, "test-app-password", CancellationToken.None);
        Assert.Empty(plugin.Snapshot());
        Assert.Empty(catalog.Writes);
        Assert.Contains($"{SkyCD.SDK.Database.Catalog.Properties.KnownPropertyKeys.LiveSourceConfiguration}.username", plugin.SecretPropertiesNames);
        Assert.Contains($"{SkyCD.SDK.Database.Catalog.Properties.KnownPropertyKeys.LiveSourceConfiguration}.password", plugin.SecretPropertiesNames);
        Assert.Contains($"{SkyCD.SDK.Database.Catalog.Properties.KnownPropertyKeys.LiveSourceConfiguration}.values", plugin.SecretPropertiesNames);
        Assert.Contains($"{SkyCD.SDK.Database.Catalog.Properties.KnownPropertyKeys.LiveSourceConfiguration}.reviews", plugin.SecretPropertiesNames);
        Assert.Equal("imap.example.test", settings.Host);
        Assert.Equal(993, settings.Port);
        Assert.Equal("purchases@example.test", settings.Username);
        Assert.Equal("test-app-password", settings.Password);
        var configuration = settings;
        Assert.Equal(ImapTlsMode.ImplicitTls, configuration.TlsMode);
        Assert.Equal(new[] { "INBOX" }, configuration.Options.Folders);

        var destination = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "purchase-integration"));
        var properties = new Dictionary<string, object?> { [SkyCD.SDK.Database.Catalog.Properties.KnownPropertyKeys.LiveSourceConfiguration] = configuration };
        properties["skycd.live_source_root"] = destination;
        var folder = new CatalogItem("registered-folder", "Receipts", CatalogItemKind.Folder)
        {
            ParentId = "parent",
            SourceType = folderType,
            Properties = new SkyCD.SDK.Database.Catalog.Properties.PropertiesCollection(properties)
        };
        await source.RegisterAsync(folder, CancellationToken.None);
        var registered = Assert.Single(plugin.Snapshot());
        Assert.Equal(destination, registered.Source.DestinationFolder);
        Assert.Equal("Receipts", registered.Source.Label);
        Assert.Equal("test-app-password", await plugin.CredentialAsync(registered.Account, CancellationToken.None));

        await Assert.ThrowsAsync<Exceptions.PurchaseInboxException>(() => plugin.ConfirmDestinationAsync(
            registered.Source.SourceId, Path.Combine(destination, "different")));
        Assert.Empty(catalog.Writes);

        await plugin.PauseAsync(registered.Source.SourceId, true);
        var writtenFolder = Assert.Single(catalog.Writes);
        Assert.Equal(folder.Id, writtenFolder.Id);
        Assert.Equal(CatalogItemKind.Folder, writtenFolder.Kind);
        Assert.Single(writtenFolder.Properties);

        await source.UnregisterAsync(folder.Id, CancellationToken.None);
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


    private sealed class TestCatalog : ICatalogCollection, ICatalog, ICatalogItemsCollection, IFileFormatService
    {
        public string Id => "test";
        public ICatalog Active => this;
        public ICatalog CreateTemporary() => throw new NotSupportedException();
        public ICatalogItemsCollection Items => this;

        public SkyCD.SDK.Database.Catalog.Properties.PropertiesCollection Properties { get; } = new();
        public Task SaveAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        event EventHandler<ICatalog>? IQueryableCollection<ICatalog, string>.Changed { add { } remove { } }
        event EventHandler<CatalogItem>? IQueryableCollection<CatalogItem, string>.Changed { add { } remove { } }
        ICatalog? IQueryableCollection<ICatalog, string>.FindById(string id) => id == Id ? this : null;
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
        public IFileReaderCapability GetReader(string fileName) => throw new NotSupportedException();
        public IFileWriterCapability GetWriter(string formatId) => throw new NotSupportedException();

        public string OpenedCatalogPath => "purchase-test.catalog";
        public List<CatalogItem> Writes { get; } = [];

        public System.Linq.IQueryable<CatalogItem> QueryDocuments() => throw new System.NotSupportedException();

        public IAsyncEnumerable<CatalogItem> GetAll(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ReplaceAsync(IAsyncEnumerable<CatalogItem> documents, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task UpsertAsync(CatalogItem record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add(record);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string sourceRecordId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
