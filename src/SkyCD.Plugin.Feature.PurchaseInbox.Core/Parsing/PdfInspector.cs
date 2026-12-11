using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

public sealed record PdfInspection(bool Parsed, string Text, string? ReviewReason);

public interface IPdfInspector
{
    Task<PdfInspection> InspectAsync(byte[] bytes, ScanOptions options, CancellationToken cancellationToken);
}

/// <summary>Runs the parser in a disposable process. The GC heap limit is not an OS memory
/// limit or a sandbox: native allocations and other process resources are not bounded by it.</summary>
public sealed class PdfInspector : IPdfInspector
{
    private readonly string workerPath;
    private readonly Func<string?> findLauncher;

    public PdfInspector() : this(Path.Combine(Path.GetDirectoryName(typeof(PdfInspector).Assembly.Location)!,
        "pdf-worker", "SkyCD.PurchaseInbox.PdfWorker.dll"), FindLauncher)
    { }

    internal PdfInspector(string workerPath, Func<string?> findLauncher)
    {
        this.workerPath = workerPath;
        this.findLauncher = findLauncher;
    }

    public async Task<PdfInspection> InspectAsync(byte[] bytes, ScanOptions options, CancellationToken cancellationToken)
    {
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length > options.MaxAttachmentBytes || bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            return new(false, "", "invalid-or-oversized-pdf");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.InspectionTimeout);
        var ct = deadline.Token;
        // The launch is included in the deadline. If the OS delays Process.Start, its owned
        // task still kills/reaps the child as soon as Start returns; never abandon ownership.
        var operation = Task.Run(() => RunAsync(bytes, options, ct), CancellationToken.None);
        try
        {
            var result = await operation.WaitAsync(ct);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException)
        {
            // Allow bounded tree termination/reaping, independently of the cancelled token.
            try { await operation.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { /* No document or runtime diagnostics are exposed. */ }
            cancellationToken.ThrowIfCancellationRequested();
            return new(false, "", "pdf-time-limit");
        }
    }

    private async Task<PdfInspection> RunAsync(byte[] bytes, ScanOptions options, CancellationToken ct)
    {
        using var process = new Process();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = io.Token;
        var started = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var launcher = findLauncher();
            if (!Path.IsPathFullyQualified(workerPath) || !File.Exists(workerPath)
                || launcher == null || !Path.IsPathFullyQualified(launcher) || !File.Exists(launcher))
                return new(false, "", "pdf-worker-unavailable");
            var start = new ProcessStartInfo(launcher)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(workerPath)!
            };
            start.ArgumentList.Add(workerPath);
            // Ignore inherited GC overrides (including per-heap limits), startup hooks and
            // runtime probing overrides. Never search PATH or accept an environment launcher.
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase))
                    start.Environment.Remove(key);
            start.Environment["DOTNET_GCHeapHardLimit"] = "10000000"; // Hex: 256 MiB, managed heap only.
            start.Environment["DOTNET_EnableDiagnostics"] = "0";
            start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
            process.StartInfo = start;
            started = process.Start();
            if (!started) return new(false, "", "pdf-worker-unavailable");
            ct.ThrowIfCancellationRequested();
            var exchange = ExchangeAsync(process, bytes, options, ct);
            var errors = DiscardDiagnosticsAsync(process.StandardError.BaseStream, ct);
            var pending = new List<Task> { exchange, errors, process.WaitForExitAsync(ct) };
            while (pending.Count != 0)
            {
                var completed = await Task.WhenAny(pending);
                await completed; // Fail immediately on malformed/excess output; do not wait for a hung peer.
                pending.Remove(completed);
            }
            ct.ThrowIfCancellationRequested();
            return process.ExitCode == 0 ? await exchange : new(false, "", "pdf-worker-failed");
        }
        catch (OperationCanceledException) { return new(false, "", "pdf-time-limit"); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return new(false, "", "pdf-worker-failed");
        }
        finally
        {
            await io.CancelAsync();
            if (started)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await process.WaitForExitAsync(reap.Token); }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static async Task<PdfInspection> ExchangeAsync(Process process, byte[] bytes, ScanOptions options, CancellationToken ct)
    {
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        var hello = await PdfWorkerProtocol.ReadAsync(output, PdfWorkerProtocol.Hello.Length, ct);
        if (!hello.AsSpan().SequenceEqual(PdfWorkerProtocol.Hello)) throw new InvalidPdfWorkerHandshakeException();
        var limits = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(limits, options.MaxPdfPages);
        BinaryPrimitives.WriteInt32LittleEndian(limits.AsSpan(4), options.MaxTextCharacters);
        await PdfWorkerProtocol.WriteAsync(input, limits, ct);
        await PdfWorkerProtocol.WriteAsync(input, bytes, ct);
        process.StandardInput.Close();
        var result = await PdfWorkerProtocol.ReadAsync(output, checked(1 + options.MaxTextCharacters * 4), ct);
        var status = result[0];
        if (status >= PdfWorkerProtocol.Reasons.Length || (status != 0 && result.Length != 1)) throw new InvalidPdfWorkerStatusException();
        var text = PdfWorkerProtocol.Utf8.GetString(result.AsSpan(1));
        if (text.Length > options.MaxTextCharacters || (status == 0 && string.IsNullOrWhiteSpace(text))) throw new InvalidPdfWorkerTextException();
        // No additional output is permitted, and exit/EOF must arrive before the deadline.
        if (await output.ReadAsync(new byte[1], ct) != 0) throw new UnexpectedPdfWorkerOutputException();
        return new(status == 0, text, status == 0 ? null : PdfWorkerProtocol.Reasons[status]);
    }

    private static async Task DiscardDiagnosticsAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[1024];
        var total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) != 0)
            if ((total += count) > 4096) throw new PdfWorkerDiagnosticsLimitException();
        // Never log child diagnostics: they can contain document data or passwords.
    }

    internal static string? FindLauncher()
    {
        // The loaded runtime and OS installation locations are trusted; PATH, CWD and
        // DOTNET_ROOT are deliberately not launcher discovery sources.
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var roots = new List<string>();
        // A self-contained host's runtime directory is not an installed shared runtime.
        if (runtime.Parent?.Name == "Microsoft.NETCore.App" && runtime.Parent.Parent?.Name == "shared")
            roots.Add(runtime.Parent.Parent.Parent!.FullName);
        if (OperatingSystem.IsWindows())
            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
        else
            roots.AddRange(["/usr/share/dotnet", "/usr/lib/dotnet", "/usr/local/share/dotnet"]);
        return roots.Select(root => Path.Combine(root, name)).FirstOrDefault(File.Exists);
    }
}
