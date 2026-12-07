using System.Text.RegularExpressions;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Parsing;

public static class CodeDetector
{
    private static readonly Regex LabeledCode = new(@"\b(?:license key|licence key|activation code|serial number|redemption code)\s*[:=]\s*([A-Z0-9][A-Z0-9-]{7,79})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    // Callers must send these values only to a protected sink, never catalog serialization/logging.
    internal static IEnumerable<string> Detect(string text, bool purchaseContext)
    {
        if (!purchaseContext) yield break;
        foreach (Match match in LabeledCode.Matches(text))
        {
            var candidate = match.Groups[1].Value;
            if (candidate.Any(char.IsLetter) && candidate.Any(char.IsDigit) && !Guid.TryParse(candidate, out _))
                yield return candidate;
        }
    }

    public static string Redact(string text)
    {
        // A candidate repeated as a product/seller field must not leak through ordinary metadata.
        var values = LabeledCode.Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = LabeledCode.Replace(text, "license key: [redacted]");
        foreach (var value in values) result = result.Replace(value, "[redacted]", StringComparison.OrdinalIgnoreCase);
        return result;
    }
    public static string Mask(string value) => "••••-" + value[^Math.Min(4, value.Length)..];
}
