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
    private readonly ICatalogService? liveCatalogService;
    private readonly Dictionary<string, (string FolderId, ICatalogMediaToken Token, string Destination)> liveScopes = [];

    private string? OpenedCatalogPath => liveCatalogService?.OpenedCatalogPath ?? importer?.CatalogPath;

    public LiveSourceType Type => LiveSourceType.SourceFactory;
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
        var source = new PurchaseSource(new(id, FolderType, account.Label, "", "Purchase Inbox", account.Label),
            catalogPath, parentId, new SavedAccount(account, id), options);
        var state = new SourceState(source, password, [], []);
        return new Dictionary<string, string?>
        {
            [StateProperty] = JsonSerializer.Serialize(state)
        };
    }

    public async Task RegisterAsync(CatalogRecord folder, ICatalogMediaToken token, CancellationToken cancellationToken)
    {
        if (OpenedCatalogPath is not { } path || folder.SourceType != FolderType ||
            folder.Properties.GetValueOrDefault(PhysicalRoot) is not string destination ||
            !Path.IsPathFullyQualified(destination) ||
            folder.Properties.GetValueOrDefault(StateProperty) is not string serialized ||
            JsonSerializer.Deserialize<SourceState>(serialized) is not { Removed: false } state)
        {
            return;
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
            source.Error = "Catalog moved. Confirm the physical destination before resuming.";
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
            sources.Add(source);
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

    public async Task UnregisterAsync(ICatalogMediaToken token, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var id = liveScopes.FirstOrDefault(scope => ReferenceEquals(scope.Value.Token, token)).Key;
            if (id is null)
            {
                return;
            }

            liveScopes.Remove(id);
            if (workers.TryGetValue(id, out var worker))
            {
                worker.Cancel.Cancel();
            }

            states.Remove(id);
            sources.RemoveAll(source => source.Source.SourceId == id);
        }

        await SynchronizeAsync(cancellationToken);
        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    private Task WriteFolderStateAsync(string path, SourceFolderState state, CancellationToken token)
    {
        if (liveCatalogService is null)
        {
            return importer!.SaveFolderAsync(path, state, token);
        }

        var scope = GetLiveScope(path, state.SourceId, token);
        return liveCatalogService.UpsertAsync(scope.Token, new CatalogRecord(scope.FolderId, state.Name, CatalogRecordKind.Folder)
        {
            Properties = state.Properties.ToDictionary(property => property.Key, property => (object?)property.Value)
        }, token);
    }

    private async Task WriteCatalogRecordsAsync(SourceRecordImport batch, CancellationToken token)
    {
        if (liveCatalogService is null)
        {
            await importer!.ImportAsync(batch, token);
            return;
        }

        var scope = GetLiveScope(batch.CatalogPath, batch.SourceId, token);
        foreach (var record in batch.Records)
        {
            await liveCatalogService.UpsertAsync(scope.Token, new CatalogRecord(record.Id, record.Name, CatalogRecordKind.File)
            {
                Path = record.FilePath is null ? string.Join('/', record.FolderSegments.Append(record.Name)) : null,
                SourceFilePath = record.FilePath,
                Properties = record.Properties.ToDictionary(property => property.Key, property => (object?)property.Value)
            }, token);
        }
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
