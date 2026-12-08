using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Views;
using SkyCD.SDK.Capabilities;
using SkyCD.SDK.Capabilities.Catalog;
using SkyCD.SDK.Capabilities.Configuration;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.SDK.Services;

namespace SkyCD.Plugin.Feature.PurchaseInbox;

public sealed class PurchaseInboxPlugin : ISourceFactoryPluginCapability, ISourceFactorySetupCapability,
    IHasSecretProperties,
    IActivatablePluginCapability, ICatalogLifecyclePluginCapability, IPluginConfigurationCapability
{
    private readonly object gate = new();
    private readonly SemaphoreSlim transitions = new(1);
    private readonly List<PurchaseSource> sources = [];
    private readonly Dictionary<string, (CancellationTokenSource Cancel, Task Work)> workers = [];
    public const string StateProperty = "skycd.purchase_inbox_state";
    public string[] SecretPropertiesNames => [StateProperty];
    private readonly Dictionary<string, SourceState> states = [];
    private readonly Dictionary<string, string> drafts = [];
    private readonly SemaphoreSlim persistence = new(1);
    private readonly SemaphoreSlim reviewChanges = new(1);
    private sealed record SourceState(PurchaseSource Source, string Credential,
        Dictionary<string, string> Values, Dictionary<string, ReviewItem> Reviews, bool Removed = false)
    {
        public Dictionary<string, string> SellerAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> SenderDomainSellers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> SharedSenderDomains { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private readonly ISourceRecordImporter importer;
    private CancellationTokenSource lifetime = new();
    private string? catalog;
    private bool active;
    private bool loaded;
    private readonly string checkpointRoot;
    private readonly Func<IMailTransport>? transportFactory;
    public PurchaseInboxPlugin(ISourceRecordImporter importer) : this(importer, null, null) { }
    internal PurchaseInboxPlugin(ISourceRecordImporter importer,
        Func<IMailTransport>? transportFactory, string? checkpointDirectory)
    {
        ArgumentNullException.ThrowIfNull(importer);
        this.importer = importer;
        catalog = importer.CatalogPath;
        this.transportFactory = transportFactory;
        checkpointRoot = checkpointDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCD", "PurchaseInbox", "checkpoints");
    }
    public string ProviderId => "purchase-inbox";
    public string DisplayName => "Purchase Inbox";
    public event EventHandler? SourcesChanged;
    public IReadOnlyList<SourceKind> GetSourceKinds() => [new("imap", "IMAP account", "Account label")];
    public IReadOnlyList<SourceDevice> GetDevices(string kindId) => [];
    public IReadOnlyList<SourceDetectorDescriptor> GetDetectors() => [];
    public SourceDetectorSettings GetDetectorSettings() => new(null, new Dictionary<string, double>());
    public Task SaveDetectorSettingsAsync(SourceDetectorSettings settings, CancellationToken cancellationToken = default)
        => Task.FromException(new PurchaseInboxException());
    public Task<SourcePreviewResult> CapturePreviewAsync(SourceConfiguration configuration, CancellationToken cancellationToken = default)
        => Task.FromResult(SourcePreviewResult.Failed("Use the Purchase Inbox setup page for a bounded, read-only preview."));
    public IReadOnlyList<SourceConfiguration> GetSources() => Snapshot().Select(s => s.Source).ToArray();
    public IReadOnlyList<PurchaseSource> Snapshot()
    {
        lock (gate) { return sources.Select(s => s with { }).ToArray(); }
    }
    public IReadOnlyList<SavedAccount> Accounts() => Snapshot().Select(s => s.Account).DistinctBy(a => a.Account.Id).ToArray();
    private void Guard(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (catalog != path || importer.CatalogPath != path)
            throw new PurchaseInboxException();
    }
    internal async Task LoadAsync(CancellationToken token = default)
    {
        await persistence.WaitAsync(token);
        try
        {
            string path;
            lock (gate)
            {
                if (loaded || catalog == null || importer.CatalogPath != catalog) return;
                path = catalog;
            }
            var folders = await importer.ReadFoldersAsync(path, token);
            var restored = new List<SourceState>();
            foreach (var folder in folders)
            {
                if (!folder.Properties.TryGetValue(StateProperty, out var json)) continue;
                var state = JsonSerializer.Deserialize<SourceState>(json) ?? throw new PurchaseInboxException();
                var moved = state.Source.CatalogPath != path || state.Source.DestinationMachine != Environment.MachineName;
                var source = state.Source with { CatalogPath = path, ParentId = folder.CatalogParentId };
                if (source.Source.SourceId != folder.SourceId) throw new PurchaseInboxException();
                if (moved)
                {
                    source.DestinationNeedsConfirmation = true;
                    source.Paused = true;
                    source.Status = "Needs attention";
                    source.Error = "Catalog moved. Confirm the physical destination before resuming.";
                }
                var aliases = CaseInsensitiveMap(state.SellerAliases);
                foreach (var name in aliases.Keys) _ = ResolveSeller(aliases, name);
                restored.Add(state with
                {
                    Source = source,
                    SellerAliases = aliases,
                    SenderDomainSellers = CaseInsensitiveMap(state.SenderDomainSellers),
                    SharedSenderDomains = new(state.SharedSenderDomains, StringComparer.OrdinalIgnoreCase)
                });
            }
            lock (gate)
            {
                Guard(path, token);
                foreach (var state in restored)
                {
                    states.Add(state.Source.Source.SourceId, state);
                    if (!state.Removed) sources.Add(state.Source);
                }
                loaded = true;
            }
        }
        finally { persistence.Release(); }
    }
    private async Task SaveAsync(PurchaseSource source, CancellationToken token)
    {
        await persistence.WaitAsync(token);
        try
        {
            SourceFolderState folder;
            lock (gate)
            {
                Guard(source.CatalogPath, token);
                var state = states[source.Source.SourceId] with { Source = source };
                folder = new(source.Source.SourceId, source.ParentId, source.Source.Label,
                    new Dictionary<string, string> { [StateProperty] = JsonSerializer.Serialize(state) });
            }
            await importer.SaveFolderAsync(source.CatalogPath, folder, token);
            lock (gate) { Guard(source.CatalogPath, token); states[source.Source.SourceId] = states[source.Source.SourceId] with { Source = source }; }
        }
        finally { persistence.Release(); }
    }
    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    { active = true; await SynchronizeAsync(cancellationToken); }
    public async Task DeactivateAsync(CancellationToken cancellationToken = default)
    { active = false; lock (gate) { lifetime.Cancel(); drafts.Clear(); } await SynchronizeAsync(cancellationToken); }
    public void OnCatalogLifecycle(CatalogLifecycle lifecycle, string? catalogPath)
    {
        if (lifecycle is not (CatalogLifecycle.Opened or CatalogLifecycle.Closed)) return;
        lock (gate)
        {
            lifetime.Cancel();
            catalog = lifecycle == CatalogLifecycle.Opened ? catalogPath : null;
            sources.Clear(); states.Clear(); drafts.Clear(); loaded = false;
        }
        _ = ObserveTransitionAsync();
    }
    private async Task ObserveTransitionAsync()
    {
        try { await SynchronizeAsync(CancellationToken.None); }
        catch { /* No raw exception, message, account or URI enters diagnostics. */ }
        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }
    private async Task SynchronizeAsync(CancellationToken token)
    {
        await transitions.WaitAsync(token);
        try
        {
            (CancellationTokenSource Cancel, Task Work)[] old;
            lock (gate) { lifetime.Cancel(); old = workers.Values.ToArray(); foreach (var worker in old) worker.Cancel.Cancel(); workers.Clear(); }
            await Task.WhenAll(old.Select(w => w.Work));
            foreach (var worker in old) worker.Cancel.Dispose();
            await LoadAsync(token);
            lock (gate)
            {
                lifetime.Dispose(); lifetime = new();
                if (!active || catalog == null || importer.CatalogPath != catalog) return;
                foreach (var source in sources.Where(s => !s.Paused && !s.DestinationNeedsConfirmation))
                {
                    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    workers[source.Source.SourceId] = (cancellation, Task.Run(() => RunAsync(source, cancellation.Token)));
                }
            }
        }
        finally { transitions.Release(); }
    }
    private async Task RunAsync(PurchaseSource source, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    Guard(source.CatalogPath, token);
                    source.Status = "Scanning"; source.Error = null;
                    var credential = await CredentialAsync(source.Account, token);
                    var sink = new ProtectedFindingSink(source.Source.SourceId,
                        (reference, value, ct) => StoreValueAsync(source, reference, value, ct));
                    var scanner = new PurchaseScanner(new JsonCheckpointStore(Path.Combine(checkpointRoot, source.Source.SourceId)), transportFactory, protectedSink: sink);
                    var result = await scanner.ScanAsync(source.Source.SourceId, source.Account.Account, credential, source.Options,
                        (finding, ct) => ReceiveAsync(source, finding, sink, ct), token);
                    token.ThrowIfCancellationRequested();
                    source.Status = result.Completed ? $"Up to date · {result.Processed} inspected" : "Partial scan";
                    if (result.Completed)
                    {
                        source.LastScan = DateTimeOffset.UtcNow;
                        if (source.Options.Rescan)
                        {
                            lock (gate)
                            {
                                var index = sources.FindIndex(s => s.Source.SourceId == source.Source.SourceId);
                                source = source with { Options = source.Options with { Rescan = false } };
                                if (index >= 0) sources[index] = source;
                            }
                        }
                    }
                    await SaveAsync(source, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    source.Status = "Needs attention";
                    source.Error = exception is MailConnectionException connection
                        ? connection.Message
                        : "Scan failed. Check connection, app password, TLS, protected storage and destination access.";
                    try { await SaveAsync(source, token); } catch { }
                }
                SourcesChanged?.Invoke(this, EventArgs.Empty);
                await Task.Delay(TimeSpan.FromMinutes(5), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { /* Worker failures are isolated from other accounts. */ }
    }
    public async Task<SourceConfiguration> AddSourceAsync(SourceDraft draft, CancellationToken cancellationToken = default)
    {
        SavedAccount? draftAccount = null;
        try
        {
            var setup = JsonSerializer.Deserialize<PurchaseSource>(draft.Settings["purchase.setup"]!) ?? throw new PurchaseInboxException();
            draftAccount = setup.Account;
            await LoadAsync(cancellationToken);
            Guard(setup.CatalogPath, cancellationToken);
            if (!Path.IsPathFullyQualified(draft.DestinationFolder)) throw new PurchaseInboxException();
            var destination = Path.GetFullPath(draft.DestinationFolder);
            CheckDestination(destination);
            Directory.CreateDirectory(destination);
            var probe = Path.Combine(destination, ".purchase-write-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            setup.Account.Account.Validate(); setup.Options.Validate();
            var credential = await CredentialAsync(setup.Account, cancellationToken);
            var source = new SourceConfiguration(Guid.NewGuid().ToString("N"), "imap", setup.Account.Account.Label,
                destination, "Purchase Inbox", string.IsNullOrWhiteSpace(draft.Label) ? setup.Account.Account.Label : draft.Label.Trim());
            var state = setup with { Source = source };
            lock (gate) { Guard(state.CatalogPath, cancellationToken); states.Add(source.SourceId, new(state, credential, [], [])); }
            try { await SaveAsync(state, cancellationToken); }
            catch { lock (gate) states.Remove(source.SourceId); throw; }
            lock (gate) { Guard(state.CatalogPath, cancellationToken); sources.Add(state); }
            await SynchronizeAsync(cancellationToken);
            SourcesChanged?.Invoke(this, EventArgs.Empty);
            return source;
        }
        catch (OperationCanceledException) { throw; }
        catch { throw new PurchaseInboxException(); }
        finally { if (draftAccount != null) await RemoveSecretAsync(draftAccount.SecretReference, CancellationToken.None); }
    }
    public async Task RemoveSourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        await PauseAsync(sourceId, true, cancellationToken);
        await persistence.WaitAsync(cancellationToken);
        try
        {
            PurchaseSource source;
            SourceState retained;
            lock (gate)
            {
                source = sources.Single(s => s.Source.SourceId == sourceId);
                Guard(source.CatalogPath, cancellationToken);
                retained = states[sourceId] with { Credential = "", Removed = true };
            }
            await importer.SaveFolderAsync(source.CatalogPath, new(sourceId, source.ParentId, source.Source.Label,
                new Dictionary<string, string> { [StateProperty] = JsonSerializer.Serialize(retained) }), cancellationToken);
            lock (gate) { Guard(source.CatalogPath, cancellationToken); sources.Remove(source); states[sourceId] = retained; }
        }
        finally { persistence.Release(); }
        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }
    public async Task PauseAsync(string id, bool paused, CancellationToken token = default)
    {
        PurchaseSource source;
        lock (gate)
        {
            source = sources.Single(s => s.Source.SourceId == id);
            if (!paused && source.DestinationNeedsConfirmation) throw new PurchaseInboxException();
            source.Paused = paused; source.Status = paused ? "Paused" : "Waiting";
        }
        await SynchronizeAsync(token);
        await SaveAsync(source, token);
        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }
    public async Task UpdateAsync(string id, SavedAccount account, ScanOptions options, CancellationToken token = default)
    {
        try
        {
            account.Account.Validate(); options.Validate();
            await PauseAsync(id, true, token);
            var credential = await CredentialAsync(account, token);
            PurchaseSource updated;
            lock (gate)
            {
                var index = sources.FindIndex(s => s.Source.SourceId == id);
                updated = sources[index] with { Account = account, Options = options, Paused = sources[index].DestinationNeedsConfirmation };
                states[id] = states[id] with { Credential = credential };
                sources[index] = updated;
            }
            await SaveAsync(updated, token);
            await SynchronizeAsync(token);
        }
        finally { await RemoveSecretAsync(account.SecretReference, CancellationToken.None); }
    }
    public async Task ScanNowAsync(string id, CancellationToken token = default) => await PauseAsync(id, false, token);
    public async Task<SourceProbeResult> ProbeAsync(SourceConfiguration configuration, CancellationToken cancellationToken = default)
    {
        try
        {
            var state = Snapshot().Single(s => s.Source.SourceId == configuration.SourceId);
            await TestAsync(state.Account.Account, await CredentialAsync(state.Account, cancellationToken), cancellationToken);
            return SourceProbeResult.Available();
        }
        catch (OperationCanceledException) { throw; }
        catch { return SourceProbeResult.Unavailable("Cannot connect. Check app password, hostname, port and TLS mode; never bypass certificate validation."); }
    }
    internal Task<string> CredentialAsync(SavedAccount account, CancellationToken token)
    {
        lock (gate)
        {
            Guard(catalog ?? throw new PurchaseInboxException(), token);
            if (drafts.TryGetValue(account.SecretReference, out var draft)) return Task.FromResult(draft);
            var state = states.Values.FirstOrDefault(s => !s.Removed && s.Source.Account.SecretReference == account.SecretReference);
            return Task.FromResult(state?.Credential ?? throw new PurchaseInboxException());
        }
    }
    internal Task<SavedAccount> ProtectAccountAsync(ImapAccount account, string password, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        account.Validate();
        if (string.IsNullOrWhiteSpace(password)) throw new PurchaseInboxException();
        lock (gate)
        {
            Guard(catalog ?? throw new PurchaseInboxException(), token);
            var reference = Guid.NewGuid().ToString("N");
            drafts.Add(reference, password);
            return Task.FromResult(new SavedAccount(account, reference));
        }
    }
    internal Task RemoveSecretAsync(string reference, CancellationToken token)
    {
        lock (gate) drafts.Remove(reference);
        return Task.CompletedTask;
    }
    internal int DraftCount { get { lock (gate) return drafts.Count; } }
    public async Task ConfirmDestinationAsync(string id, string destination, CancellationToken token = default)
    {
        try
        {
            lock (gate)
            {
                var source = sources.SingleOrDefault(s => s.Source.SourceId == id) ?? throw new PurchaseInboxException();
                Guard(source.CatalogPath, token);
            }
            if (!Path.IsPathFullyQualified(destination)) throw new PurchaseInboxException();
            destination = Path.GetFullPath(destination);
            await PauseAsync(id, true, token);
            PurchaseSource updated;
            lock (gate)
            {
                var source = sources.SingleOrDefault(s => s.Source.SourceId == id) ?? throw new PurchaseInboxException();
                Guard(source.CatalogPath, token);
                CheckDestination(destination);
                Directory.CreateDirectory(destination);
                var probe = Path.Combine(destination, ".purchase-write-" + Guid.NewGuid().ToString("N"));
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                updated = source with { Source = source.Source with { DestinationFolder = destination }, DestinationNeedsConfirmation = false, DestinationMachine = Environment.MachineName, Status = "Paused", Error = null };
            }
            await SaveAsync(updated, token);
            lock (gate)
            {
                Guard(updated.CatalogPath, token);
                var index = sources.FindIndex(s => s.Source.SourceId == id);
                sources[index] = updated;
            }
            SourcesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) { throw; }
        catch { throw new PurchaseInboxException(); }
    }
    internal Task<IReadOnlyList<MailFolderInfo>> TestAsync(ImapAccount account, string password, CancellationToken token)
        => new PurchaseScanner(new JsonCheckpointStore(checkpointRoot), transportFactory).TestConnectionAsync(account, password, token);
    internal Task<ScanResult> PreviewAsync(string path, ImapAccount account, string password, ScanOptions options, FindingHandler handler, CancellationToken token)
        => new PurchaseScanner(new JsonCheckpointStore(checkpointRoot), transportFactory).PreviewAsync(path, account, password, options, handler, token);
    public async Task<PluginConfigurationPage> CreateSetupPageAsync(SourceSetupContext context, CancellationToken cancellationToken = default)
    {
        await LoadAsync(cancellationToken);
        var view = new PurchaseSetupView(this, context);
        return new PluginConfigurationPage(() => view, view.AcceptAsync, view.Dispose);
    }
    public IReadOnlyList<PluginConfigurationDescriptor> Configurations => [new("purchase-inbox", "Purchase Inbox")];
    public async Task<PluginConfigurationPage> CreatePageAsync(PluginConfigurationRequest request, CancellationToken cancellationToken = default)
    {
        await LoadAsync(cancellationToken);
        var view = new PurchaseManagementView(this);
        return new PluginConfigurationPage(() => view,
            _ => Task.FromResult(new PluginConfigurationResult { Success = true }), view.Dispose);
    }
    private async Task ReceiveAsync(PurchaseSource source, PurchaseFinding finding, ProtectedFindingSink sink, CancellationToken token)
    {
        var key = source.Source.SourceId + ":" + finding.Id;
        var existing = await GetReviewAsync(key, token);
        if (existing is { Decision: "Dismissed" }) return;
        var links = new List<string>();
        foreach (var link in finding.Links)
            links.Add(await sink.StoreAsync("link:" + key + ":" + Hash(link.OriginalUrl), link.OriginalUrl, token));
        finding = finding with { Links = finding.Links.Select(link => link with { OriginalUrl = "" }).ToArray() };
        var review = existing == null ? new ReviewItem(source.Source.SourceId, finding, links) : existing with { Finding = finding, LinkReferences = links };
        await PersistReviewAsync(key, review, source.CatalogPath, token);
        if (review.Decision == "Approved" || existing == null && (finding.Message.Disposition == Disposition.Import || finding.Documents.Any(d => d.Classification.Disposition == Disposition.Import))
            && !finding.Message.Evidence.Contains("multiple-order-associations")
            && finding.Documents.All(d => d.Classification.Disposition != Disposition.Review) && finding.Links.All(l => !l.RequiresReview))
            await DecideAsync(key, review with { Decision = "Approved" }, token);
    }
    public IReadOnlyList<string> ReviewKeys()
    {
        lock (gate) { return states.Values.SelectMany(s => s.Reviews.Keys).ToArray(); }
    }
    public async Task<ReviewItem?> GetReviewAsync(string key, CancellationToken token = default)
    {
        await LoadAsync(token);
        lock (gate)
        {
            Guard(catalog ?? throw new PurchaseInboxException(), token);
            return states.Values.Select(s => s.Reviews.GetValueOrDefault(key)).FirstOrDefault(r => r != null);
        }
    }
    private async Task PersistReviewAsync(string key, ReviewItem review, string path, CancellationToken token)
    {
        PurchaseSource source;
        lock (gate)
        {
            Guard(path, token);
            var state = states[review.SourceId];
            state.Reviews[key] = review;
            source = state.Source;
        }
        await SaveAsync(source, token);
    }
    private async Task StoreValueAsync(PurchaseSource source, string reference, string value, CancellationToken token)
    {
        lock (gate) { Guard(source.CatalogPath, token); states[source.Source.SourceId].Values[reference] = value; }
        await SaveAsync(source, token);
    }
    private static string? ExplicitSeller(ReviewItem review) =>
        review.Finding.Documents.FirstOrDefault(d => d.Classification.Disposition == Disposition.Import
            && !string.IsNullOrWhiteSpace(d.Classification.Seller))?.Classification.Seller?.Trim()
        ?? (string.IsNullOrWhiteSpace(review.Finding.Message.Seller) ? null : review.Finding.Message.Seller.Trim());

    private static string InferredSeller(SourceState state, ReviewItem review)
    {
        if (ExplicitSeller(review) is { } seller) return ResolveSeller(state.SellerAliases, seller);
        var domain = SenderDomains.Normalize(review.Finding.Provenance.SenderDomain);
        // Unknown domains may be shared payment processors or mail providers. Never learn from
        // messages or fall back to their domain without an explicit, source-scoped confirmation.
        if (domain == null || state.SharedSenderDomains.Contains(domain)) return "Unknown seller";
        return state.SenderDomainSellers.TryGetValue(domain, out var confirmed)
            ? ResolveSeller(state.SellerAliases, confirmed) : "Unknown seller";
    }

    private static Dictionary<string, string> CaseInsensitiveMap(Dictionary<string, string> values)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            if (result.TryGetValue(key, out var existing) && !string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
                throw new PurchaseInboxException();
            result[key] = value;
        }
        return result;
    }

    private static string ResolveSeller(Dictionary<string, string> aliases, string seller)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (aliases.TryGetValue(seller, out var canonical))
        {
            if (!visited.Add(seller)) throw new PurchaseInboxException();
            seller = canonical;
        }
        return seller;
    }

    public async Task MergeSellersAsync(string sourceId, string from, string to, CancellationToken token = default)
    {
        await reviewChanges.WaitAsync(token);
        try { await MergeSellersCoreAsync(sourceId, from, to, token); }
        finally { reviewChanges.Release(); }
    }

    private async Task MergeSellersCoreAsync(string sourceId, string from, string to, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) throw new PurchaseInboxException();
        from = from.Trim(); to = to.Trim();
        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) throw new PurchaseInboxException();
        await LoadAsync(token);
        PurchaseSource source;
        string canonical;
        await persistence.WaitAsync(token);
        try
        {
            SourceState updated;
            lock (gate)
            {
                if (!states.TryGetValue(sourceId, out var state) || state.Removed) throw new PurchaseInboxException();
                source = state.Source;
                Guard(source.CatalogPath, token);
                var aliases = CaseInsensitiveMap(state.SellerAliases);
                canonical = ResolveSeller(aliases, to);
                if (string.Equals(canonical, from, StringComparison.OrdinalIgnoreCase)) throw new PurchaseInboxException();
                aliases[from] = canonical;
                foreach (var raw in aliases.Keys.ToArray()) aliases[raw] = ResolveSeller(aliases, raw);
                updated = state with { SellerAliases = aliases };
            }
            // Publish only after protected storage succeeds. A failed import can retry this same merge.
            await importer.SaveFolderAsync(source.CatalogPath, new(sourceId, source.ParentId, source.Source.Label,
                new Dictionary<string, string> { [StateProperty] = JsonSerializer.Serialize(updated) }), token);
            lock (gate)
            {
                Guard(source.CatalogPath, token);
                states[sourceId] = states[sourceId] with { SellerAliases = updated.SellerAliases };
            }
        }
        finally { persistence.Release(); }

        string[] keys;
        lock (gate) keys = states[sourceId].Reviews.Keys.ToArray();
        foreach (var key in keys)
        {
            var review = await GetReviewAsync(key, token);
            if (review is not { Decision: "Approved", Seller: null }) continue;
            bool affected;
            lock (gate) affected = string.Equals(InferredSeller(states[sourceId], review), canonical, StringComparison.OrdinalIgnoreCase);
            if (affected) await DecideCoreAsync(key, review, token);
        }
        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    public string SenderDomainRules(string sourceId)
    {
        lock (gate)
        {
            var state = states[sourceId];
            return string.Join("\n", state.SenderDomainSellers.Select(p => $"{p.Key} → {p.Value}")
                .Concat(state.SharedSenderDomains.Select(d => $"{d} — shared / excluded")));
        }
    }

    // A null seller clears both rules; an empty seller explicitly confirms the domain itself
    // as the folder label. Exclusions must be cleared before a mapping can be confirmed.
    public async Task SetSenderDomainAsync(string sourceId, string domain, string? seller, bool shared,
        CancellationToken token = default)
    {
        domain = SenderDomains.Normalize(domain) ?? throw new PurchaseInboxException();
        await reviewChanges.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            PurchaseSource source;
            await persistence.WaitAsync(token);
            try
            {
                SourceState updated;
                lock (gate)
                {
                    if (!states.TryGetValue(sourceId, out var state) || state.Removed) throw new PurchaseInboxException();
                    source = state.Source;
                    Guard(source.CatalogPath, token);
                    var mappings = CaseInsensitiveMap(state.SenderDomainSellers);
                    var exclusions = new HashSet<string>(state.SharedSenderDomains, StringComparer.OrdinalIgnoreCase);
                    if (shared) { mappings.Remove(domain); exclusions.Add(domain); }
                    else if (seller == null) { mappings.Remove(domain); exclusions.Remove(domain); }
                    else
                    {
                        if (exclusions.Contains(domain)) throw new PurchaseInboxException();
                        mappings[domain] = string.IsNullOrWhiteSpace(seller) ? domain : seller.Trim();
                    }
                    updated = state with { SenderDomainSellers = mappings, SharedSenderDomains = exclusions };
                }
                await importer.SaveFolderAsync(source.CatalogPath, new(sourceId, source.ParentId, source.Source.Label,
                    new Dictionary<string, string> { [StateProperty] = JsonSerializer.Serialize(updated) }), token);
                lock (gate)
                {
                    Guard(source.CatalogPath, token);
                    states[sourceId] = states[sourceId] with
                    { SenderDomainSellers = updated.SenderDomainSellers, SharedSenderDomains = updated.SharedSenderDomains };
                }
            }
            finally { persistence.Release(); }
            string[] keys;
            lock (gate) keys = states[sourceId].Reviews.Keys.ToArray();
            foreach (var key in keys)
            {
                var review = await GetReviewAsync(key, token);
                if (review is { Decision: "Approved", Seller: null } && ExplicitSeller(review) == null
                    && SenderDomains.Normalize(review.Finding.Provenance.SenderDomain) == domain)
                    await DecideCoreAsync(key, review, token);
            }
            SourcesChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { reviewChanges.Release(); }
    }

    public async Task DecideAsync(string key, ReviewItem review, CancellationToken token = default)
    {
        await reviewChanges.WaitAsync(token);
        try { await DecideCoreAsync(key, review, token); }
        finally { reviewChanges.Release(); }
    }

    private async Task DecideCoreAsync(string key, ReviewItem review, CancellationToken token)
    {
        PurchaseSource source;
        CancellationToken catalogToken;
        lock (gate) { source = states[review.SourceId].Source; Guard(source.CatalogPath, token); catalogToken = lifetime.Token; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, catalogToken);
        token = linked.Token;
        if (review.Decision is not ("Approved" or "Dismissed" or "Review")) throw new PurchaseInboxException();
        // Save corrections and dismissal before importing, so a failed import can be retried safely.
        await PersistReviewAsync(key, review, source.CatalogPath, token);
        if (review.Decision != "Approved") return;
        if (source.DestinationNeedsConfirmation) throw new PurchaseInboxException();
        var finding = review.Finding;
        var invoice = finding.Documents.FirstOrDefault(d => d.Classification.Disposition == Disposition.Import)?.Classification;
        string seller;
        lock (gate) seller = SafeSegment(review.Seller ?? InferredSeller(states[review.SourceId], review));
        var order = SafeSegment(review.Product ?? invoice?.Product ?? finding.Message.Product ?? "Order") + "-" + Hash(review.OrderId ?? finding.PurchaseId)[..12];
        var folders = new[] { "Purchase Inbox", seller, order };
        var properties = new Dictionary<string, string>
        {
            ["skycd.purchase_id"] = review.OrderId ?? finding.PurchaseId,
            ["skycd.document_type"] = (review.Type ?? finding.Message.Type).ToString(),
            ["skycd.protected_finding"] = key,
            ["skycd.message_fingerprint"] = finding.Provenance.Fingerprint
        };
        var records = new List<SourceRecord> { new("purchase:" + finding.PurchaseId, folders, "Purchase details", null, properties) };
        for (var i = 0; i < finding.Links.Count; i++)
        {
            var link = finding.Links[i];
            if (link.Type == LinkType.Irrelevant || i >= review.LinkReferences.Count) continue;
            var reference = review.LinkReferences[i];
            records.Add(new("link:" + Hash(reference), folders, link.Type + " — " + link.Host, null,
                new Dictionary<string, string>(properties) { ["skycd.link_kind"] = link.Type.ToString(), ["skycd.link_host"] = link.Host, ["skycd.secret_reference"] = reference }));
        }
        foreach (var code in finding.Codes.Where(c => c.ProtectedReference != null))
            records.Add(new("code:" + Hash(code.ProtectedReference!), folders, "Activation code " + code.MaskedDisplay, null,
                new Dictionary<string, string>(properties) { ["skycd.masked_code"] = code.MaskedDisplay, ["skycd.secret_reference"] = code.ProtectedReference! }));
        foreach (var document in finding.Documents.Where(d => d.ArtifactReference != null &&
            (d.Classification.Disposition == Disposition.Import || d.Classification.Disposition == Disposition.Review && review.Type is DocumentType.Invoice or DocumentType.Receipt or DocumentType.CreditNote or DocumentType.OrderConfirmation or DocumentType.ProForma)))
        {
            if (source.DestinationNeedsConfirmation) throw new PurchaseInboxException();
            var encoded = await RevealAsync(document.ArtifactReference!, token) ?? throw new PurchaseInboxException();
            Guard(source.CatalogPath, token);
            var directory = Path.Combine(source.Source.DestinationFolder, "Purchase Inbox", seller, order);
            CheckDestination(directory); Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, Hash(document.Hash) + ".pdf");
            CheckDestination(file);
            var expectedBytes = Convert.FromBase64String(encoded);
            if (File.Exists(file))
            {
                await using var existing = File.OpenRead(file);
                if (existing.Length != expectedBytes.Length ||
                    !(await SHA256.HashDataAsync(existing, token)).AsSpan().SequenceEqual(SHA256.HashData(expectedBytes)))
                    throw new PurchaseInboxException();
            }
            else
            {
                var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { await File.WriteAllBytesAsync(temporary, expectedBytes, token); File.Move(temporary, file, false); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            records.Add(new("document:" + document.Hash, folders, document.Classification.Type + ".pdf", file, properties));
        }
        Guard(source.CatalogPath, token);
        await importer.ImportAsync(new(source.CatalogPath, source.Source.SourceId, source.ParentId,
            source.Source.DestinationFolder, records), token);
    }
    public async Task<string?> RevealAsync(string reference, CancellationToken token = default)
    {
        await LoadAsync(token);
        lock (gate)
        {
            Guard(catalog ?? throw new PurchaseInboxException(), token);
            return states.Values.Select(s => s.Values.GetValueOrDefault(reference)).FirstOrDefault(v => v != null);
        }
    }
    public static string SafeSegment(string value)
    {
        var clean = new string(value.Normalize().Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').ToArray()).Trim().TrimEnd('.');
        if (clean.Length > 64) clean = clean[..64];
        if (clean.Length == 0) clean = "Unknown";
        // Prefix also makes every Windows reserved device name safe.
        return "p-" + clean;
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static void CheckDestination(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new PurchaseInboxException();
    }
}
