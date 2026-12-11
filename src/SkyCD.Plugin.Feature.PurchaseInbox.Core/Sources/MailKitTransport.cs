using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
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
        catch (MailKit.Security.AuthenticationException exception) { throw new MailConnectionException(ConnectionFailure.Authentication, exception); }
        catch (SslHandshakeException exception) { throw new MailConnectionException(ConnectionFailure.Certificate, exception); }
        catch (IOException exception) { throw new MailConnectionException(ConnectionFailure.Connectivity, exception); }
        catch (System.Net.Sockets.SocketException exception) { throw new MailConnectionException(ConnectionFailure.Connectivity, exception); }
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

    public async Task<IReadOnlyList<MessageHeader>> FetchHeadersAsync(uint first, uint last, int maximumHeaderBytes, CancellationToken cancellationToken)
    {
        var summaries = await folder!.FetchAsync(new UniqueIdRange(new(first), new(last)),
            MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.InternalDate, cancellationToken);
        var results = new List<MessageHeader>();
        foreach (var summary in summaries.Where(s => s.UniqueId.Id >= first && s.UniqueId.Id <= last))
        {
            var header = new MessageHeader(summary.UniqueId.Id, (uint)Math.Clamp(summary.Size ?? uint.MaxValue, 0, uint.MaxValue),
                summary.InternalDate, "", "", null, false);
            using var stream = await folder!.GetStreamAsync(summary.UniqueId, "HEADER", 0, checked(maximumHeaderBytes + 1), cancellationToken);
            try
            {
                var bytes = await ReadBoundedAsync(stream, maximumHeaderBytes, cancellationToken);
                using var input = new MemoryStream(bytes, false);
                var options = ParserOptions.Default.Clone();
                options.MaxMimeDepth = 32;
                using var message = await MimeMessage.LoadAsync(options, input, cancellationToken);
                header = header with { Sender = message.From.Mailboxes.FirstOrDefault()?.Address ?? "", Subject = message.Subject ?? "", MessageId = message.MessageId };
            }
            catch (Exception e) when (e is InspectionLimitException or FormatException)
            {
                header = header with { HeaderUnavailable = true };
            }
            results.Add(header);
        }
        return results;
    }

    public async Task<byte[]> FetchMessageAsync(uint uid, int maximumBytes, CancellationToken cancellationToken)
    {
        // This MailKit overload emits BODY.PEEK[]<offset.count>, never RFC822 or BODY[].
        using var stream = await folder!.GetStreamAsync(new UniqueId(uid), 0, checked(maximumBytes + 1), cancellationToken);
        return await ReadBoundedAsync(stream, maximumBytes, cancellationToken);
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximumBytes, CancellationToken cancellationToken)
    {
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
