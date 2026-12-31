# Lit3Mail

### Free for commercial and personal use. Currently in BETA.

Lit3Mail is a **simple** Windows desktop email client, developed with AI as a hobby project. 
It was designed and tested with Gmail and can also connect to
other IMAP and SMTP servers that accept passwords. It's portable, 
somewhat technically-oriented, though user-friendly, and designed around 
my personal email preferences.

- **Password login only.** Lit3Mail supports passwords and provider-issued app
  passwords. It does not currently support OAuth, so accounts such as Outlook.com cannot connect.
- **No conversation view.** Messages appear individually in each folder, by design.
- **Explicit read status.** Messages must be ticked as read explicitly, by design.
- **No calendar/non-email integration.** Excluded to keep scope small.
- **Preview/compose light-mode only.** To reduce issues and complexity.

### Licence &amp; Disclaimer

Lit3Mail's original code and documentation
are dedicated to the public domain under [CC0 1.0 Universal](LICENCE.md).
The software is provided as-is, without warranty.

## Using Lit3Mail

### Install and Connect

1. Ensure [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download) are installed. Choose the Windows Desktop Runtime installer and the WebView2 Evergreen Bootstrapper.
2. Download the portable ZIP release, extract to the location of your choice (e.g. C:/Program Files/Lit3Mail).
3. Create shortcuts as desired to Lit3Mail.exe, and run it. If Windows says it protected your PC by preventing it running, click More info, then Run anyway: Lit3Mail isn't code-signed for Windows yet, so SmartScreen doesn't know about it.
4. Configure your account details in **Settings**.

Click a Settings section heading or focus it and press Space to expand or collapse it.
New accounts show both mail server sections. For connected accounts, expand
**Incoming mail · IMAP** or **Outgoing mail · SMTP** to edit server details.

