namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Sources;

public static class SenderDomains
{
    // Accept DNS names only, not URLs, display names, IP literals or mailbox strings.
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var domain = value.Trim().TrimEnd('.').ToLowerInvariant();
        var labels = domain.Split('.');
        if (domain.Length > 253 || labels.Length < 2 || labels.All(l => l.All(char.IsDigit))) return null;
        return labels.All(l => l.Length is > 0 and <= 63 && l[0] != '-' && l[^1] != '-'
            && l.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) ? domain : null;
    }

    public static string? FromMailbox(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var separator = address.LastIndexOf('@');
        return separator > 0 ? Normalize(address[(separator + 1)..]) : null;
    }
}
