using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.SDK.Capabilities.Configuration;
using SkyCD.SDK.Capabilities.Sources;
using SkyCD.Plugin.Feature.PurchaseInbox.Configuration;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Views;

public sealed partial class PurchaseSetupView : UserControl, ILiveSourceConfigurationArea
{
    private readonly PurchaseInboxPlugin plugin;
    private readonly string? catalogPath;
    private readonly string? catalogParentId;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? operation;
    private SavedAccount? selected;
    private string? testedIdentity;
    private readonly PurchaseInboxSourceConfiguration? initial;
    private PurchaseInboxSourceConfiguration validated;
    private readonly string original;
    private readonly ObservableCollection<FolderChoice> folderChoices = [];
    private readonly ObservableCollection<string> previewSamples = [];

    private sealed class FolderChoice(string id, string label, bool isSelected)
    {
        public string Id { get; } = id;
        public string Label { get; } = label;
        public bool IsSelected { get; set; } = isSelected;
    }

    internal PurchaseSetupView(PurchaseInboxPlugin plugin, string? catalogPath, string? catalogParentId, PurchaseInboxSourceConfiguration? initial = null)
    {
        this.plugin = plugin;
        this.catalogPath = catalogPath;
        this.catalogParentId = catalogParentId;
        this.initial = initial;
        validated = initial ?? new();
        InitializeComponent();
        Accounts.ItemsSource = plugin.Accounts();
        Tls.ItemsSource = new[] { "Implicit TLS", "STARTTLS" };
        Tls.SelectedIndex = 0;
        Accounts.SelectionChanged += (_, _) =>
        {
            selected = Accounts.SelectedItem as SavedAccount;
            if (selected == null) return;
            Label.Text = selected.Account.Label; Host.Text = selected.Account.Host; Port.Value = selected.Account.Port;
            Tls.SelectedIndex = (int)selected.Account.Tls; Username.Text = selected.Account.Username; Password.Text = "";
            testedIdentity = null;
        };
        PurchaseControls.WireAction(AddAccount, () =>
        {
            Accounts.SelectedIndex = -1; selected = null;
            Label.Text = Host.Text = Username.Text = Password.Text = ""; Port.Value = 993; Tls.SelectedIndex = 0;
            testedIdentity = null; return Task.CompletedTask;
        });
        PurchaseControls.WireAction(TestConnection, TestAsync);
        folderChoices.Add(new FolderChoice("INBOX", "Inbox", true));
        Folders.ItemsSource = folderChoices;
        Samples.ItemsSource = previewSamples;
        Range.ItemsSource = new[] { "All time", "Last 30 days", "Last year", "Custom start date" };
        Range.SelectedIndex = 0;
        Range.SelectionChanged += (_, _) => CustomDate.IsEnabled = Range.SelectedIndex == 3;
        PurchaseControls.WireAction(PreviewRange, PreviewAsync);
        PurchaseControls.WireAction(CancelOperation, () => { operation?.Cancel(); return Task.CompletedTask; });
        DetachedFromVisualTree += (_, _) => operation?.Cancel();
        if (initial is not null)
        {
            Label.Text = initial.AccountLabel;
            Host.Text = initial.Host;
            Port.Value = initial.Port;
            Tls.SelectedIndex = (int)initial.TlsMode;
            Username.Text = initial.Username;
            Password.Text = initial.Password;
            Sender.Text = initial.Options.SenderFilter;
            Codes.IsChecked = initial.Options.CollectCodes;
            folderChoices.Clear();
            foreach (var folder in initial.Options.Folders) folderChoices.Add(new FolderChoice(folder, folder, true));
            if (initial.Options.From is { } date)
            {
                Range.SelectedIndex = 3;
                CustomDate.Text = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
        }
        original = Snapshot();
    }
    private ImapAccount Account()
    {
        var account = new ImapAccount(selected?.Account.Id ?? initial?.AccountId ?? Guid.NewGuid().ToString("N"),
            Label.Text?.Trim() ?? "", Host.Text?.Trim() ?? "", Port.Value is >= 1 and <= 65535 ? (int)Port.Value.Value : 0,
            (ImapTlsMode)Tls.SelectedIndex, Username.Text?.Trim() ?? "");
        account.Validate();
        if (string.IsNullOrWhiteSpace(account.Label)) throw new ArgumentException();
        return account;
    }
    private static string Identity(ImapAccount account) => $"{account.Host}|{account.Port}|{account.Tls}|{account.Username}";
    private async Task<string> PasswordAsync(CancellationToken token)
    {
        if (!string.IsNullOrEmpty(Password.Text)) return Password.Text;
        var saved = selected;
        if (saved == null || Identity(saved.Account) != Identity(Account())) throw new ArgumentException();
        return await plugin.CredentialAsync(saved, token);
    }
    public ScanOptions GetOptions(DateTimeOffset now)
    {
        DateTimeOffset? custom = null;
        if (Range.SelectedIndex == 3)
            custom = new DateTimeOffset(DateTime.ParseExact(CustomDate.Text ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime());
        var options = new ScanOptions
        {
            Folders = folderChoices.Where(folder => folder.IsSelected).Select(folder => folder.Id).ToArray(),
            From = ScanRange.Start((InitialRange)Range.SelectedIndex, now, custom),
            SenderFilter = string.IsNullOrWhiteSpace(Sender.Text) ? null : Sender.Text.Trim(),
            CollectCodes = Codes.IsChecked == true
        };
        options.Validate(); return options;
    }
    private CancellationToken Begin()
    {
        operation?.Cancel(); operation?.Dispose(); operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        return operation.Token;
    }
    private bool IsCurrent(CancellationToken token) => !lifetime.IsCancellationRequested && operation?.Token == token;

    private async Task TestAsync()
    {
        var token = Begin();
        try
        {
            var account = Account();
            var result = await plugin.TestAsync(account, await PasswordAsync(token), token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(token)) return;
            folderChoices.Clear();
            foreach (var folder in result) folderChoices.Add(new FolderChoice(folder.FullName, folder.DisplayName, folder.DefaultSelected));
            testedIdentity = Identity(account);
            Status.Text = "Connected read-only. Select folders, then preview.";
        }
        catch (OperationCanceledException) { if (IsCurrent(token)) Status.Text = plugin.ErrorText("connection_cancelled", "Connection test cancelled."); }
        catch (MailConnectionException exception) { if (IsCurrent(token)) Status.Text = plugin.DescribeConnectionFailure(exception); }
        catch { if (IsCurrent(token)) Status.Text = plugin.ErrorText("connection_failed", "Connection failed. Verify app password, IMAP access, hostname, port and TLS mode. Certificate errors must be fixed, not bypassed."); }
    }
    private async Task PreviewAsync()
    {
        var token = Begin(); previewSamples.Clear(); Status.Text = "Previewing (read-only, no saved files or cursor)…";
        try
        {
            var account = Account(); var options = GetOptions(DateTimeOffset.UtcNow);
            var result = await plugin.PreviewAsync(catalogPath ?? "preview", account, await PasswordAsync(token), options,
                (finding, _) =>
                {
                    // Do not echo arbitrary email text: labels and URLs can contain bearer values and Codes.
                    var summary = $"{finding.Provenance.Date:yyyy-MM-dd}: {finding.Message.Type}, {finding.Message.Disposition}; " +
                        $"{finding.Documents.Count} document(s), {finding.Links.Count} purchase link(s), {finding.Codes.Count} masked code candidate(s).";
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsCurrent(token) && !token.IsCancellationRequested)
                            previewSamples.Add(summary);
                    });
                    return Task.CompletedTask;
                }, token);
            if (!IsCurrent(token)) return;
            Status.Text = result.Cancelled ? $"Partial preview — cancelled after {result.Processed} messages." :
                result.Completed ? $"Preview complete — {result.Processed} messages inspected." : $"Bounded partial preview — sampled {result.Processed} messages, not the full history.";
        }
        catch (OperationCanceledException) { if (IsCurrent(token)) Status.Text = plugin.ErrorText("preview_cancelled", "Partial preview — cancelled."); }
        catch (MailConnectionException exception) { if (IsCurrent(token)) Status.Text = plugin.DescribeConnectionFailure(exception); }
        catch { if (IsCurrent(token)) Status.Text = plugin.ErrorText("preview_failed", "Preview failed. Check connection and scan options; no cursor or findings were saved."); }
    }
    object IConfigurationArea.Content => this;
    ILiveSourceConfigurationModel ILiveSourceConfigurationArea.Configuration => validated;
    public bool IsChanged => original != Snapshot();
    private string Snapshot() => System.Text.Json.JsonSerializer.Serialize(new object?[]
    {
        Label.Text, Host.Text, Port.Value, Tls.SelectedIndex, Username.Text, Password.Text,
        Range.SelectedIndex, CustomDate.Text, Sender.Text, Codes.IsChecked,
        folderChoices.Where(folder => folder.IsSelected).Select(folder => folder.Id).ToArray()
    });

    public async Task<bool> ValidateAsync(CancellationToken token = default)
    {
        try
        {
            if (catalogPath == null) throw new ArgumentException();
            var account = Account(); var options = GetOptions(DateTimeOffset.UtcNow);
            if (testedIdentity != Identity(account))
            {
                Status.Text = plugin.ErrorText("test_connection_first", "Test the connection before saving this account.");
                return false;
            }
            var created = plugin.CreateLiveConfiguration(catalogPath, catalogParentId, account, options, await PasswordAsync(token), token);
            validated = initial is null ? created : initial with
            {
                AccountId = created.AccountId,
                AccountLabel = created.AccountLabel,
                Host = created.Host,
                Port = created.Port,
                TlsMode = created.TlsMode,
                Username = created.Username,
                Password = created.Password,
                Options = created.Options
            };
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            Status.Text = plugin.ErrorText("setup_failed", "Check the account, selected folders, scan date and protected storage. Nothing was added.");
            return false;
        }
    }
    public void Dispose()
    {
        lifetime.Cancel(); operation?.Cancel(); Password.Text = "";
        selected = null;
    }
}
