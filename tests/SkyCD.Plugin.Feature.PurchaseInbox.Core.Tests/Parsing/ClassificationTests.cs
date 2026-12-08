using System.Text;
using System.Text.Json;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Import;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;
using Xunit;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Parsing;

public sealed class ClassificationTests
{
    [Theory]
    [InlineData("Invoice", DocumentType.Invoice)]
    [InlineData("Credit note", DocumentType.CreditNote)]
    [InlineData("Receipt", DocumentType.Receipt)]
    [InlineData("Pro forma invoice", DocumentType.ProForma)]
    [InlineData("Order confirmation", DocumentType.OrderConfirmation)]
    public void ClassifiesPurchaseDocuments(string heading, DocumentType expected)
    {
        var result = new PurchaseClassifier().Classify(heading + "\nSeller: Acme\nOrder # 1234\nTotal: EUR 20.00", true);
        Assert.Equal(expected, result.Type);
        Assert.Equal(Disposition.Import, result.Disposition);
        Assert.Equal(20m, result.Total);
    }

    [Theory]
    [InlineData("User manual", DocumentType.Manual)]
    [InlineData("Terms and conditions", DocumentType.Terms)]
    [InlineData("Price quote", DocumentType.Quote)]
    public void NeighboringDocumentsNeverBecomeInvoices(string heading, DocumentType expected)
    {
        var result = new PurchaseClassifier().Classify(heading + "\ninvoice example\nSeller: Acme\nOrder # 1234\nTotal: EUR 20.00", true);
        Assert.Equal(expected, result.Type);
        Assert.Equal(Disposition.Skip, result.Disposition);
    }

    [Theory]
    [InlineData("Password reset. Sign-in code: 123456")]
    [InlineData("Newsletter: save 25% with coupon 12345678")]
    [InlineData("Your shipping notification")]
    public void RejectsUnrelatedMessages(string text) => Assert.Equal(Disposition.Skip, new PurchaseClassifier().Classify(text).Disposition);

