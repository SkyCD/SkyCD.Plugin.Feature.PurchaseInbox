using SkyCD.SDK.Properties;
using SkyCD.Plugin.Feature.PurchaseInbox.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Import;
using SkyCD.SDK.Plugins;
using System.Text.Json;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Views;
using SkyCD.SDK.Capabilities.Catalog;
using SkyCD.SDK.Capabilities.Configuration;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.SDK.Services;

namespace SkyCD.Plugin.Feature.PurchaseInbox;

public sealed partial class PurchaseInboxPlugin
{
    private const string FolderType = "purchase-inbox.imap";
    private const string PhysicalRoot = "skycd.live_source_root";
    private readonly ICatalogService liveCatalogService;
    private readonly IFileFormatService fileFormats;
    private readonly Dictionary<string, (string FolderId, ICatalogMediaToken Token, string Destination)> liveScopes = [];

    private string? OpenedCatalogPath => fileFormats.CurrentCatalogFilePath;

    public LiveSourceType Type => LiveSourceType.SourceFactory;
    public System.Type ConfigurationModelType => typeof(PurchaseInboxSourceConfiguration);

    public IReadOnlyCollection<string> SupportedFolderTypes { get; } = [FolderType];

    public Task<PluginConfigurationPage?> GetFormFieldsForCreateAsync(string folderType, string? catalogPath,
        string? catalogParentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (folderType != FolderType)
        {
            return Task.FromResult<PluginConfigurationPage?>(null);
        }

        var view = new PurchaseSetupView(this, catalogPath, catalogParentId);
        return Task.FromResult<PluginConfigurationPage?>(new(() => view, view.AcceptAsync, view.Dispose));
    }

    internal IReadOnlyDictionary<string, string?> CreateLiveSettings(string catalogPath, string? parentId,
        ImapAccount account, ScanOptions options, string password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OpenedCatalogPath != catalogPath || string.IsNullOrEmpty(password))
        {
            throw new PurchaseInboxException();
        }

        account.Validate();
        options.Validate();
        var id = Guid.NewGuid().ToString("N");
        var source = new PurchaseSource(new(id, "", account.Label),
            catalogPath, parentId, new SavedAccount(account, id), options);
        var state = new SourceState(source, password, [], []);
        return new Dictionary<string, string?>
        {
            [StateProperty] = JsonSerializer.Serialize(state)
        };
    }

    public async Task RegisterAsync(CatalogRecord folder, ICatalogMediaToken token, CancellationToken cancellationToken)
    {
        var configuration = folder.Properties.GetValue<PurchaseInboxSourceConfiguration>(KnownPropertyKeys.LiveSourceConfiguration);
        if (OpenedCatalogPath is not { } path || folder.SourceType != FolderType || configuration is null ||
            folder.Properties.GetValueOrDefault(PhysicalRoot) is not string destination ||
            !Path.IsPathFullyQualified(destination) ||
            configuration.State is not string serialized ||
            JsonSerializer.Deserialize<SourceState>(serialized) is not { } state)
        {
            return;
        }

        if (!Guid.TryParseExact(state.Source.Source.SourceId, "N", out _))
        {
            throw new PurchaseInboxException();
        }

        var source = state.Source with
        {
            CatalogPath = path,
            ParentId = folder.ParentId,
            Source = state.Source.Source with { DestinationFolder = destination, Label = folder.Name }
        };
        if (state.Source.CatalogPath != path || state.Source.DestinationMachine != Environment.MachineName)
        {
            source.DestinationNeedsConfirmation = true;
            source.Paused = true;
            source.Status = "Needs attention";
            source.Error = ErrorText("catalog_moved", "Catalog moved. Confirm the physical destination before resuming.");
        }

        var aliases = CaseInsensitiveMap(state.SellerAliases);
        foreach (var name in aliases.Keys)
        {
            _ = ResolveSeller(aliases, name);
        }

        lock (gate)
        {
            catalog = path;
            Guard(path, cancellationToken);
            liveScopes.Add(source.Source.SourceId, (folder.Id, token, destination));
            states.Add(source.Source.SourceId, state with
            {
                Source = source,
                SellerAliases = aliases,
                SenderDomainSellers = CaseInsensitiveMap(state.SenderDomainSellers),
                SharedSenderDomains = new(state.SharedSenderDomains, StringComparer.OrdinalIgnoreCase)
            });
            if (!state.Removed)
            {
                sources.Add(source);
            }
        }

        try
        {
            await SynchronizeAsync(cancellationToken);
        }
        catch
        {
            await UnregisterAsync(token, CancellationToken.None);
            throw;
        }

        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<IBackgroundTask> CreateBackgroundTasks(CatalogRecord folder, ICatalogMediaToken token)
    {
        lock (gate)
        {
            var id = liveScopes.FirstOrDefault(scope => ReferenceEquals(scope.Value.Token, token)).Key;
            if (id is null)
            {
                return [];
            }

            var worker = new PurchaseScanTask(ct => RunScanAsync(id, ct));
            workers.Add(id, worker);
            if (active)
            {
                worker.RequestScan(lifetime.Token);
            }

            return [worker];
        }
    }

    public async Task UnregisterAsync(ICatalogMediaToken token, CancellationToken cancellationToken)
    {
        PurchaseScanTask? worker;
        lock (gate)
        {
            var id = liveScopes.FirstOrDefault(scope => ReferenceEquals(scope.Value.Token, token)).Key;
            if (id is null)
            {
                return;
            }

            liveScopes.Remove(id);
            workers.Remove(id, out worker);
            states.Remove(id);
            sources.RemoveAll(source => source.Source.SourceId == id);
            if (liveScopes.Count == 0)
            {
                catalog = null;
                drafts.Clear();
            }
        }

        await SynchronizeAsync(cancellationToken);
        if (worker is not null)
        {
            await worker.WaitForIdleAsync();
        }

        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task WriteFolderStateAsync(SourceState state, CancellationToken token)
    {
        var source = state.Source;
        var scope = GetLiveScope(source.CatalogPath, source.Source.SourceId, token);
        using var repository = liveCatalogService.GetCatalogRepository();
        await repository.UpsertAsync(scope.Token, new CatalogRecord(scope.FolderId, source.Source.Label, CatalogRecordKind.Folder)
        {
            Properties = new SkyCD.SDK.Properties.PropertiesCollection
            {
                [KnownPropertyKeys.LiveSourceConfiguration] = new Dictionary<string, object?> { [StateProperty] = JsonSerializer.Serialize(state) }
            }
        }, token);
    }

    private (string FolderId, ICatalogMediaToken Token, string Destination) GetLiveScope(string path, string id, CancellationToken token)
    {
        lock (gate)
        {
            Guard(path, token);
            return liveScopes.TryGetValue(id, out var scope) ? scope : throw new PurchaseInboxException();
        }
    }
}
