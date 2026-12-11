using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Parsing;

public sealed class PdfWorkerTests
{
    [Fact]
    public async Task RealWorkerExtractsTextWithoutLoadingPdfPigInHost()
    {
        var result = await new PdfInspector().InspectAsync(MimeFixtures.Pdf(MimeFixtures.Receipt), new(), default);
        Assert.True(result.Parsed, result.ReviewReason);
        Assert.Contains("INV-123", result.Text);
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name!.StartsWith("UglyToad.PdfPig"));
    }

    [Fact]
    public async Task MalformedAndLimitsFailClosed()
    {
        var inspector = new PdfInspector();
        Assert.Equal("unreadable-or-encrypted-pdf", (await inspector.InspectAsync("%PDF-broken"u8.ToArray(), new(), default)).ReviewReason);
        Assert.Equal("invalid-or-oversized-pdf", (await inspector.InspectAsync(MimeFixtures.Pdf("hello"), new() { MaxAttachmentBytes = 10 }, default)).ReviewReason);
        Assert.Equal("pdf-page-limit", (await inspector.InspectAsync(MimeFixtures.Pdf("hello", 2), new() { MaxPdfPages = 1 }, default)).ReviewReason);
        Assert.Equal("pdf-text-limit", (await inspector.InspectAsync(MimeFixtures.Pdf(new string('a', 128)), new() { MaxTextCharacters = 128 }, default)).ReviewReason);
        var exact = await inspector.InspectAsync(MimeFixtures.Pdf(new string('a', 127)), new() { MaxTextCharacters = 128 }, default);
        Assert.True(exact.Parsed, exact.ReviewReason);
        Assert.Equal(128, exact.Text.Length);
    }

    [Fact]
    public async Task MissingWorkerOrLauncherNeverFallsBack()
    {
        var bytes = MimeFixtures.Pdf("Invoice");
        Assert.Equal("pdf-worker-unavailable", (await new PdfInspector(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dll"), PdfInspector.FindLauncher)
            .InspectAsync(bytes, new(), default)).ReviewReason);
        Assert.Equal("pdf-worker-unavailable", (await new PdfInspector(WorkerPath, () => null).InspectAsync(bytes, new(), default)).ReviewReason);
        Assert.Equal("pdf-worker-unavailable", (await new PdfInspector(WorkerPath, () => "dotnet").InspectAsync(bytes, new(), default)).ReviewReason);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PdfInspector().InspectAsync(bytes, new(), cancelled.Token));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    [InlineData(9)]
    public async Task ProtocolRejectsLengthBeforeReadingPayload(int length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidPdfWorkerFrameLengthException>(() => PdfWorkerProtocol.ReadAsync(stream, 8, default));
        Assert.Equal(4, stream.Position);
    }

    [Fact]
    public async Task ProtocolRejectsTruncatedPayload()
    {
        using var stream = new MemoryStream(new byte[] { 4, 0, 0, 0, 1 });
        await Assert.ThrowsAsync<EndOfStreamException>(() => PdfWorkerProtocol.ReadAsync(stream, 8, default));
    }

    [Theory]
    [InlineData("exit 9")]
    [InlineData("printf '\\377\\377\\377\\177'; sleep 30")]
    [InlineData("printf 'diagnostic-secret' >&2; exit 1")]
    [InlineData("i=0; while [ $i -lt 5000 ]; do printf x >&2; i=$((i+1)); done; sleep 30")]
    public async Task BrokenWorkerOutputFailsClosed(string script)
    {
        if (OperatingSystem.IsWindows()) return; // Unix shell is only a controlled test peer.
        using var peer = new Peer(script);
        var result = await peer.Inspector.InspectAsync(MimeFixtures.Pdf("Invoice"), new() { InspectionTimeout = TimeSpan.FromSeconds(5) }, default);
        Assert.False(result.Parsed);
        Assert.Empty(result.Text);
        Assert.Equal("pdf-worker-failed", result.ReviewReason);
    }

    [Theory]
    [InlineData("\\377\\377\\377\\177")]
    [InlineData("\\001\\000\\000\\000\\377")]
    [InlineData("\\002\\000\\000\\000\\003x")]
    [InlineData("\\001\\000\\000\\000\\003extra")]
    public async Task InvalidResponseFramesFailClosed(string response)
    {
        if (OperatingSystem.IsWindows()) return;
        using var peer = new Peer("printf '\\007\\000\\000\\000SKYPDF1'\ndd of=/dev/null 2>/dev/null\nprintf '" + response + "'\nsleep 30");
        var result = await peer.Inspector.InspectAsync(MimeFixtures.Pdf("Invoice"), new(), default);
        Assert.Equal("pdf-worker-failed", result.ReviewReason);
        Assert.Empty(result.Text);
    }

    [Fact]
    public async Task DeadlineAlsoCoversExitAfterValidResponse()
    {
        if (OperatingSystem.IsWindows()) return;
        using var peer = new Peer("printf '\\007\\000\\000\\000SKYPDF1'\ndd of=/dev/null 2>/dev/null\nprintf '\\001\\000\\000\\000\\003'\nexec 1>&-\nsleep 30");
        var result = await peer.Inspector.InspectAsync(MimeFixtures.Pdf("Invoice"), new() { InspectionTimeout = TimeSpan.FromSeconds(1) }, default);
        Assert.Equal("pdf-time-limit", result.ReviewReason);
    }

    [Fact]
    public async Task DeadlineCoversBlockedRequestWrite()
    {
        if (OperatingSystem.IsWindows()) return;
        using var peer = new Peer("printf '\\007\\000\\000\\000SKYPDF1'\nsleep 30");
        var bytes = new byte[1024 * 1024];
        "%PDF-"u8.CopyTo(bytes);
        var result = await peer.Inspector.InspectAsync(bytes, new() { InspectionTimeout = TimeSpan.FromSeconds(1) }, default);
        Assert.Equal("pdf-time-limit", result.ReviewReason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeadlineAndCancellationKillWorkerTree(bool cancel, bool afterHandshake)
    {
        if (OperatingSystem.IsWindows()) return;
        var script = afterHandshake ? "printf '\\007\\000\\000\\000SKYPDF1'\n" : "";
        using var peer = new Peer(script + "sleep 30 &\nprintf '%s %s' $$ $! > pids\nwait");
        using var cancellation = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var pending = peer.Inspector.InspectAsync(MimeFixtures.Pdf("Invoice"), new()
        {
            InspectionTimeout = cancel ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(1)
        }, cancellation.Token);
        var pidsPath = Path.Combine(peer.DirectoryPath, "pids");
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!File.Exists(pidsPath) || new FileInfo(pidsPath).Length == 0) await Task.Delay(10, startup.Token);
        var pids = (await File.ReadAllTextAsync(pidsPath)).Split(' ').Select(int.Parse).ToArray();
        if (cancel)
        {
            cancellation.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else Assert.Equal("pdf-time-limit", (await pending).ReviewReason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        // Kill requests termination of descendants but waiting for the root does not reap them.
        var termination = Stopwatch.StartNew();
        while (pids.Any(IsRunning) && termination.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
        foreach (var pid in pids) Assert.False(IsRunning(pid), $"Worker process {pid} survived termination");
    }

    [Fact]
    public async Task PackageContainsFullPublishOutputAndExtractedWorkerRuns()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SkyCD.Plugin.Feature.PurchaseInbox.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var project = Path.Combine(root.FullName, "src/SkyCD.Plugin.Feature.PurchaseInbox/SkyCD.Plugin.Feature.PurchaseInbox.csproj");
        using var temporary = new Peer("");
        using var pack = new Process
        {
            StartInfo = new ProcessStartInfo(PdfInspector.FindLauncher()!)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "pack", project, "--no-build", "--configuration", configuration, "--output", temporary.DirectoryPath }
            }
        };
        pack.Start();
        var stdout = pack.StandardOutput.ReadToEndAsync();
        var stderr = pack.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await pack.WaitForExitAsync(timeout.Token); }
        finally { if (!pack.HasExited) pack.Kill(true); }
        Assert.True(pack.ExitCode == 0, await stdout + await stderr);
        var package = Assert.Single(Directory.GetFiles(temporary.DirectoryPath, "*.nupkg"));
        using var archive = ZipFile.OpenRead(package);
        const string prefix = "lib/net10.0/pdf-worker/";
        var published = Path.Combine(root.FullName, "src/SkyCD.PurchaseInbox.PdfWorker/bin", configuration, "net10.0/publish");
        foreach (var file in Directory.GetFiles(published, "*", SearchOption.AllDirectories))
            Assert.Contains(archive.Entries, entry => entry.FullName == prefix + Path.GetRelativePath(published, file).Replace('\\', '/'));
        Assert.NotNull(archive.GetEntry(prefix + "SkyCD.PurchaseInbox.PdfWorker.runtimeconfig.json"));
        Assert.NotNull(archive.GetEntry(prefix + "SkyCD.PurchaseInbox.PdfWorker.deps.json"));
        Assert.NotNull(archive.GetEntry(prefix + "UglyToad.PdfPig.dll"));
        Assert.Null(archive.GetEntry(prefix + "SkyCD.PurchaseInbox.PdfWorker.exe"));
        Assert.Null(archive.GetEntry(prefix + "SkyCD.PurchaseInbox.PdfWorker"));
        Assert.Null(archive.GetEntry("lib/net10.0/UglyToad.PdfPig.dll"));
        var extracted = Path.Combine(temporary.DirectoryPath, "extracted");
        ZipFile.ExtractToDirectory(package, extracted);
        var inspector = new PdfInspector(Path.Combine(extracted, prefix, "SkyCD.PurchaseInbox.PdfWorker.dll"), PdfInspector.FindLauncher);
        Assert.True((await inspector.InspectAsync(MimeFixtures.Pdf("Invoice"), new(), default)).Parsed);
    }

    private static string WorkerPath => Path.Combine(AppContext.BaseDirectory, "pdf-worker", "SkyCD.PurchaseInbox.PdfWorker.dll");

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            // Orphaned Linux zombies are terminated, awaiting the container's init reaper.
            if (OperatingSystem.IsLinux())
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                return !stat[(stat.LastIndexOf(')') + 2)..].StartsWith("Z", StringComparison.Ordinal);
            }
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) when (OperatingSystem.IsLinux() && !Directory.Exists($"/proc/{pid}")) { return false; }
    }

    private sealed class Peer : IDisposable
    {
        internal string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "skycd-pdf-test-" + Guid.NewGuid());
        internal PdfInspector Inspector { get; }
        internal Peer(string script)
        {
            Directory.CreateDirectory(DirectoryPath);
            var file = Path.Combine(DirectoryPath, "peer.sh");
            File.WriteAllText(file, script, new UTF8Encoding(false));
            Inspector = new PdfInspector(file, () => "/bin/sh");
        }
        public void Dispose() => Directory.Delete(DirectoryPath, true);
    }
}
