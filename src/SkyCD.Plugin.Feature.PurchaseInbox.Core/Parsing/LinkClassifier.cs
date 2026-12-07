using AngleSharp.Html.Parser;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Models;
using System.Text.RegularExpressions;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

public sealed class LinkClassifier
{
    public IReadOnlyList<LinkFinding> Classify(string text, string? html, bool purchaseContext)
    {
        if (text.Length > 1024 * 1024 || html?.Length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(text));
        var candidates = new List<(string Url, string Label)>();
        if (html != null)
        {
            using var document = new HtmlParser().ParseDocument(html);
            foreach (var anchor in document.QuerySelectorAll("a[href]").Take(200))
                candidates.Add((anchor.GetAttribute("href")!, anchor.TextContent));
        }
        foreach (Match match in Regex.Matches(text, "https?://[^\\s<>\"']+", RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200)).Take(200))
        {
            var start = Math.Max(0, match.Index - 60);
            candidates.Add((match.Value, text[start..match.Index]));
        }
        return candidates.DistinctBy(c => c.Url).Select(c => ClassifyOne(c.Url, c.Label, purchaseContext))
            .Where(c => c != null).Cast<LinkFinding>().ToArray();
    }

    private static LinkFinding? ClassifyOne(string original, string label, bool purchase)
    {
        if (original.Length > 8192 || !Uri.TryCreate(original, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return null;
        var kind = LinkType.Irrelevant;
        if (!PurchaseClassifier.Has(label + " " + uri.AbsolutePath, @"unsubscribe|social|facebook|twitter|logo|pixel"))
        {
            if (PurchaseClassifier.Has(label, @"invoice|receipt")) kind = LinkType.Invoice;
            else if (purchase && PurchaseClassifier.Has(label, @"redeem|account|activate")) kind = LinkType.Account;
            else if (purchase && PurchaseClassifier.Has(label, @"download|installer"))
                kind = PurchaseClassifier.Has(uri.AbsolutePath, @"\.(exe|msi|dmg|pkg|deb|rpm|zip)$") ? LinkType.Installer : LinkType.DownloadPortal;
        }
        var visibleUrl = PurchaseClassifier.Match(label, @"https?://[^\s<>]+").Value;
        var mismatch = Uri.TryCreate(visibleUrl, UriKind.Absolute, out var visible) && !string.Equals(visible.Host, uri.Host, StringComparison.OrdinalIgnoreCase);
        var wrapper = PurchaseClassifier.Has(uri.Host + uri.AbsolutePath + uri.Query, @"safelinks|urldefense|/redirect|[?&](url|redirect|target)=");
        return new(kind, uri.IdnHost, mismatch || wrapper) { OriginalUrl = original };
    }
}
