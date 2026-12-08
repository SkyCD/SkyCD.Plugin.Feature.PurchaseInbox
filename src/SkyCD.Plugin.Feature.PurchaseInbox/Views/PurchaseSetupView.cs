using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Threading;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Configuration;
using SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;
using SkyCD.Plugin.Feature.PurchaseInbox.Models;
using SkyCD.SDK.Capabilities.Configuration;
using SkyCD.SDK.Capabilities.Sources;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Views;

public sealed class PurchaseSetupView : UserControl, IDisposable
{
    private readonly PurchaseInboxPlugin plugin;
    private readonly SourceSetupContext context;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? operation;
    private readonly TextBox label, host, port, username, password, sender, customDate;
    private readonly ComboBox accounts, tls, range;
    private readonly CheckBox codes;
    private readonly StackPanel folders = PurchaseControls.Panel();
    private readonly StackPanel samples = PurchaseControls.Panel();
    private readonly TextBlock status = PurchaseControls.Text("");
    private SavedAccount? selected;
    private SavedAccount? acceptedAccount;
    private string? testedIdentity;
    private readonly List<CheckBox> folderBoxes = [];

    public PurchaseSetupView(PurchaseInboxPlugin plugin, SourceSetupContext context)
    {
        this.plugin = plugin; this.context = context;
        var panel = PurchaseControls.Panel();
        panel.Children.Add(PurchaseControls.Text("Connect a purchase mailbox"));
        panel.Children.Add(PurchaseControls.Text("Use a provider app password with IMAP enabled. Accounts requiring OAuth need a separate OAuth integration; this plugin does not collect your web sign-in password. Certificate validation is always enabled."));
        accounts = new ComboBox { ItemsSource = plugin.Accounts() };
        AutomationProperties.SetName(accounts, "Saved accounts");
        panel.Children.Add(PurchaseControls.Text("Saved accounts")); panel.Children.Add(accounts);
        label = PurchaseControls.Field(panel, "Account label");
        host = PurchaseControls.Field(panel, "IMAP hostname");
        port = PurchaseControls.Field(panel, "Port", "993");
        tls = new ComboBox { ItemsSource = new[] { "Implicit TLS", "STARTTLS" }, SelectedIndex = 0 };
        AutomationProperties.SetName(tls, "TLS mode"); panel.Children.Add(tls);
        username = PurchaseControls.Field(panel, "Username");
        password = PurchaseControls.Field(panel, "App password (protected)", secret: true);
        accounts.SelectionChanged += (_, _) =>
        {
            selected = accounts.SelectedItem as SavedAccount;
            if (selected == null) return;
            label.Text = selected.Account.Label; host.Text = selected.Account.Host; port.Text = selected.Account.Port.ToString(CultureInfo.InvariantCulture);
            tls.SelectedIndex = (int)selected.Account.Tls; username.Text = selected.Account.Username; password.Text = "";
            testedIdentity = null;
        };
        PurchaseControls.Action(panel, "Add account", () =>
        {
            if (acceptedAccount != null) _ = plugin.RemoveSecretAsync(acceptedAccount.SecretReference, CancellationToken.None);
            accounts.SelectedIndex = -1; selected = null; acceptedAccount = null;
            label.Text = host.Text = username.Text = password.Text = ""; port.Text = "993"; tls.SelectedIndex = 0;
            testedIdentity = null; return Task.CompletedTask;
        });
        PurchaseControls.Action(panel, "Test connection / reconnect", TestAsync);
        panel.Children.Add(PurchaseControls.Text("Selected folders (includes read and unread mail; Trash and Spam are not selected automatically)"));
        panel.Children.Add(folders);
        AddFolder("INBOX", "Inbox", true);
        sender = PurchaseControls.Field(panel, "Optional exact sender address or domain");
        panel.Children.Add(PurchaseControls.Text("A sender filter can hide legitimate receipts, including fulfillment from another domain. Leave blank for the full selected mailbox."));
        panel.Children.Add(PurchaseControls.Text("Initial scan range"));
        range = new ComboBox { ItemsSource = new[] { "All time", "Last 30 days", "Last year", "Custom start date" }, SelectedIndex = 0 };
        AutomationProperties.SetName(range, "Initial scan range"); panel.Children.Add(range);
        customDate = PurchaseControls.Field(panel, "Custom start date (yyyy-MM-dd)"); customDate.IsEnabled = false;
        range.SelectionChanged += (_, _) => customDate.IsEnabled = range.SelectedIndex == 3;
        panel.Children.Add(PurchaseControls.Text("Invoice PDFs and purchase links are collected by default. No links are followed and no executables are downloaded."));
        codes = new CheckBox { Content = "Store activation codes in protected storage", IsChecked = false };
        panel.Children.Add(codes);
        panel.Children.Add(PurchaseControls.Text("Choose the physical destination and optional source label below in Add To List. Seller path: Purchase Inbox / Seller / Product or Order. Credentials and protected findings travel inside the catalog. After moving it, confirm the physical destination before resuming. If protected storage is unavailable, saving/scanning fails closed."));
        PurchaseControls.Action(panel, "Preview selected range", PreviewAsync);
        PurchaseControls.Action(panel, "Cancel preview / connection", () => { operation?.Cancel(); return Task.CompletedTask; });
        panel.Children.Add(status); panel.Children.Add(samples);
        Content = new ScrollViewer { Content = panel };
        DetachedFromVisualTree += (_, _) => operation?.Cancel();
    }
    private void AddFolder(string id, string display, bool chosen)
    {
        var box = new CheckBox { Content = display, Tag = id, IsChecked = chosen };
        folderBoxes.Add(box); folders.Children.Add(box);
    }
    private ImapAccount Account()
    {
        var account = new ImapAccount(selected?.Account.Id ?? acceptedAccount?.Account.Id ?? Guid.NewGuid().ToString("N"),
            label.Text?.Trim() ?? "", host.Text?.Trim() ?? "", int.Parse(port.Text ?? "", CultureInfo.InvariantCulture),
            (ImapTlsMode)tls.SelectedIndex, username.Text?.Trim() ?? "");
        account.Validate();
        if (string.IsNullOrWhiteSpace(account.Label)) throw new ArgumentException();
        return account;
    }
    private static string Identity(ImapAccount account) => $"{account.Host}|{account.Port}|{account.Tls}|{account.Username}";
    private async Task<string> PasswordAsync(CancellationToken token)
    {
        if (!string.IsNullOrEmpty(password.Text)) return password.Text;
        var saved = selected ?? acceptedAccount;
        if (saved == null || Identity(saved.Account) != Identity(Account())) throw new ArgumentException();
        return await plugin.CredentialAsync(saved, token);
    }
    public ScanOptions GetOptions(DateTimeOffset now)
    {
        DateTimeOffset? custom = null;
        if (range.SelectedIndex == 3)
            custom = new DateTimeOffset(DateTime.ParseExact(customDate.Text ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime());
        var options = new ScanOptions
        {
            Folders = folderBoxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag!).ToArray(),
            From = ScanRange.Start((InitialRange)range.SelectedIndex, now, custom),
            SenderFilter = string.IsNullOrWhiteSpace(sender.Text) ? null : sender.Text.Trim(),
            CollectCodes = codes.IsChecked == true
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
            folders.Children.Clear(); folderBoxes.Clear();
            foreach (var folder in result) AddFolder(folder.FullName, folder.DisplayName, folder.DefaultSelected);
            testedIdentity = Identity(account);
            status.Text = "Connected read-only. Select folders, then preview.";
        }
        catch (OperationCanceledException) { if (IsCurrent(token)) status.Text = "Connection test cancelled."; }
        catch (MailConnectionException exception) { if (IsCurrent(token)) status.Text = exception.Message; }
        catch { if (IsCurrent(token)) status.Text = "Connection failed. Verify app password, IMAP access, hostname, port and TLS mode. Certificate errors must be fixed, not bypassed."; }
    }
    private async Task PreviewAsync()
    {
        var token = Begin(); samples.Children.Clear(); status.Text = "Previewing (read-only, no saved files or cursor)…";
        try
        {
            var account = Account(); var options = GetOptions(DateTimeOffset.UtcNow);
            var result = await plugin.PreviewAsync(context.CatalogPath ?? "preview", account, await PasswordAsync(token), options,
                (finding, _) =>
                {
                    // Do not echo arbitrary email text: labels and URLs can contain bearer values and codes.
                    var summary = $"{finding.Provenance.Date:yyyy-MM-dd}: {finding.Message.Type}, {finding.Message.Disposition}; " +
                        $"{finding.Documents.Count} document(s), {finding.Links.Count} purchase link(s), {finding.Codes.Count} masked code candidate(s).";
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsCurrent(token) && !token.IsCancellationRequested)
                            samples.Children.Add(PurchaseControls.Text(summary));
                    });
                    return Task.CompletedTask;
                }, token);
            if (!IsCurrent(token)) return;
            status.Text = result.Cancelled ? $"Partial preview — cancelled after {result.Processed} messages." :
                result.Completed ? $"Preview complete — {result.Processed} messages inspected." : $"Bounded partial preview — sampled {result.Processed} messages, not the full history.";
        }
        catch (OperationCanceledException) { if (IsCurrent(token)) status.Text = "Partial preview — cancelled."; }
        catch (MailConnectionException exception) { if (IsCurrent(token)) status.Text = exception.Message; }
        catch { if (IsCurrent(token)) status.Text = "Preview failed. Check connection and scan options; no cursor or findings were saved."; }
    }
    public async Task<PluginConfigurationResult> AcceptAsync(CancellationToken token)
    {
        try
        {
            if (context.CatalogPath == null) throw new ArgumentException();
            var account = Account(); var options = GetOptions(DateTimeOffset.UtcNow);
            if (testedIdentity != Identity(account))
                return new() { Success = false, Error = "Test the connection before saving this account." };
            if (acceptedAccount == null || acceptedAccount.Account != account || !string.IsNullOrEmpty(password.Text))
            {
                var previous = acceptedAccount;
                acceptedAccount = selected != null && string.IsNullOrEmpty(password.Text) && selected.Account == account
                    ? selected : await plugin.ProtectAccountAsync(account, await PasswordAsync(token), token);
                if (previous != null && previous != acceptedAccount) await plugin.RemoveSecretAsync(previous.SecretReference, CancellationToken.None);
                password.Text = "";
            }
            var setup = new PurchaseSource(new("", "imap", account.Label, "", "Purchase Inbox", account.Label),
                context.CatalogPath, context.CatalogParentId, acceptedAccount, options);
            return new() { Success = true, Settings = new Dictionary<string, string?> { ["purchase.setup"] = JsonSerializer.Serialize(setup) } };
        }
        catch (OperationCanceledException) { throw; }
        catch { return new() { Success = false, Error = "Check the account, selected folders, scan date and protected storage. Nothing was added." }; }
    }
    public void Dispose()
    {
        lifetime.Cancel(); operation?.Cancel(); password.Text = "";
        if (acceptedAccount != null) _ = plugin.RemoveSecretAsync(acceptedAccount.SecretReference, CancellationToken.None);
        acceptedAccount = null; selected = null;
    }
}
