using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;

public sealed class PurchaseScanner(
    JsonCheckpointStore checkpoints,
    Func<IMailTransport>? transportFactory = null,
    MessageInspector? inspector = null,
    IProtectedFindingSink? protectedSink = null)
{
    private readonly Func<IMailTransport> createTransport = transportFactory ?? (() => new MailKitTransport());
    private readonly MessageInspector inspect = inspector ?? new MessageInspector();

    public async Task<IReadOnlyList<MailFolderInfo>> TestConnectionAsync(ImapAccount account, string credential,
        CancellationToken cancellationToken = default)
    {
        account.Validate();
        await using var transport = createTransport();
        await transport.ConnectAsync(account, credential, cancellationToken);
        return await transport.ListFoldersAsync(cancellationToken);
    }

    public Task<ScanResult> ScanAsync(string catalogId, ImapAccount account, string credential, ScanOptions options,
        FindingHandler onFinding, CancellationToken cancellationToken = default)
        => RunAsync(catalogId, account, credential, options, onFinding, false, cancellationToken);

    /// <summary>No checkpoint, protected sink, or artifact write is performed. The supplied callback must also be inert.</summary>
    public Task<ScanResult> PreviewAsync(string catalogId, ImapAccount account, string credential, ScanOptions options,
        FindingHandler onFinding, CancellationToken cancellationToken = default)
        => RunAsync(catalogId, account, credential, options, onFinding, true, cancellationToken);

    private async Task<ScanResult> RunAsync(string catalogId, ImapAccount account, string credential, ScanOptions options,
        FindingHandler onFinding, bool preview, CancellationToken ct)
    {
        account.Validate();
        options.Validate();
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogId);
        ArgumentNullException.ThrowIfNull(onFinding);
        var processed = 0;
        var findings = 0;
        var pages = 0;
        CheckpointLease? lease = null;
        try
        {
            if (!preview) lease = await checkpoints.AcquireAsync(catalogId, account.Id, ct);
            var state = lease?.State ?? new ScanCheckpoint();
            // A different range/filter gets its own cursor; message-level outcomes are shared.
            var selection = MessageInspector.Hash($"{options.From:O}|{options.Until:O}|{options.SenderFilter?.ToUpperInvariant()}|{options.CollectCodes}");
            if (options.Rescan || preview)
                foreach (var name in options.Folders) state.Folders.Remove(selection + ":" + name);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await using var transport = createTransport();
                    await transport.ConnectAsync(account, credential, ct);
                    foreach (var name in options.Folders.Distinct(StringComparer.Ordinal))
                    {
                        var snapshot = await transport.OpenReadOnlyAsync(name, ct);
                        var key = selection + ":" + name;
                        if (!state.Folders.TryGetValue(key, out var folder) || folder.UidValidity != snapshot.UidValidity)
                            state.Folders[key] = folder = new() { UidValidity = snapshot.UidValidity };
                        if (folder.RetryAfter is { } after && after > DateTimeOffset.UtcNow && !preview)
                            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, (after - DateTimeOffset.UtcNow).TotalMilliseconds)), ct);
                        while (folder.Cursor < snapshot.LastUid)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (preview && pages++ >= options.PreviewPages) return new(processed, findings, false, false);
                            var first = folder.Cursor + 1;
                            var last = (uint)Math.Min(snapshot.LastUid, (ulong)first + (uint)options.PageSize - 1);
                            var headers = await transport.FetchHeadersAsync(first, last, options.MaxHeaderCharacters, ct);
                            foreach (var header in headers.OrderBy(h => h.Uid))
                            {
                                if (header.Uid < first || header.Uid > last) continue;
                                ct.ThrowIfCancellationRequested();
                                var inScope = InScope(header, options);
                                if (inScope && preview && processed >= options.PreviewMessages)
                                    return new(processed, findings, false, false);
                                var provenance = new Provenance(account.Id, catalogId, name, snapshot.UidValidity, header.Uid, header.Date, "");
                                if (inScope)
                                {
                                    PurchaseFinding finding;
                                    try
                                    {
                                        if (header.HeaderUnavailable || header.Size > options.MaxMessageBytes || header.Subject.Length + header.Sender.Length + (header.MessageId?.Length ?? 0) > options.MaxHeaderCharacters)
                                            throw new InspectionLimitException();
                                        var bytes = await transport.FetchMessageAsync(header.Uid, options.MaxMessageBytes, ct);
                                        finding = await inspect.InspectAsync(bytes, header, provenance, options, protectedSink, preview, ct);
                                    }
                                    catch (Exception e) when (e is InspectionLimitException or FormatException || e is OperationCanceledException && !ct.IsCancellationRequested)
                                    {
                                        var id = MessageInspector.Hash($"{catalogId}\0{account.Id}\0{name}\0{snapshot.UidValidity}\0{header.Uid}");
                                        finding = new(id, id, provenance with { Fingerprint = id },
                                            new(DocumentType.Unknown, Disposition.Review, 0, null, null, null, null, null, null, ["inspection-limit-or-malformed-message"]), [], [], []);
                                    }
                                    catch (IOException)
                                    {
                                        folder.RetryUid = header.Uid;
                                        folder.RetryCount++;
                                        folder.RetryAfter = DateTimeOffset.UtcNow + Backoff(options, folder.RetryCount);
                                        if (lease != null) await lease.SaveAsync(ct);
                                        throw;
                                    }
                                    processed++;
                                    // CollectCodes upgrade has its own outcome variant; IDs remain stable for upsert.
                                    var outcomeKey = finding.Id + (options.CollectCodes ? ":codes" : "");
                                    if (!state.Outcomes.ContainsKey(outcomeKey))
                                    {
                                        var relevant = finding.Message.Disposition != Disposition.Skip || finding.Documents.Any(d => d.Classification.Disposition != Disposition.Skip)
                                            || finding.Links.Any(l => l.Type == LinkType.Invoice);
                                        if (preview || relevant) { await onFinding(finding, ct); findings++; }
                                        state.Outcomes[outcomeKey] = relevant ? "delivered" : "skipped";
                                        // Commit the durable outcome BEFORE advancing the cursor.
                                        if (lease != null) await lease.SaveAsync(ct);
                                    }
                                }
                                folder.Cursor = header.Uid;
                                folder.RetryUid = null;
                                folder.RetryAfter = null;
                                folder.RetryCount = 0;
                                if (lease != null) await lease.SaveAsync(ct);
                            }
                            // Holes represent deleted/nonexistent UIDs, not unprocessed messages.
                            folder.Cursor = last;
                            if (lease != null) await lease.SaveAsync(ct);
                        }
                    }
                    return new(processed, findings, true, false);
                }
                catch (Exception e) when (attempt + 1 < options.RetryAttempts &&
                    (e is IOException || e is MailConnectionException { Failure: ConnectionFailure.Connectivity }))
                {
                    await Task.Delay(Backoff(options, attempt + 1), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return new(processed, findings, false, true); }
        finally { if (lease != null) await lease.DisposeAsync(); }
    }

    private static TimeSpan Backoff(ScanOptions options, int attempts)
        => TimeSpan.FromMilliseconds(Math.Min(30000, options.RetryDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempts - 1, 5))));

    private static bool InScope(MessageHeader header, ScanOptions options)
    {
        if (options.From != null && (header.Date == null || header.Date < options.From)) return false;
        if (options.Until != null && (header.Date == null || header.Date >= options.Until)) return false;
        if (header.HeaderUnavailable || string.IsNullOrWhiteSpace(options.SenderFilter)) return true;
        var filter = options.SenderFilter.Trim().TrimStart('@');
        var sender = header.Sender;
        return filter.Contains('@') ? string.Equals(sender, filter, StringComparison.OrdinalIgnoreCase)
            : string.Equals(sender.Split('@').LastOrDefault(), filter, StringComparison.OrdinalIgnoreCase);
    }
}
