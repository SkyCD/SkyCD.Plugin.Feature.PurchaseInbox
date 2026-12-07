using System.Globalization;
using System.Text.RegularExpressions;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

public sealed class PurchaseClassifier
{
    internal static Match Match(string text, string pattern) => Regex.Match(text, pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));
    internal static bool Has(string text, string pattern) => Match(text, pattern).Success;
    private static string? Field(string text, string pattern)
    {
        var value = Match(text, pattern).Groups[1].Value.Trim();
        return value.Length == 0 ? null : value;
    }

    public Classification Classify(string text, bool document = false)
    {
        if (text.Length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(text));
        // Remove license candidates before extracting any ordinary catalog fields.
        text = CodeDetector.Redact(text);
        var type = Has(text, @"\b(credit note|credit memo|gutschrift)\b") ? DocumentType.CreditNote
            : Has(text, @"\b(pro[ -]?forma)\b") ? DocumentType.ProForma
            : Has(text, @"\b(user manual|user guide|installation guide)\b") ? DocumentType.Manual
            : Has(text, @"\b(terms and conditions|privacy policy|license agreement)\b") ? DocumentType.Terms
            : Has(text, @"\b(quotation|price quote)\b") ? DocumentType.Quote
            : Has(text, @"\b(invoice|rechnung|sąskaita|facture|factura)\b") ? DocumentType.Invoice
            : Has(text, @"\b(receipt|payment received|paid successfully)\b") ? DocumentType.Receipt
            : Has(text, @"\b(order confirmation|thank you for your (order|purchase))\b") ? DocumentType.OrderConfirmation
            : DocumentType.Unknown;
        var seller = Field(text, @"(?:seller|merchant|sold by|supplier)\s*:\s*([^\r\n:]{2,80})");
        var product = Field(text, @"(?:product|software)\s*:\s*([^\r\n:]{2,100})");
        var order = Field(text, @"\border\s*(?:number|no\.?|id|#)\s*[:#]?\s*([a-z0-9][a-z0-9-]{2,50})\b");
        var invoice = Field(text, @"\b(?:invoice|receipt|credit note)\s*(?:number|no\.?|id|#)\s*[:#]?\s*([a-z0-9][a-z0-9-]{2,50})\b");
        var amount = Match(text, @"\b(?:grand total|total|amount paid)\s*:?\s*(USD|EUR|GBP)\s*([0-9]{1,9}(?:\.[0-9]{2})?)\b");
        string? currency = amount.Success ? amount.Groups[1].Value.ToUpperInvariant() : null;
        decimal? total = amount.Success && decimal.TryParse(amount.Groups[2].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        var evidence = new List<string>();
        var score = 0d;
        if (type != DocumentType.Unknown) { score += .3; evidence.Add("document-heading"); }
        if (order != null || invoice != null) { score += .25; evidence.Add("document-identifier"); }
        if (seller != null) { score += .15; evidence.Add("explicit-seller"); }
        if (total.HasValue) { score += .25; evidence.Add("currency-total"); }
        if (Has(text, @"\b(paid|payment received|purchase|download your|license key)\b")) { score += .1; evidence.Add("purchase-language"); }
        if (Has(text, @"\b(password reset|sign[ -]in code|one[ -]time|newsletter|unsubscribe|shipping notification)\b") && total == null && order == null && invoice == null)
        { score = 0; evidence.Add("non-purchase-context"); }
        if (type is DocumentType.Manual or DocumentType.Terms or DocumentType.Marketing or DocumentType.Quote)
        { score = 0; evidence.Add("not-a-purchase-document"); }
        // A PDF must stand on its own evidence, never inherit its email's invoice score.
        var disposition = score >= .8 && (!document || seller != null) ? Disposition.Import : score >= .3 ? Disposition.Review : Disposition.Skip;
        return new(type, disposition, Math.Clamp(score, 0, 1), seller, product, order, invoice, currency, total, evidence);
    }
}
