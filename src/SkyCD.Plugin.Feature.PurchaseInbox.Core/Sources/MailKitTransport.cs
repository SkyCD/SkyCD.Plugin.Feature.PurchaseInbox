using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;

public sealed class MailKitTransport : IMailTransport
{
    private readonly ImapClient client;
    private IMailFolder? folder;

    public MailKitTransport() : this(new ImapClient { Timeout = 30000 }) { }
    internal MailKitTransport(ImapClient client) => this.client = client;

    public async Task ConnectAsync(ImapAccount account, string credential, CancellationToken cancellationToken)
    {
        account.Validate();
        try
        {
            await client.ConnectAsync(account.Host, account.Port,
                account.Tls == ImapTlsMode.ImplicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
                cancellationToken);
            await client.AuthenticateAsync(account.Username, credential, cancellationToken);
        }
        catch (MailKit.Security.AuthenticationException) { throw new MailConnectionException(ConnectionFailure.Authentication); }
        catch (SslHandshakeException) { throw new MailConnectionException(ConnectionFailure.Certificate); }
        catch (IOException) { throw new MailConnectionException(ConnectionFailure.Connectivity); }
        catch (System.Net.Sockets.SocketException) { throw new MailConnectionException(ConnectionFailure.Connectivity); }
    }

    public async Task<IReadOnlyList<MailFolderInfo>> ListFoldersAsync(CancellationToken cancellationToken)
    {
        var results = new List<MailFolderInfo>();
        foreach (var ns in client.PersonalNamespaces)
            foreach (var item in await client.GetFoldersAsync(ns, cancellationToken: cancellationToken))
                if (!item.Attributes.HasFlag(FolderAttributes.NoSelect))
                    results.Add(new(item.FullName, item.Name, item.Attributes.HasFlag(FolderAttributes.Inbox)));
        return results;
    }

    public async Task<FolderSnapshot> OpenReadOnlyAsync(string name, CancellationToken cancellationToken)
    {
        if (folder?.IsOpen == true) await folder.CloseAsync(false, cancellationToken);
        folder = await client.GetFolderAsync(name, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        uint lastUid = 0;
        if (folder.Count != 0)
        {
            if (folder.UidNext is { } next) lastUid = next.Id - 1;
            else
            {
                var last = await folder.FetchAsync(folder.Count - 1, folder.Count - 1, MessageSummaryItems.UniqueId, cancellationToken);
                lastUid = last.LastOrDefault()?.UniqueId.Id ?? 0;
            }
        }
        return new(folder.UidValidity, lastUid);
    }

    public async Task<IReadOnlyList<MessageHeader>> FetchHeadersAsync(uint first, uint last, CancellationToken cancellationToken)
    {
        var summaries = await folder!.FetchAsync(new UniqueIdRange(new(first), new(last)),
            MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Size |
            MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure, cancellationToken);
        return summaries.Where(s => s.UniqueId.Id >= first && s.UniqueId.Id <= last).Select(s =>
            new MessageHeader(s.UniqueId.Id, (uint)Math.Clamp(s.Size ?? uint.MaxValue, 0, uint.MaxValue), s.InternalDate,
                s.Envelope?.From.Mailboxes.FirstOrDefault()?.Address ?? "", s.Envelope?.Subject ?? "",
                s.Envelope?.MessageId, s.Attachments.Any(a => a.ContentType.IsMimeType("application", "pdf") ||
                    (a.FileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ?? false)))).ToArray();
    }

    public async Task<byte[]> FetchMessageAsync(uint uid, int maximumBytes, CancellationToken cancellationToken)
    {
        // This MailKit overload emits BODY.PEEK[]<offset.count>, never RFC822 or BODY[].
        using var stream = await folder!.GetStreamAsync(new UniqueId(uid), 0, checked(maximumBytes + 1), cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (output.Length + count > maximumBytes) throw new InspectionLimitException();
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        return output.ToArray();
    }

    public ValueTask DisposeAsync()
    {
        // No CLOSE/EXPUNGE command. Disconnecting cannot change flags.
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
