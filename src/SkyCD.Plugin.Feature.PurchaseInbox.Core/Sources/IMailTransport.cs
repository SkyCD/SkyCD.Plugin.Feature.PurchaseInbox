using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;

/// <summary>A session, never shared concurrently. Implementations must not mutate server state.</summary>
public interface IMailTransport : IAsyncDisposable
{
    Task ConnectAsync(ImapAccount account, string credential, CancellationToken cancellationToken);
    Task<IReadOnlyList<MailFolderInfo>> ListFoldersAsync(CancellationToken cancellationToken);
    Task<FolderSnapshot> OpenReadOnlyAsync(string folder, CancellationToken cancellationToken);
    // A numeric UID window (not sequence numbers), inclusive at both ends.
    Task<IReadOnlyList<MessageHeader>> FetchHeadersAsync(uint first, uint last, int maximumHeaderBytes, CancellationToken cancellationToken);
    Task<byte[]> FetchMessageAsync(uint uid, int maximumBytes, CancellationToken cancellationToken);
}