For Gmail, enable **2-Step Verification** in your Google Account and generate
an [App Password](https://support.google.com/accounts/answer/185833) for
Lit3Mail. Use that App Password in both password fields. New accounts default to
`imap.gmail.com` on port 993 and `smtp.gmail.com` on port 465 with implicit TLS.
For other providers, choose **Implicit TLS (SSL/TLS)** or **STARTTLS (required)**
and the corresponding port specified by your provider. Both modes require encryption.

### Updates
- Under **Settings** > **General**, use **Register in Installed apps** to list
  Lit3Mail in Windows Installed apps for your user without administrator access.
  The button switches to **Unregister from Installed apps**. Unregistering,
  including through Windows' Uninstall action, keeps the portable app files and
  saved data. Registered paths and version refresh when the app starts.
  Registration also lists Lit3Mail under Windows **Settings > Apps > Default apps**,
  where you can choose it for **MAILTO** links. Existing registrations gain this
  support when the updated app starts. Email links open a draft with recipients,
  subject and body; they do not send automatically.
- For automatic updates, use the Check for Updates... button in **Settings** > General.
- For manual updates, delete all files in the program folder, then extract the ZIP to replace.

### Read and manage mail

- Open a saved EML file to read it and open or save its included attachments
  without connecting to a mailbox. For messages cached from the server, file names
  may be available offline even when the files still need to be downloaded.
- Select the S/MIME status above a signed message to see the signer and certificate.
  An amber **Signature valid — certificate trust unconfirmed** means the signature
  and sender address match, but Windows could not confirm trust using local data.
  Checking a server message may require downloading the original email.

- While open, Lit3Mail listens for Inbox changes using IMAP IDLE on one
  read-only connection per supported account. If IDLE is unavailable or
  disconnects, Lit3Mail checks the Inbox once per minute. Full refreshes
  still run every 5 minutes. Other folders use periodic checks.
  New arrivals are prepared before the list and folder count update. On
  the first sync, Lit3Mail prepares the newest six previews first and
  fills the historical cache in the background. Attachments remain on demand.
  During an app session, folder refreshes reuse existing message summaries and
  download full summaries only for missing messages. Flags and deletions are
  reconciled using QRESYNC or CONDSTORE when supported, with a flags-only
  fallback for other servers. Account checks run with a shared limit of three.
- When Windows allows banners, new mail notifications stay visible until you
  dismiss them or return to Lit3Mail. Turn them off per account under
  **Desktop notifications** in Settings.
  Reminders only include unread arrivals with locally available previews.
  Notifications also appear while Lit3Mail is focused.
- **Search** filters the current folder. Choose **Search All** to search every folder
  and label in the current account. Cached matches appear first. The server
  check adds new matches and removes messages that have moved or been deleted.
  Double-click a result to open it in a separate window while keeping your
  search results open. Offline searches use cached
  messages only. Click **?** beside the search
  field for techniques and examples. Local and server results use the same filters.
- Gmail labels exposed over IMAP appear after the standard folders, marked
  with an asterisk. Lit3Mail skips **All Mail**, **Important**, and **Starred**.
  To make another label available, enable **Show in IMAP** for it
  in Gmail's Labels settings. [Show or hide Gmail labels over IMAP](https://support.microsoft.com/en-us/outlook/how-to-show-or-hide-folders-for-imap-in-google-settings).
- Use **Ctrl** to select individual messages or **Shift** to select a range.
  Drag the selection onto another folder in the same account to move it.
- Double-click an email, or use the pop-out icon beside the preview height arrow,
  to open it in a separate preview window. You can keep multiple emails open.
- **Del** asks for confirmation before moving messages to Trash or permanently
  deleting them from Trash. Once confirmed, messages disappear from the list
  immediately and return if the server operation fails.
- Use **Open EML...** in the sidebar or **Ctrl+O** to view a saved email in the
  preview panel. You can also use Windows **Open with** to pass an EML file to Lit3Mail. 
  Opening a file does not import it into a mailbox.
- Use **Export** in the sidebar to save selected messages or the entire
  current folder as a ZIP of EML files. Folder export includes every message
  in the folder, even when a search filter is active. You can cancel an
  export while it runs.
- Web addresses beginning with `https://`, `http://` or `www.` become links when reading and composing.
  In the composer, select text and press **Ctrl+K** (**Link**) to add a destination, or place
  the cursor in a link to edit it. **Ctrl+Shift+K** (**Unlink**) keeps the text.
  Ctrl-click a link in the composer to open it.
- Drag account tabs in **Settings** to change their order in the mail sidebar.
- Untick **Images & Remote Content** in the folders panel to hide images by default
  and prevent senders from capturing mail-open data.
- Lit3Mail’s interface is English-only, but the composer and message preview support Unicode, including
  Chinese, Japanese, Korean, Cyrillic, and accented Latin scripts. Emoji also work where the font supports them.
  Arabic and Hebrew text can be entered, but the composer currently has no dedicated right-to-left paragraph control.
- **Windows Credential Manager** stores mail-server passwords for the current
  Windows user. Use **Forget saved sign-in** in Settings to remove them.
- The app's local database location is configurable in **Settings**. Default: 
  `%LOCALAPPDATA%\Lit3Mail\lit3mail.db`
  Lit3Mail stores cached mail, contacts and local drafts in this database without
  application-level encryption. Keep the folder and its backups private.
  
### Automatic saving and closing drafts

While composing, changes are saved on this computer every 30 seconds. Closing
New Mail asks whether to **Save Draft**, **Discard**, or **Keep Editing**, even
when an automatic local copy already exists. **Save Draft** saves to the server
and removes the local copy after success. **Discard** removes the local draft;
an existing server draft is left unchanged. If a server save fails, the local
copy is retained and the editor stays open.

### Offline drafts

If the mail server is unavailable, **Save Draft** saves the message and its
attachments locally. Open or delete these drafts under **Local Drafts**
in the sidebar. They survive an app restart. When you're back online, open the
draft and choose **Save Draft** to save it to the server or **Send Mail** to send
it. Lit3Mail does not queue messages for sending.

### Limits

The composer allows up to **25 MiB per file** and **50 MiB total** in file
attachments. If a selected file exceeds either limit, Lit3Mail skips it and
lists it in the composer status. If a server draft exceeds either attachment limit or
its full message exceeds **80 MiB**, Lit3Mail shows an error and leaves the
draft on the server.

Up to 1,000 recent emails are cached per folder for quick access in the local data file.

## Technical details

### Source layout

```text
Lit3Mail/
  UI/
    MailForm/       Main window and all of its partial classes
    Controls/       Editors, previews, and control styling
    Dialogs/        Confirmation dialogs, Find, and search help
  Mail/             IMAP/SMTP, message models, search, and compose helpers
  Storage/          SQLite, caches, local data reset, and credential storage
  Notifications/    Reminder arguments, unread tracking, and taskbar badge
  Updates/          Release updates and installation
  Program.cs        Application entry point
  Properties/       Assembly metadata
```

Project file and icon at project root; regression checks and documentation under `tests/` and `docs/`.

### Build

Built in C#, WinForms, for Windows, using the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
The [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)
provides HTML previews. Lit3Mail can display the plain-text version if the
runtime is unavailable.

Build **Release** in Visual Studio or run `dotnet build Lit3Mail/Lit3Mail.csproj -c Release`
to produce the compact package in `Lit3Mail/bin/Release/<runtime>/Package/`.
For a local post-build copy, set `Lit3MailDeployDir` in `Lit3Mail.csproj.user`
for Visual Studio Release builds. The destination must be writable.
Debug builds skip packaging and deployment.

Zip the contents of the `Package` folder together. Keep `Lit3Mail.exe`,
`Lit3Mail.dll`, `Lit3Mail.deps.json` and `Lit3Mail.runtimeconfig.json` together
for compatibility with the updater. The `Docs` folder contains the README,
licence and third-party notices. The executable extracts its bundled libraries
on first launch and requires the same .NET 10 Desktop Runtime as the regular build.

Before publishing a release, restore dependencies, run
`dotnet list Lit3Mail/Lit3Mail.csproj package --vulnerable --include-transitive`
and review any advisories. Build and run the regression checks in
`tests/Lit3Mail.Checks`, including the separate protocol UI, preview recovery,
folder selection and reply window checks.

### Architecture and storage

- **WinForms** provides the desktop interface. 
- **MailKit** and **MimeKit** handle TLS, IMAP and SMTP 
  connections, message parsing, and delivery.
- **WebView2** renders received HTML. 
- **RtfPipe** converts rich-text drafts to
  HTML for sending with a plain-text alternative.
- **SQLite** stores app data including account settings, cached messages, 
  known addresses, and local drafts.
- **Windows Credential Manager** stores mail-server passwords for the current 
  Windows user.
- **Other** Lit3Mail stores window layout and WebView2 profile data in:
  `%LOCALAPPDATA%\Lit3Mail`.
