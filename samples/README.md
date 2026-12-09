# Samples

`redacted-configuration.json` shows the shape of the configuration export (agent API
`config.export`, also `configuration.json` inside a diagnostics bundle). It was written by hand
to match `AgentService.RedactedConfiguration` in the code; it is not output from a real
migration and has not been produced on Windows.

- Three replication sets: an Outlook store into `sales@new.example`; an IMAP account into
  `Legacy Accounts/…` of `finance@new.example`; a closed PST (history only, not monitored) into
  `Historical Archive` of the same mailbox.
- A fourth source account that no set uses yet: an IMAP mailbox hosted by Microsoft 365 that
  signs in with Microsoft (`auth` = `microsoft-oauth`). It shows the tenant and identity the
  account is bound to; MSAL's account identifier (`homeAccountId`) is left out of every export,
  for sources and for mailboxes.
- Each mapping carries `knownChildFolderIds`, which is empty while `discoverNewChildren` is on
  ([../docs/admin-guide.md](../docs/admin-guide.md), section 8).
- All names, addresses, hosts, ids and the tenant ids are placeholders.
- The export never contains passwords, tokens or message content. It does contain addresses,
  host names, file paths and folder paths, so treat a real one as customer data
  ([../docs/privacy.md](../docs/privacy.md)).
- MailBridge has no configuration import. The file is a record for the job, not a restore format.