    [Fact]
    public void LinksPreserveSignedBytesButDoNotSerializeOrLogTokens()
    {
        const string url = "https://cdn.example.test/a.exe?sig=a%2Fb%2B&token=secret";
        var links = new LinkClassifier().Classify("", $"<a href='{url.Replace("&", "&amp;")}'>Download installer</a><a href='https://evil.test/'>https://good.test/</a><a href='https://a.test/unsubscribe'>unsubscribe</a>", true);
        Assert.Equal(url, links[0].OriginalUrl);
        Assert.Equal(LinkType.Installer, links[0].Type);
        Assert.True(links[1].RequiresReview);
        Assert.Equal(LinkType.Irrelevant, links[2].Type);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(links));
        Assert.DoesNotContain("secret", links[0].ToString());
    }

    [Fact]
    public async Task WeakSubjectStillInspectsEachPdfAndPreservesOriginals()
    {
        var bytes = MimeFixtures.Message("Please see attached", attachments:
            [("document.pdf", MimeFixtures.Pdf(MimeFixtures.Receipt)), ("manual.pdf", MimeFixtures.Pdf("User manual")),
             ("terms.pdf", MimeFixtures.Pdf("Terms and conditions")), ("broken.pdf", Encoding.ASCII.GetBytes("%PDF-broken"))]);
        var result = await Inspect(bytes);
        Assert.Equal(4, result.Documents.Count);
        Assert.Equal(DocumentType.Invoice, result.Documents[0].Classification.Type);
        Assert.Equal(DocumentType.Manual, result.Documents[1].Classification.Type);
        Assert.Equal(Disposition.Skip, result.Documents[2].Classification.Disposition);
        Assert.Equal(Disposition.Review, result.Documents[3].Classification.Disposition);
    }

    [Fact]
    public async Task CodesGoOnlyToProtectedSinkAndPreviewNeverWrites()
    {
        const string key = "ABCD-1234-EFGH-5678";
        var bytes = MimeFixtures.Message(MimeFixtures.Receipt + "\nLicense key: " + key + "\nSign-in code: 123456\nOrder # 999999");
        var sink = new Sink();
        var result = await Inspect(bytes, sink, false, true);
        Assert.Equal(key, Assert.Single(sink.Codes));
        Assert.Equal("••••-5678", Assert.Single(result.Codes).MaskedDisplay);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(result));
        sink.Codes.Clear();
        var preview = await Inspect(bytes, sink, true, true);
        Assert.Empty(sink.Codes);
        Assert.Null(Assert.Single(preview.Codes).ProtectedReference);
        Assert.Empty((await Inspect(bytes, sink, false, false)).Codes);
    }

    [Fact]
    public async Task PdfRejectsInvalidSignatureAndEmptyImageOnlyDocument()
    {
        var inspector = new PdfInspector();
        Assert.False((await inspector.InspectAsync([1, 2, 3], new(), default)).Parsed);
        Assert.Equal("image-only-pdf", (await inspector.InspectAsync(MimeFixtures.Pdf(""), new(), default)).ReviewReason);
    }

    [Fact]
    public async Task NoIdFingerprintIncludesAttachmentContents()
    {
        var first = await Inspect(MimeFixtures.Message("Attached", null, attachments: [("a.pdf", MimeFixtures.Pdf("Invoice # INV-001"))]));
        var second = await Inspect(MimeFixtures.Message("Attached", null, attachments: [("a.pdf", MimeFixtures.Pdf("Invoice # INV-002"))]));
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task DifferentOrdersForSameProductDoNotMerge()
    {
        var first = await Inspect(MimeFixtures.Message());
        var second = await Inspect(MimeFixtures.Message(MimeFixtures.Receipt.Replace("ORD-456", "ORD-789"), "other@acme.test"));
        Assert.NotEqual(first.PurchaseId, second.PurchaseId);
        Assert.Equal(first.Message.Product, second.Message.Product);
    }

    [Fact]
    public async Task MultipleOrderAssociationsRemainInReview()
    {
        var result = await Inspect(MimeFixtures.Message(attachments: [("second.pdf", MimeFixtures.Pdf(MimeFixtures.Receipt.Replace("ORD-456", "ORD-789")))]));
        Assert.Equal(result.Id, result.PurchaseId);
        Assert.Contains("multiple-order-associations", result.Message.Evidence);
        Assert.Equal(Disposition.Review, result.Message.Disposition);
    }

    [Fact]
    public async Task MissingProtectedStorageKeepsOnlyMaskedDetection()
    {
        var result = await Inspect(MimeFixtures.Message(MimeFixtures.Receipt + "\nLicense key: ABCD-1234-EFGH-5678"), preview: false, codes: true);
        Assert.Null(Assert.Single(result.Codes).ProtectedReference);
        Assert.Equal("Editor Pro", result.Codes[0].Product);
    }

    [Fact]
    public void RepeatedCodeCannotLeakIntoProductMetadata()
    {
        const string key = "ABCD-1234-EFGH-5678";
        var result = new PurchaseClassifier().Classify(MimeFixtures.Receipt + "\nLicense key: " + key + "\nSeller: " + key);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(result));
        Assert.Equal("[redacted]", CodeDetector.Redact("License key: " + key + "\n" + key).Split('\n')[1]);
    }

    [Theory]
    [InlineData("Publisher at links.test <orders@SHOP.Example.test>", "shop.example.test")]
    [InlineData("orders@Shop.Example.test.", "shop.example.test")]
    [InlineData("", null)]
    public async Task SenderDomainComesOnlyFromActualFromMailbox(string from, string? domain)
    {
        var mime = Encoding.UTF8.GetBytes($"From: {from}\r\nMessage-Id: <stable@example.test>\r\nSubject: Invoice\r\nContent-Type: text/plain\r\n\r\nInvoice number: INV-123\r\nPublisher: publisher.test\r\nTotal: EUR 20.00\r\nDownload: https://links.test/download\r\n");
        var finding = await Inspect(mime);
        Assert.Equal(domain, finding.Provenance.SenderDomain);
        Assert.Null(finding.Message.Seller);
        var restored = JsonSerializer.Deserialize<PurchaseFinding>(JsonSerializer.Serialize(finding))!;
        Assert.Equal(domain, restored.Provenance.SenderDomain);
        Assert.Equal(finding.Id, finding.PurchaseId);
    }

    [Theory]
    [InlineData(" HTTPS://shop.test/path ")]
    [InlineData("Seller <orders@shop.test>")]
    [InlineData("orders@shop.test")]
    [InlineData("127.0.0.1")]
    [InlineData("bad..test")]
    [InlineData("-bad.test")]
    public void InvalidDomainRulesAreRejected(string input)
        => Assert.Null(Core.Sources.SenderDomains.Normalize(input));

    internal static Task<PurchaseFinding> Inspect(byte[] bytes, Sink? sink = null, bool preview = true, bool codes = false)
        => new MessageInspector().InspectAsync(bytes, new(1, (uint)bytes.Length, DateTimeOffset.UtcNow, "orders@acme.test", "Documents", null, true),
            new("account", "catalog", "INBOX", 1, 1, DateTimeOffset.UtcNow, ""), new() { CollectCodes = codes }, sink, preview, default);

    internal sealed class Sink : IProtectedFindingSink
    {
        public List<string> Codes { get; } = [];
        public Task<string> StoreCodeAsync(string key, ReadOnlyMemory<char> value, CancellationToken ct)
        { Codes.Add(value.ToString()); return Task.FromResult("protected:" + key); }
        public Task<string> StorePdfAsync(string key, ReadOnlyMemory<byte> bytes, CancellationToken ct) => Task.FromResult("artifact:" + key);
    }
}
