using System.Security.Cryptography;
using System.Text;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Import;

// Values are plain strings here; the host protects the containing catalog property.
public sealed class ProtectedFindingSink(string sourceId,
    Func<string, string, CancellationToken, Task> save) : IProtectedFindingSink
{
    public Task<string> StoreCodeAsync(string scopedKey, ReadOnlyMemory<char> value, CancellationToken cancellationToken)
        => StoreAsync("code:" + scopedKey, value.ToString(), cancellationToken);
    public Task<string> StorePdfAsync(string scopedKey, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => StoreAsync("pdf:" + scopedKey, Convert.ToBase64String(bytes.Span), cancellationToken);

    public async Task<string> StoreAsync(string key, string value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reference = sourceId + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await save(reference, value, token);
        return reference;
    }
}
