using SkyCD.SDK.Properties;
using SkyCD.SDK.Collections;
using SkyCD.SDK.Models;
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
    private readonly ICatalogCollection liveCatalogService;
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
        return JsonSerializer.SerializeToElement(ToConfiguration(state), JsonSerializerOptions.Web)
            .EnumerateObject().ToDictionary(field => field.Name, field => field.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => field.Value.GetString(),
                _ => field.Value.GetRawText()
            });
    }

    public async Task RegisterAsync(CatalogItem folder, ICatalogMediaToken token, CancellationToken cancellationToken)
    {
        var configuration = folder.Properties.GetValue<PurchaseInboxSourceConfiguration>(KnownPropertyKeys.LiveSourceConfiguration);
        if (OpenedCatalogPath is not { } path || folder.SourceType != FolderType || configuration is null ||
            folder.Properties.GetValueOrDefault(PhysicalRoot) is not string destination ||
            !Path.IsPathFullyQualified(destination))
        {
            return;
        }

        if (configuration.SourceId is not { } sourceId || !Guid.TryParseExact(sourceId, "N", out _) ||
            configuration.AccountId is not { } accountId || configuration.AccountLabel is not { } accountLabel ||
            configuration.Host is not { } host || configuration.Username is not { } username ||
            configuration.CredentialReference is not { } credentialReference ||
            !configuration.Removed && string.IsNullOrEmpty(configuration.Password))
        {
            throw new PurchaseInboxException();
        }

        var account = new ImapAccount(accountId, accountLabel, host, configuration.Port, configuration.TlsMode, username);
        account.Validate();
        configuration.Options.Validate();
        var source = new PurchaseSource(new(sourceId, destination, folder.Name), path, folder.ParentId,
            new SavedAccount(account, credentialReference), configuration.Options)
        {
            Paused = configuration.Paused,
            DestinationNeedsConfirmation = configuration.DestinationNeedsConfirmation,
            DestinationMachine = configuration.DestinationMachine ?? string.Empty,
            LastScan = configuration.LastScan,
            Status = configuration.Status,
            Error = configuration.Error
        };
        if (configuration.CatalogPath != path || configuration.DestinationMachine != Environment.MachineName)
        {
            source.DestinationNeedsConfirmation = true;
            source.Paused = true;
            source.Status = "Needs attention";
            source.Error = ErrorText("catalog_moved", "Catalog moved. Confirm the physical destination before resuming.");
        }

        var aliases = CaseInsensitiveMap(configuration.SellerAliases);
        foreach (var name in aliases.Keys)
        {
            _ = ResolveSeller(aliases, name);
        }

        var state = new SourceState(source, configuration.Password ?? string.Empty, configuration.Values,
            configuration.Reviews, configuration.Removed)
        {
            SellerAliases = aliases,
            SenderDomainSellers = CaseInsensitiveMap(configuration.SenderDomainSellers),
            SharedSenderDomains = new(configuration.SharedSenderDomains, StringComparer.OrdinalIgnoreCase)
        };

        lock (gate)
        {
            catalog = path;
            Guard(path, cancellationToken);
            liveScopes.Add(source.Source.SourceId, (folder.Id, token, destination));
            states.Add(source.Source.SourceId, state);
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

    public IReadOnlyList<IBackgroundTask> CreateBackgroundTasks(CatalogItem folder, ICatalogMediaToken token)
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

    private static PurchaseInboxSourceConfiguration ToConfiguration(SourceState state)
    {
        var source = state.Source;
        var account = source.Account.Account;
        return new PurchaseInboxSourceConfiguration
        {
            SourceId = source.Source.SourceId,
            CatalogPath = source.CatalogPath,
            DestinationMachine = source.DestinationMachine,
            AccountId = account.Id,
            AccountLabel = account.Label,
            CredentialReference = source.Account.SecretReference,
            Host = account.Host,
            Port = account.Port,
            TlsMode = account.Tls,
            Username = account.Username,
            Password = state.Credential,
            Options = source.Options,
            Paused = source.Paused,
            DestinationNeedsConfirmation = source.DestinationNeedsConfirmation,
            LastScan = source.LastScan,
            Status = source.Status,
            Error = source.Error,
            Removed = state.Removed,
            Values = state.Values,
            Reviews = state.Reviews,
            SellerAliases = state.SellerAliases,
            SenderDomainSellers = state.SenderDomainSellers,
            SharedSenderDomains = state.SharedSenderDomains
        };
    }

    private async Task WriteFolderStateAsync(SourceState state, CancellationToken token)
    {
        var source = state.Source;
        var scope = GetLiveScope(source.CatalogPath, source.Source.SourceId, token);
        var fields = JsonSerializer.SerializeToElement(ToConfiguration(state), JsonSerializerOptions.Web)
            .EnumerateObject().Where(field => field.Name != "isEnabled")
            .ToDictionary(field => field.Name, field => field.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => (object?)field.Value.GetString(),
                JsonValueKind.True or JsonValueKind.False => field.Value.GetBoolean(),
                JsonValueKind.Number => field.Value.GetInt64(),
                _ => field.Value
            });
        using var repository = liveCatalogService.Active;
        await repository.Items.UpsertAsync(scope.Token, new CatalogItem(scope.FolderId, source.Source.Label, CatalogItemKind.Folder)
        {
            Properties = new SkyCD.SDK.Properties.PropertiesCollection
            {
                [KnownPropertyKeys.LiveSourceConfiguration] = fields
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
