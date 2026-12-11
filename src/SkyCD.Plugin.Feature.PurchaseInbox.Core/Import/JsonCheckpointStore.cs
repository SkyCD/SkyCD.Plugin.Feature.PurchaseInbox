using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using System.Text.Json;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;

public sealed class FolderCheckpoint
{
    public uint UidValidity { get; set; }
    public uint Cursor { get; set; }
    public uint? RetryUid { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset? RetryAfter { get; set; }
}

public sealed class ScanCheckpoint
{
    public int Version { get; set; } = 1;
    public Dictionary<string, FolderCheckpoint> Folders { get; set; } = new(StringComparer.Ordinal);
    // Hashes and fixed outcome labels only. No subjects, codes, message bodies, URLs or credentials.
    public Dictionary<string, string> Outcomes { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>One exclusive file lease per catalog/account, including across store instances/processes.
/// A callback and its subsequent checkpoint form an at-least-once delivery transaction.
/// Use a private, local filesystem directory (not a shared/network filesystem).</summary>
public sealed class JsonCheckpointStore(string directory)
{
    private readonly string root = Path.GetFullPath(directory);

    public async Task<CheckpointLease> AcquireAsync(string catalogId, string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, MessageInspector.Hash(catalogId + "\0" + accountId) + ".json");
        FileStream lease;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break; }
            catch (IOException) { await Task.Delay(100, cancellationToken); }
        }
        try
        {
            ScanCheckpoint state;
            if (File.Exists(path))
            {
                await using var stream = File.OpenRead(path);
                state = await JsonSerializer.DeserializeAsync<ScanCheckpoint>(stream, cancellationToken: cancellationToken)
                    ?? throw new EmptyCheckpointException();
                if (state.Version != 1) throw new UnsupportedCheckpointVersionException(state.Version);
            }
            else state = new();
            return new(path, lease, state);
        }
        catch { lease.Dispose(); throw; }
    }
}

public sealed class CheckpointLease : IAsyncDisposable
{
    private readonly string path;
    private readonly FileStream lease;
    public ScanCheckpoint State { get; }
    internal CheckpointLease(string path, FileStream lease, ScanCheckpoint state)
    { this.path = path; this.lease = lease; State = state; }

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                8192, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, State, cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public ValueTask DisposeAsync() => lease.DisposeAsync();
}
