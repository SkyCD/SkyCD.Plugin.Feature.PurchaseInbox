using System.Security.Cryptography;
using SkyCD.SDK.Database.Catalog;
using SkyCD.SDK.Database.Catalog.Items;
using System.Text;
using SkyCD.Plugin.Feature.PurchaseInbox.Configuration;
using SkyCD.SDK.Database.Catalog.Properties;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Views;
using SkyCD.SDK.Database.Catalog.Properties.Security;

using SkyCD.SDK.UI.Configuration;
using SkyCD.SDK.Sources.Live;
using SkyCD.SDK.FileFormats;
using SkyCD.SDK.Localization;
using SkyCD.SDK.UI;

namespace SkyCD.Plugin.Feature.PurchaseInbox;

public sealed partial class PurchaseInboxPlugin : IFactorySourceCapability,
    IHasSecretProperties,
    IPluginConfigurationCapability
{
    private readonly object gate = new();
    private readonly SemaphoreSlim transitions = new(1);
    private readonly List<PurchaseSource> sources = [];
    private readonly Dictionary<string, PurchaseScanTask> workers = [];
    public string[] SecretPropertiesNames =>
    [
        $"{KnownPropertyKeys.LiveSourceConfiguration}.username",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.password",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.accountLabel",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.options",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.values",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.reviews",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.sellerAliases",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.senderDomainSellers",
        $"{KnownPropertyKeys.LiveSourceConfiguration}.sharedSenderDomains",
    ];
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
    private CancellationTokenSource lifetime = new();
    private string? catalog;
    private readonly string checkpointRoot;
    private readonly Func<IMailTransport>? transportFactory;
    private readonly ITranslationService? translations;

    public PurchaseInboxPlugin(ICatalogCollection catalogService, IFileFormatService fileFormats, ITranslationService? translations = null, IUserInterfaceService? userInterface = null)
        : this(catalogService, fileFormats, null, null, translations, userInterface)
    {
    }

    private static string DefaultCheckpointRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCD", "PurchaseInbox", "checkpoints");

    internal PurchaseInboxPlugin(ICatalogCollection catalogService, IFileFormatService fileFormats, Func<IMailTransport>? transportFactory,
        string? checkpointDirectory, ITranslationService? translations = null, IUserInterfaceService? userInterface = null)
    {
        ArgumentNullException.ThrowIfNull(catalogService);
        liveCatalogService = catalogService;
        this.fileFormats = fileFormats;
        this.transportFactory = transportFactory;
        this.translations = translations;
        checkpointRoot = checkpointDirectory ?? DefaultCheckpointRoot;
        ConfigurationPages = new Dictionary<string, IPluginConfigurationPage> { ["purchase-inbox"] = new OptionsPage(this, userInterface) };
    }

    internal string ErrorText(string key, string fallback)
    {
        var fullKey = "errors." + key;
        return translations?.Get(fullKey) is { } localized && localized != fullKey ? localized : fallback;
    }

    internal string DescribeConnectionFailure(MailConnectionException exception) =>
        ErrorText(exception.Failure switch
        {
            ConnectionFailure.Authentication => "authentication_failed",
            ConnectionFailure.Certificate => "certificate_failed",
            _ => "connectivity_failed"
        }, exception.Message);

    public event EventHandler? SourcesChanged;
    public IReadOnlyList<PurchaseSource> Snapshot()
    {
        lock (gate) { return sources.Select(s => s with { }).ToArray(); }
    }
    public IReadOnlyList<SavedAccount> Accounts() => Snapshot().Select(s => s.Account).DistinctBy(a => a.Account.Id).ToArray();
    private void Guard(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (catalog != path || OpenedCatalogPath != path)
            throw new PurchaseInboxException();
    }
    private async Task SaveAsync(PurchaseSource source, CancellationToken token)
    {
        await persistence.WaitAsync(token);
        try
        {
            SourceState state;
            lock (gate)
            {
                Guard(source.CatalogPath, token);
                state = states[source.Source.SourceId] with { Source = source };
            }

            await WriteFolderStateAsync(state, token);
            lock (gate) { Guard(source.CatalogPath, token); states[source.Source.SourceId] = states[source.Source.SourceId] with { Source = source }; }
        }
        finally { persistence.Release(); }
    }
    private async Task SynchronizeAsync(CancellationToken token)
    {
        await transitions.WaitAsync(token);
        try
        {
            PurchaseScanTask[] current;
            lock (gate)
            {
                lifetime.Cancel();
                current = workers.Values.ToArray();
            }

            foreach (var task in current)
            {
                await task.WaitForIdleAsync();
            }

            lock (gate)
            {
                lifetime.Dispose();
                lifetime = new();
                foreach (var task in workers.Values)
                {
                    task.RequestScan();
                }
            }
        }
        finally { transitions.Release(); }
    }

    private async Task RunScanAsync(string sourceId, CancellationToken token)
    {
        CancellationTokenSource run;
        lock (gate)
        {
            if (catalog is null || OpenedCatalogPath != catalog ||
                !sources.Any(source => source.Source.SourceId == sourceId && !source.Paused && !source.DestinationNeedsConfirmation))
            {
                return;
            }

            run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        }

        using (run)
        {
            try
            {
                await ScanSourceAsync(sourceId, run.Token);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
            }
        }
    }

    private async Task ScanSourceAsync(string sourceId, CancellationToken token)
    {
        PurchaseSource? source;
        lock (gate)
        {
            source = sources.FirstOrDefault(candidate => candidate.Source.SourceId == sourceId);
        }

        if (source is null)
            return;

        try
        {
            Guard(source.CatalogPath, token);
            source.Status = "Scanning";
            source.Error = null;
            var credential = await CredentialAsync(source.Account, token);
            var sink = new ProtectedFindingSink(sourceId,
                (reference, value, ct) => StoreValueAsync(source, reference, value, ct));
            var scanner = new PurchaseScanner(new JsonCheckpointStore(Path.Combine(checkpointRoot, sourceId)),
                transportFactory, protectedSink: sink);
            var result = await scanner.ScanAsync(sourceId, source.Account.Account, credential, source.Options,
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
                        var index = sources.FindIndex(candidate => candidate.Source.SourceId == sourceId);
                        source = source with { Options = source.Options with { Rescan = false } };
                        if (index >= 0) sources[index] = source;
                    }
                }
            }

            await SaveAsync(source, token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            source.Status = "Needs attention";
            source.Error = exception is MailConnectionException connection
                ? DescribeConnectionFailure(connection)
                : ErrorText("scan_failed", "Scan failed. Check connection, app password, TLS, protected storage and destination access.");
            try { await SaveAsync(source, token); } catch { }
        }
        finally
        {
            SourcesChanged?.Invoke(this, EventArgs.Empty);
        }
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
            await WriteFolderStateAsync(retained, cancellationToken);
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
            if (OpenedCatalogPath is null) throw new PurchaseInboxException();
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
            var path = OpenedCatalogPath ?? throw new PurchaseInboxException();
            var scope = GetLiveScope(path, id, token);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(destination),
                Path.TrimEndingDirectorySeparator(scope.Destination), comparison))
            {
                throw new PurchaseInboxException();
            }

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
    public IReadOnlyDictionary<string, IPluginConfigurationPage> ConfigurationPages { get; }
    private sealed class OptionsPage(PurchaseInboxPlugin plugin, IUserInterfaceService? userInterface) : IPluginConfigurationPage
    {
        public string Title => "Purchase Inbox";
        public Task OpenAsync(CancellationToken cancellationToken = default) =>
            userInterface?.AvailableConfigurationPages.TryGetValue("plugin:SkyCD.Plugin.Feature.PurchaseInbox/purchase-inbox", out var page) == true
                ? page.OpenAsync(cancellationToken) : Task.CompletedTask;
        public Task<IPluginConfigurationPageInstance> CreatePageAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IPluginConfigurationPageInstance>(new Instance(plugin));
        }
    }
    private sealed class Instance(PurchaseInboxPlugin plugin) : IPluginConfigurationPageInstance
    {
        private PurchaseManagementView? view;
        public object Content => view ??= new PurchaseManagementView(plugin);
        public bool IsChanged => false;
        public Task<bool> ValidateAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() => view?.Dispose();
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
    public Task<ReviewItem?> GetReviewAsync(string key, CancellationToken token = default)
    {
        lock (gate)
        {
            Guard(catalog ?? throw new PurchaseInboxException(), token);
            return Task.FromResult(states.Values.Select(s => s.Reviews.GetValueOrDefault(key)).FirstOrDefault(r => r != null));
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
            await WriteFolderStateAsync(updated, token);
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
                await WriteFolderStateAsync(updated, token);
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
        var records = new List<CatalogItem> { Record("purchase:" + finding.PurchaseId, "Purchase details", properties) };
        for (var i = 0; i < finding.Links.Count; i++)
        {
            var link = finding.Links[i];
            if (link.Type == LinkType.Irrelevant || i >= review.LinkReferences.Count) continue;
            var reference = review.LinkReferences[i];
            records.Add(Record("link:" + Hash(reference), link.Type + " — " + link.Host,
                new Dictionary<string, string>(properties) { ["skycd.link_kind"] = link.Type.ToString(), ["skycd.link_host"] = link.Host, ["skycd.secret_reference"] = reference }));
        }
        foreach (var code in finding.Codes.Where(c => c.ProtectedReference != null))
            records.Add(Record("code:" + Hash(code.ProtectedReference!), "Activation code " + code.MaskedDisplay,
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
            records.Add(Record("document:" + document.Hash, document.Classification.Type + ".pdf", properties, file));
        }
        var scope = GetLiveScope(source.CatalogPath, source.Source.SourceId, token);
        using var repository = liveCatalogService.Active;
        foreach (var record in records)
        {
            const string pluginId = "SkyCD.Plugin.Feature.PurchaseInbox";
            var folderId = scope.FolderId;
            var identity = $"4:live{pluginId.Length}:{pluginId}{folderId.Length}:{folderId}{record.Id.Length}:{record.Id}";
            await repository.Items.UpsertAsync(record with
            {
                Id = "source-" + Hash(identity),
                ParentId = folderId,
                Properties = new SkyCD.SDK.Database.Catalog.Properties.PropertiesCollection(record.Properties)
                {
                    [KnownPropertyKeys.LiveSourceRecordId] = record.Id
                }
            }, token);
        }

        CatalogItem Record(string id, string name, IReadOnlyDictionary<string, string> metadata, string? file = null) =>
            new(id, name, CatalogItemKind.File)
            {
                Path = file is null ? string.Join('/', folders.Append(name)) : null,
                SourceFilePath = file,
                Properties = new SkyCD.SDK.Database.Catalog.Properties.PropertiesCollection(metadata.ToDictionary(property => property.Key, property => (object?)property.Value))
            };
    }
    public Task<string?> RevealAsync(string reference, CancellationToken token = default)
    {
        lock (gate)
        {
            Guard(catalog ?? throw new PurchaseInboxException(), token);
            return Task.FromResult(states.Values.Select(s => s.Values.GetValueOrDefault(reference)).FirstOrDefault(v => v != null));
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
