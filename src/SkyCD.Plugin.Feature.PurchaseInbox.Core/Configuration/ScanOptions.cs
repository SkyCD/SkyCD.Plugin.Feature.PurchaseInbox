namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;

public enum ImapTlsMode { ImplicitTls, StartTls }

public sealed record ImapAccount(string Id, string Label, string Host, int Port, ImapTlsMode Tls, string Username)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(Host);
        ArgumentException.ThrowIfNullOrWhiteSpace(Username);
        if (Port is < 1 or > 65535 || !Enum.IsDefined(Tls)) throw new ArgumentOutOfRangeException(nameof(Port));
    }
}

public sealed record ScanOptions
{
    public IReadOnlyList<string> Folders { get; init; } = ["INBOX"];
    // Inclusive start, exclusive end; null means all available history, including read mail.
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? Until { get; init; }
    // Exact address or exact domain (not a substring match).
    public string? SenderFilter { get; init; }
    public bool CollectCodes { get; init; }
    public bool Rescan { get; init; }
    public int PageSize { get; init; } = 100;
    public int PreviewMessages { get; init; } = 25;
    public int PreviewPages { get; init; } = 10;
    public int MaxHeaderCharacters { get; init; } = 16 * 1024;
    public int MaxMessageBytes { get; init; } = 12 * 1024 * 1024;
    public int MaxTextCharacters { get; init; } = 128 * 1024;
    public int MaxAttachmentBytes { get; init; } = 5 * 1024 * 1024;
    public int MaxAttachments { get; init; } = 16;
    public int MaxPdfPages { get; init; } = 40;
    public TimeSpan InspectionTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int RetryAttempts { get; init; } = 3;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public void Validate()
    {
        if (Folders.Count is < 1 or > 100 || Folders.Any(string.IsNullOrWhiteSpace)
            || PageSize is < 1 or > 500 || PreviewMessages is < 1 or > 100 || PreviewPages is < 1 or > 100
            || MaxHeaderCharacters is < 256 or > 64 * 1024
            || MaxMessageBytes is < 1024 or > 32 * 1024 * 1024
            || MaxAttachmentBytes < 1 || MaxAttachmentBytes > MaxMessageBytes
            || MaxTextCharacters is < 128 or > 1024 * 1024 || MaxAttachments is < 1 or > 64
            || MaxPdfPages is < 1 or > 100 || RetryAttempts is < 1 or > 5
            || RetryDelay < TimeSpan.Zero || RetryDelay > TimeSpan.FromSeconds(30)
            || InspectionTimeout < TimeSpan.FromMilliseconds(10) || InspectionTimeout > TimeSpan.FromMinutes(1)
            || (From.HasValue && Until.HasValue && From >= Until))
            throw new ArgumentOutOfRangeException(nameof(ScanOptions));
    }
}
