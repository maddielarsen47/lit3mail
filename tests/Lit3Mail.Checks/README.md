Run on Windows with the .NET 10 SDK and an active Windows Explorer desktop:

```powershell
dotnet run --project tests/Lit3Mail.Checks
```

For just the live WebView2 rendering checks, use `-- --preview-check`. These render
in an invisible test window with a temporary browser profile and remote content
blocked, and save `blocked-preview.png` beside the check executable for inspection.

These checks use temporary databases and update folders. They test database migrations,
cross-process recovery locking, backup preservation, bounded concurrent cache storage, native plain-text preview padding,
saved-password controls, desktop-shell relaunch and argument preservation, and the real PowerShell installer including tamper rejection
and rollback. Account windows stay hidden; no real credentials are written and no mail
servers are contacted. The updater's modal error report is replaced with a thrown error
inside the test process. UAC and a real installed-version upgrade still require a manual check.

Protocol checks:

```powershell
dotnet run --project tests/Lit3Mail.Checks -- --protocol-check
dotnet run --project tests/Lit3Mail.Checks -- --protocol-network-check
```

The first verifies MIME, SMTP capability checks, DKIM-protected unsubscribe headers, authentication trust,
receipt deduplication, contact provenance, and persistent uncertain sends. The second uses loopback SMTP/IMAP
servers and a temporary TLS key (never installed in a trust store) to verify SMTP envelope parameters,
ambiguous disconnects, external flag/deletion changes, and UIDVALIDITY resets. No real accounts are used.
