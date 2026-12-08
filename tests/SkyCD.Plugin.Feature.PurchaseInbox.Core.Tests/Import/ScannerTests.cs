using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Parsing;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Import;

public sealed class ScannerTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "purchase-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ImapAccount account = new("a", "Account", "imap.example.test", 993, ImapTlsMode.ImplicitTls, "user");
    private readonly FakeTransport mail = new();
    private PurchaseScanner Scanner => new(new(directory), () => mail);
    private readonly List<PurchaseFinding> results = [];
    private Task Collect(PurchaseFinding finding, CancellationToken ct) { results.Add(finding); return Task.CompletedTask; }

    [Fact]
    public async Task AllTimeDefaultIncludesOldArchivedMailAndIncrementalNewMail()
    {
        mail.Add("Archive", 1, "old@acme.test");
        Assert.True((await Scanner.ScanAsync("catalog", account, "transient", new() { Folders = ["Archive"] }, Collect)).Completed);
        Assert.Single(results);
        mail.Add("Archive", 2, "new@acme.test");
        await Scanner.ScanAsync("catalog", account, "transient", new() { Folders = ["Archive"] }, Collect);
        Assert.Equal(2, results.Count);
        Assert.Equal(results[0].PurchaseId, results[1].PurchaseId);
        Assert.DoesNotContain("transient", string.Join("", Directory.GetFiles(directory, "*.json").Select(File.ReadAllText)));
    }

    [Fact]
    public async Task DateAndSenderFiltersApplyToPreviewWithoutCheckpoint()
    {
        mail.Add("INBOX", 1, "a@acme.test");
        await Scanner.PreviewAsync("catalog", account, "secret", new() { From = DateTimeOffset.UtcNow.AddDays(-1) }, Collect);
        Assert.Empty(results);
        Assert.False(Directory.Exists(directory));
        await Scanner.PreviewAsync("catalog", account, "secret", new() { SenderFilter = "notacme.test" }, Collect);
        Assert.Empty(results);
        await Scanner.PreviewAsync("catalog", account, "secret", new() { SenderFilter = "acme.test" }, Collect);
        Assert.Single(results);
    }

    [Fact]
    public async Task UnavailableHeaderGoesToReviewWithoutBodyFetchOrSilentSenderFilterSkip()
    {
        mail.Add("INBOX", 1, "a@acme.test");
        mail.HeaderUnavailable = true;
        var options = new ScanOptions { SenderFilter = "notacme.test" };
        var result = await Scanner.ScanAsync("catalog", account, "secret", options, Collect);
        Assert.True(result.Completed);
        Assert.Equal(Disposition.Review, Assert.Single(results).Message.Disposition);
        Assert.Equal(0, mail.BodyFetches);
        await Scanner.ScanAsync("catalog", account, "secret", options, Collect);
        Assert.Single(results);
    }

    [Fact]
    public async Task OverlapMovesRescanAndUidValidityChangesDoNotRedeliver()
    {
        mail.Add("INBOX", 1, "a@acme.test");
        mail.Add("All Mail", 4, "a@acme.test");
        var options = new ScanOptions { Folders = ["INBOX", "All Mail"] };
        await Scanner.ScanAsync("catalog", account, "secret", options, Collect);
        Assert.Single(results);
        mail.Validity = 2;
        await Scanner.ScanAsync("catalog", account, "secret", options, Collect);
        await Scanner.ScanAsync("catalog", account, "secret", options with { Rescan = true }, Collect);
        Assert.Single(results);
        await Scanner.ScanAsync("another-catalog", account, "secret", options, Collect);
        Assert.Equal(2, results.Count);
        Assert.NotEqual(results[0].Id, results[1].Id);
    }

    [Fact]
    public async Task CrashBeforeCallbackAcknowledgementDoesNotAdvanceCursor()
    {
        mail.Add("INBOX", 1, "a@acme.test");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Scanner.ScanAsync("catalog", account, "secret", new(),
            (_, _) => throw new InvalidOperationException("simulated importer crash")));
        await Scanner.ScanAsync("catalog", account, "secret", new(), Collect);
        Assert.Single(results);
    }

    [Fact]
    public async Task RetryReopensTransportAndRecoversDurably()
    {
        mail.Add("INBOX", 1, "a@acme.test");
        mail.Failures = 1;
        var result = await Scanner.ScanAsync("catalog", account, "secret", new() { RetryDelay = TimeSpan.Zero }, Collect);
        Assert.True(result.Completed);
        Assert.Equal(2, mail.Connections);
        Assert.Single(results);
        await using var checkpoint = await new JsonCheckpointStore(directory).AcquireAsync("catalog", "a", default);
        var folder = Assert.Single(checkpoint.State.Folders).Value;
        Assert.Null(folder.RetryUid);
        Assert.Equal(1u, folder.Cursor);
    }

    [Fact]
    public async Task PreviewIsBoundedAndCancellationIsReportedWithoutPersistence()
    {
        mail.Add("INBOX", 1, "a@acme.test");
        mail.Add("INBOX", 2, "b@acme.test");
        var result = await Scanner.PreviewAsync("catalog", account, "secret", new() { PreviewMessages = 1 }, Collect);
        Assert.False(result.Completed);
        Assert.Equal(1, result.Processed);
        Assert.False(Directory.Exists(directory));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        result = await Scanner.PreviewAsync("catalog", account, "secret", new(), Collect, cts.Token);
        Assert.True(result.Cancelled);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task CheckpointLeaseSerializesIndependentStoreInstances()
    {
        var store = new JsonCheckpointStore(directory);
        await using var first = await store.AcquireAsync("catalog", "a", default);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new JsonCheckpointStore(directory).AcquireAsync("catalog", "a", cts.Token));
        first.State.Outcomes["hash"] = "delivered";
        await first.SaveAsync(default);
    }

    [Fact]
    public async Task MissingMessageIdStillDeduplicatesAcrossFolders()
    {
        mail.Add("INBOX", 1, null);
        mail.Add("Archive", 8, null);
        await Scanner.ScanAsync("catalog", account, "secret", new() { Folders = ["INBOX", "Archive"] }, Collect);
        Assert.Single(results);
    }

    [Fact]
    public async Task SlowProtectedStorageOutlivesInspectionDeadline()
    {
        AddSensitiveMessage();
        using var caller = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(2);
        var sink = new TestSink(async (isPdf, ct) =>
        {
            Assert.Equal(caller.Token, ct);
            // Start the wait only after parsing has finished, so the storage phase alone
            // exceeds the full inspection budget. Both writes must remain uncancelled.
            if (!isPdf) await Task.Delay(timeout + TimeSpan.FromMilliseconds(100), ct);
            ct.ThrowIfCancellationRequested();
        });
        var scanner = new PurchaseScanner(new(directory), () => mail, protectedSink: sink);
        var result = await scanner.ScanAsync("catalog", account, "secret",
            new() { CollectCodes = true, InspectionTimeout = timeout }, Collect, caller.Token);
        Assert.True(result.Completed);
        AssertFullFinding();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task ProtectedStorageFailureKeepsCursorAndOutcomeRetryable(bool failPdf, int failureKind)
    {
        AddSensitiveMessage();
        Exception failure = failureKind switch
        {
            0 => new OperationCanceledException(),
            1 => new FormatException(),
            _ => new InvalidOperationException()
        };
        var fail = true;
        var sink = new TestSink((isPdf, _) =>
        {
            if (fail && isPdf == failPdf) throw failure;
            return Task.CompletedTask;
        });
        var scanner = new PurchaseScanner(new(directory), () => mail, protectedSink: sink);
        var options = new ScanOptions { CollectCodes = true, RetryAttempts = 1, RetryDelay = TimeSpan.Zero };
        var error = await Assert.ThrowsAsync<ProtectedFindingStorageException>(() =>
            scanner.ScanAsync("catalog", account, "secret", options, Collect));
        Assert.Same(failure, error.InnerException);
        Assert.Equal("Protected finding storage failed.", error.Message);
        Assert.Empty(results);
        await using (var checkpoint = await new JsonCheckpointStore(directory).AcquireAsync("catalog", "a", default))
        {
            Assert.Empty(checkpoint.State.Outcomes);
            var folder = Assert.Single(checkpoint.State.Folders).Value;
            Assert.Equal(0u, folder.Cursor);
            Assert.Equal(1u, folder.RetryUid);
        }
        fail = false;
        Assert.True((await scanner.ScanAsync("catalog", account, "secret", options, Collect)).Completed);
        AssertFullFinding();
        await using var completed = await new JsonCheckpointStore(directory).AcquireAsync("catalog", "a", default);
        Assert.Single(completed.State.Outcomes);
        Assert.Equal(1u, Assert.Single(completed.State.Folders).Value.Cursor);
    }

    [Fact]
    public async Task ProtectedStorageFailureRetriesWithinScan()
    {
        AddSensitiveMessage();
        var failures = 1;
        var sink = new TestSink((isPdf, _) =>
        {
            if (isPdf && failures-- > 0) throw new OperationCanceledException();
            return Task.CompletedTask;
        });
        var scanner = new PurchaseScanner(new(directory), () => mail, protectedSink: sink);
        Assert.True((await scanner.ScanAsync("catalog", account, "secret",
            new() { CollectCodes = true, RetryDelay = TimeSpan.Zero }, Collect)).Completed);
        Assert.Equal(2, mail.Connections);
        AssertFullFinding();
    }

    [Fact]
    public async Task SensitivePreviewNeverWritesOrReturnsUnmaskedCodes()
    {
        AddSensitiveMessage();
        var sink = new TestSink((_, _) => throw new InvalidOperationException("Preview must not store values."));
        var scanner = new PurchaseScanner(new(directory), () => mail, protectedSink: sink);
        await scanner.PreviewAsync("catalog", account, "secret", new() { CollectCodes = true }, Collect);
        var finding = Assert.Single(results);
        Assert.Null(Assert.Single(finding.Codes).ProtectedReference);
        Assert.DoesNotContain("ABCDE-FGHIJ-KLM12", finding.ToString());
        Assert.DoesNotContain("ABCDE-FGHIJ-KLM12", Assert.Single(finding.Codes).MaskedDisplay);
        Assert.Null(Assert.Single(finding.Documents).ArtifactReference);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task ParsingLimitDoesNotPersistPendingCodes()
    {
        mail.Add("INBOX", 1, "limited@acme.test", MimeFixtures.Message(
            body: MimeFixtures.Receipt + "\nLicense key: ABCDE-FGHIJ-KLM12",
            attachments: [("one.pdf", MimeFixtures.Pdf(MimeFixtures.Receipt)),
                ("two.pdf", MimeFixtures.Pdf(MimeFixtures.Receipt))]));
        var writes = 0;
        var sink = new TestSink((_, _) => { writes++; return Task.CompletedTask; });
        var scanner = new PurchaseScanner(new(directory), () => mail, protectedSink: sink);
        await scanner.ScanAsync("catalog", account, "secret", new() { CollectCodes = true, MaxAttachments = 1 }, Collect);
        Assert.Equal(0, writes);
        Assert.Contains("inspection-limit-or-malformed-message", Assert.Single(results).Message.Evidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationDuringStorageRemainsCancellation(bool cancelPdf)
    {
        AddSensitiveMessage();
        using var caller = new CancellationTokenSource();
        var sink = new TestSink((isPdf, ct) =>
        {
            if (isPdf == cancelPdf) caller.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var scanner = new PurchaseScanner(new(directory), () => mail, protectedSink: sink);
        var result = await scanner.ScanAsync("catalog", account, "secret", new() { CollectCodes = true }, Collect, caller.Token);
        Assert.True(result.Cancelled);
        Assert.Empty(results);
    }

    private void AddSensitiveMessage() => mail.Add("INBOX", 1, "sensitive@acme.test",
        MimeFixtures.Message(body: MimeFixtures.Receipt + "\nLicense key: ABCDE-FGHIJ-KLM12",
            attachments: [("invoice.pdf", MimeFixtures.Pdf(MimeFixtures.Receipt))]));

    private void AssertFullFinding()
    {
        var finding = Assert.Single(results);
        Assert.DoesNotContain("inspection-limit-or-malformed-message", finding.Message.Evidence);
        Assert.Equal("protected-code", Assert.Single(finding.Codes).ProtectedReference);
        Assert.Equal("protected-pdf", Assert.Single(finding.Documents).ArtifactReference);
    }

    private sealed class TestSink(Func<bool, CancellationToken, Task> store) : IProtectedFindingSink
    {
        public async Task<string> StoreCodeAsync(string scopedKey, ReadOnlyMemory<char> value, CancellationToken cancellationToken)
        {
            await store(false, cancellationToken);
            return "protected-code";
        }

        public async Task<string> StorePdfAsync(string scopedKey, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            await store(true, cancellationToken);
            return "protected-pdf";
        }
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    private sealed class FakeTransport : IMailTransport
    {
        private readonly Dictionary<string, SortedDictionary<uint, byte[]>> folders = [];
        private string current = "INBOX";
        public uint Validity { get; set; } = 1;
        public int Failures { get; set; }
        public int Connections { get; private set; }
        public bool HeaderUnavailable { get; set; }
        public int BodyFetches { get; private set; }
        public void Add(string folder, uint uid, string? id, byte[]? message = null)
        {
            if (!folders.ContainsKey(folder)) folders[folder] = [];
            folders[folder][uid] = message ?? MimeFixtures.Message(id: id);
        }
        public Task ConnectAsync(ImapAccount account, string credential, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); Connections++; return Task.CompletedTask; }
        public Task<IReadOnlyList<MailFolderInfo>> ListFoldersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MailFolderInfo>>([new("INBOX", "Inbox", true)]);
        public Task<FolderSnapshot> OpenReadOnlyAsync(string folder, CancellationToken ct)
        { current = folder; return Task.FromResult(new FolderSnapshot(Validity, folders.GetValueOrDefault(folder)?.Keys.LastOrDefault() ?? 0)); }
        public Task<IReadOnlyList<MessageHeader>> FetchHeadersAsync(uint first, uint last, int maximumHeaderBytes, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<MessageHeader>>(folders[current].Where(p => p.Key >= first && p.Key <= last)
                .Select(p => new MessageHeader(p.Key, (uint)p.Value.Length, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), "orders@acme.test", "Documents", null, false, HeaderUnavailable)).ToArray());
        public Task<byte[]> FetchMessageAsync(uint uid, int maximumBytes, CancellationToken ct)
        { BodyFetches++; if (Failures-- > 0) throw new IOException("network failed"); return Task.FromResult(folders[current][uid]); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
