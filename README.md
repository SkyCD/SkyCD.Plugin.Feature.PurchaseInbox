[![License](https://img.shields.io/github/license/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox?style=flat-square)](LICENSE)
[![Latest release](https://img.shields.io/github/v/release/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox?style=flat-square)](https://github.com/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/releases)
[![Build status](https://img.shields.io/github/actions/workflow/status/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/plugin.yml?branch=main&style=flat-square)](https://github.com/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/actions/workflows/plugin.yml?branch=main)
[![Downloads](https://img.shields.io/github/downloads/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/total?style=flat-square)](https://github.com/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/releases)
[![SkyCD v3.0+](https://img.shields.io/badge/SkyCD-v3.0%2B-blue?style=flat-square)](https://github.com/SkyCD/SkyCD/releases)

# Purchase Inbox

Purchase Inbox watches a mailbox and keeps your software paperwork inside SkyCD. It reads
the IMAP folders you select for order confirmations, invoices and purchase links, shows you
what it found, and files each purchase you approve under `Purchase Inbox / seller / product`.
Invoice PDFs, links and activation codes are stored protected inside the catalog, so the
catalog stays portable; nothing is downloaded, opened or emailed on its own.

![SkyCD Options dialog with the Purchase Inbox plugin loaded](.github/images/SkyCD.Plugin.Feature.PurchaseInbox-options.png)

## Installation

### From the SkyCD marketplace (recommended)

1. Open SkyCD and go to **Options → Plugins**.
2. Search for "Purchase Inbox" in the marketplace and choose **Install**.
3. SkyCD activates the plugin; restart is not required.

### Manual installation

1. Download the latest `SkyCD.Plugin.Feature.PurchaseInbox.0.1.0-alpha.4.nupkg` from the
   [releases page](https://github.com/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/releases).
2. Rename it to `.zip`, extract it, and copy the extracted plugin files into a new folder under
   your SkyCD plugin folder (set under **Options → Plugins → Plugin folder**).
3. In **Options → Plugins**, rescan the plugin folder if SkyCD does not pick the plugin up.

SkyCD also reads this repository's
[marketplace manifest](https://skycd.github.io/SkyCD.Plugin.Feature.PurchaseInbox/plugins.json)
and [NuGet service index](https://skycd.github.io/SkyCD.Plugin.Feature.PurchaseInbox/index.json)
directly, so published versions appear in the marketplace without manual steps.

## Usage

1. Open the catalog that should hold your purchases, then choose **Edit → Add…** (F2) to open the
   **Add To List** dialog and pick the **Capture** source.
2. Type a folder name such as `Purchases`, and in **Plugin** choose the Purchase Inbox plugin.
   The mailbox setup form opens inside the dialog.
3. Fill in **Account label** (`Home mailbox`), **IMAP hostname** (`imap.example.com`), **Port**
   (`993`), **TLS mode** (`Implicit TLS`), **Username** and the provider **App password**, then
   click **Test connection / reconnect**. SkyCD lists the folders the mailbox offers.
4. Tick the folders to watch (**Inbox** is preselected; Trash and Spam are never selected for
   you), keep **Initial scan range** on **All time** or pick **Last 30 days**, **Last year** or
   **Custom start date**, and click **Preview selected range** to sample a few messages first.
5. Optionally narrow the search with **Optional exact sender address or domain** — it is an exact
   match, so a sender filter can hide legitimate receipts. Tick **Store activation codes in
   protected storage** only if you want codes collected.
6. Choose the writable **Destination folder** for the files and confirm. SkyCD creates the source
   and starts reading in the background, roughly every five minutes.
7. Mail is classified as invoice, receipt, order confirmation and so on. Confident invoices and
   receipts are filed straight away; anything uncertain waits in the review queue until you confirm
   it.
8. Open **Options → Plugins → Purchase Inbox**, pick the source and the finding, correct **Seller**
   or **Product** if needed, and click **Approve / save corrections**. SkyCD writes a
   `Purchase details` record under `Purchase Inbox / <seller> / <product>-<id>` and files the
   invoice PDF beside it.
9. Purchase links and activation codes are separate records. Opening a link in your browser or
   revealing a code is always a click you make yourself.

## Configuration

The plugin adds one page under **Options → Plugins**:

- **Purchase Inbox sources** — pick the saved source you are working on; **Physical destination**
  shows where its files live and is read-only here (change it with **Change source destination**
  on the catalog folder). After moving a catalog, click **Confirm destination** before resuming.
- **Folders** — one server folder name per line, for example `INBOX` and `Receipts`.
- **Optional sender filter** — an exact address or domain; leave blank for the whole mailbox.
- **Rescan start date** (`yyyy-MM-dd`, blank means all time) and **Replacement app password** —
  blank keeps the stored credential. **Save source edits / reconnect** applies them.
- **Pause**, **Resume**, **Scan now** and **Rescan date range** control when the mailbox is read.
- **Remove source** stops monitoring and clears the saved credential but keeps the catalog folder,
  imported records, protected findings and invoice files. Tick the confirmation box first.
- **Merge seller names** — map one original seller name to your canonical name for the selected
  source, for example `Example Store GmbH` → `Example Store`.
- **Sender domain rules** — confirm a seller for a sending domain, mark a domain shared so it is
  never grouped as one seller, or clear a rule to return those purchases to an unknown seller.
- **Review purchases** — the queue of unconfirmed findings. Correct the seller, product, order id
  or document type, then **Approve / save corrections**, **Dismiss**, or **Return to review**.
- **Protected findings** — **Reveal activation code**, **Copy activation code**, **Hide activation
  code** and **Open purchase link in browser** for the selected finding. **Refresh** reloads the
  page, and the status line reports the last action.

### Mailbox and security notes

- Enable IMAP for the mailbox and use a provider-approved app password. The plugin supports
  implicit TLS and requires STARTTLS when that mode is selected, and the hostname must be covered
  by a trusted certificate. Accounts whose administrators disable password-based IMAP or require
  OAuth need a separate OAuth integration.
- Credentials and protected findings travel inside the catalog through the host's protected
  catalog property. To reopen a protected catalog elsewhere, supply its catalog password and
  confirm a writable destination. If protected storage is unavailable, saving and scanning fail.
- Invoice text is extracted by a separate worker process that needs an installed compatible
  .NET 10 runtime; it runs with a timeout and a memory limit.

## Contributing

- Report bugs and request features through [GitHub Issues](https://github.com/SkyCD/SkyCD.Plugin.Feature.PurchaseInbox/issues).
- To fix a bug or add a feature, fork the repository and open a pull request against `main`.
- Development setup: .NET 10; check out [SkyCD](https://github.com/SkyCD/SkyCD) at `main`
  under `.host/SkyCD` (or point the MSBuild property `SkyCDHostRoot` at that checkout);
  restore requires access to the SkyCD GitHub Packages feed.
- Build and test: `dotnet build SkyCD.Plugin.Feature.PurchaseInbox.slnx -c Release` and
  `dotnet test SkyCD.Plugin.Feature.PurchaseInbox.slnx -c Release --no-build`.

The plugin is licensed under the 0-Clause BSD License (0BSD). See [LICENSE](LICENSE).