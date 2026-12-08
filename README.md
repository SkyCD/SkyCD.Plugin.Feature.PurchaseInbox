# SkyCD Purchase Inbox

Purchase Inbox adds a read-only IMAP source to SkyCD’s **Add To List** dialog. It
scans selected folders for software purchases and groups supported invoices,
purchase details, and links in the catalog.

## Account requirements

- Enable IMAP for the mailbox. Get the server hostname, port, and TLS mode from
  your provider. The plugin supports implicit TLS and requires STARTTLS when
  that mode is selected. Use a hostname covered by a trusted server certificate.
- Use your full mailbox username and a provider-approved app password, if
  supported by your account and organization. Accounts whose administrators
  disable password-based IMAP or require OAuth need a separate OAuth integration.
- Use **Test connection** to list selectable folders. **Initial scan range**
  defaults to **All time**. Use **Preview** to sample the selected folders before
  choosing a writable physical destination and saving the source.
- In the plugin settings, edit the account to reconnect after changing the
  password. Use the same settings to pause, resume, rescan, and review findings.

## Storage and deployment

The plugin uses the host’s declared-secret catalog property protection for
saved credentials and sensitive findings. To reopen a protected catalog on
another machine, supply its catalog password and confirm a writable destination.
Removing a source clears its saved credential and keeps previously imported
records. Activation code collection is opt-in. The plugin classifies links
locally and opening one is a separate user action.

The compatible host must expose the published `ISourceRecordImporter` and
`ISourceFactorySetupCapability` SDK integration. PDF text extraction runs in
a separate worker and requires an installed compatible .NET 10 runtime. The
worker has a timeout and a managed-heap limit.
