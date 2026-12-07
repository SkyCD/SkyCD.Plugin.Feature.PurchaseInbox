using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Imap;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Parsing;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Sources;

public sealed class ReadOnlyImapTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlledTlsServerObservesExamineAndBodyPeekWithoutFlagChanges(bool initiallySeen)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var commands = new List<string>();
        var seen = initiallySeen;
        var bytes = MimeFixtures.Message();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var ssl = new SslStream(socket.GetStream());
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, timeout.Token);
            using var reader = new StreamReader(ssl, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(ssl, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("* OK [CAPABILITY IMAP4rev1 AUTH=PLAIN SASL-IR] controlled test server");
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                var tag = line.Split(' ')[0];
                // Do not retain authentication arguments, even synthetic credentials.
                var command = line[(tag.Length + 1)..];
                commands.Add(command.StartsWith("AUTHENTICATE", StringComparison.Ordinal) ? "AUTHENTICATE" : command);
                if (command.StartsWith("CAPABILITY")) await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 AUTH=PLAIN SASL-IR");
                else if (command.StartsWith("AUTHENTICATE")) { }
                else if (command.StartsWith("LIST")) await writer.WriteLineAsync("* LIST (\\Inbox) \"/\" \"INBOX\"");
                else if (command.StartsWith("EXAMINE"))
                {
                    await writer.WriteLineAsync("* FLAGS (\\Seen \\Answered)");
                    await writer.WriteLineAsync("* 1 EXISTS");
                    await writer.WriteLineAsync("* 0 RECENT");
                    await writer.WriteLineAsync("* OK [UIDVALIDITY 7] stable");
                    await writer.WriteLineAsync("* OK [UIDNEXT 2] next");
                    await writer.WriteLineAsync($"{tag} OK [READ-ONLY] examined");
                    continue;
                }
                else if (command.StartsWith("UID FETCH"))
                {
                    if (command.Contains("BODY.PEEK[]"))
                    {
                        await writer.WriteLineAsync($"* 1 FETCH (UID 1 BODY[]<0> {{{bytes.Length}}}");
                        await ssl.WriteAsync(bytes, timeout.Token);
                        await writer.WriteLineAsync(")");
                    }
                    else if (command.Contains("BODY[]")) { seen = true; throw new InvalidOperationException("Marking fetch"); }
                    else
                    {
                        await writer.WriteLineAsync($"* 1 FETCH (UID 1 RFC822.SIZE {bytes.Length} INTERNALDATE \"01-Jan-2020 12:00:00 +0000\" ENVELOPE (\"Wed, 01 Jan 2020 12:00:00 +0000\" \"Documents\" ((\"Acme\" NIL \"orders\" \"acme.test\")) NIL NIL NIL NIL NIL NIL \"<receipt@acme.test>\") BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" 100 5))");
                    }
                }
                else throw new InvalidOperationException("Unexpected IMAP command: " + command.Split(' ')[0]);
                await writer.WriteLineAsync($"{tag} OK complete");
            }
        }, timeout.Token);
        var client = new ImapClient();
        // Trust only this ephemeral local CA, still require hostname, expiry, signatures and a valid chain.
        client.ServerCertificateValidationCallback = (_, remote, _, errors) =>
        {
            if (remote == null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(certificate);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            using var leaf = new X509Certificate2(remote);
            return chain.Build(leaf);
        };
        await using (var transport = new MailKitTransport(client))
        {
            await transport.ConnectAsync(new("a", "Local", "localhost", port, ImapTlsMode.ImplicitTls, "test"), "test-password", timeout.Token);
            Assert.Single(await transport.ListFoldersAsync(timeout.Token));
            var snapshot = await transport.OpenReadOnlyAsync("INBOX", timeout.Token);
            Assert.Equal(7u, snapshot.UidValidity);
            Assert.Single(await transport.FetchHeadersAsync(1, 1, timeout.Token));
            Assert.Equal(bytes, await transport.FetchMessageAsync(1, bytes.Length + 1, timeout.Token));
        }
        await server;
        Assert.Equal(initiallySeen, seen);
        Assert.Contains(commands, c => c.StartsWith("EXAMINE"));
        Assert.Contains(commands, c => c.Contains("BODY.PEEK[]<0."));
        Assert.DoesNotContain(commands, c => c.StartsWith("SELECT") || c.Contains("STORE") || c.Contains("EXPUNGE") || c.Contains("MOVE"));
    }
}
