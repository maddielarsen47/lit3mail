using System.Diagnostics;

namespace Lit3Mail;

public partial class MailForm
{
    private readonly List<MailFileAttachment> composeFiles = [];
    private readonly List<string> openedAttachmentFiles = [];
    private CancellationTokenSource? previewAttachmentLoad;
    private bool choosingComposeFiles;
    private bool loadingComposeFiles;

    private void SetLoadingComposeFiles(bool loading)
    {
        loadingComposeFiles = loading;
        sendMail.Enabled = !loading && ComposeSender?.Mailbox is not null;
        saveDraft.Enabled = !loading && (database is not null || sendMail.Enabled);
        backFromCompose.Enabled = attachFiles.Enabled = removeAttachment.Enabled = !loading;
    }

    private readonly Button attachFiles = new()
    {
        Text = "Attach Files...", AutoSize = true, FlatStyle = FlatStyle.Flat,
        Tag = ToolbarIcon.PaperClip, Padding = new Padding(22, 0, 0, 0)
    };
    private readonly Button openComposeAttachment = new() { Text = "Open", AccessibleName = "Open selected draft attachment", AutoSize = true };
    private readonly Button removeAttachment = new() { Text = "Remove", AutoSize = true };
    private readonly ComboBox composeAttachmentPicker = new()
    {
        AccessibleName = "Files attached to the draft", DropDownStyle = ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat, Width = 225, DisplayMember = nameof(MailFileAttachment.FileName)
    };
    private readonly FlowLayoutPanel composeAttachmentPanel = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8), Visible = false
    };

    private readonly Button openAttachment = new() { Text = "Open", AutoSize = true };
    private readonly ToolTip attachmentNameTip = new() { AutoPopDelay = 15000 };
    private readonly Button saveAllAttachments = new() { Text = "Save All...", AutoSize = true };
    private readonly Button saveAttachment = new() { Text = "Save As...", AutoSize = true };
    private readonly ComboBox previewAttachmentPicker = new()
    {
        AccessibleName = "Received attachments", DropDownStyle = ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat, Width = 225, DisplayMember = nameof(MailAttachmentInfo.FileName)
    };
    private readonly Label previewAttachmentsLoading = new()
    {
        Text = "Loading attachments...", AutoSize = true, Visible = false
    };
    private Label previewAttachmentLabel = null!;
    private readonly Label previewAttachmentStatus = new() { AutoSize = true, Visible = false };
    private readonly Button retryPreviewAttachments = new() { Text = "Retry attachments", AutoSize = true, Visible = false };
    private readonly FlowLayoutPanel previewAttachmentPanel = new()
    {
        AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 4), Visible = false
    };

    private void InitializeAttachmentControls()
    {
        var composeAttachmentLabel = AttachmentLabel();
        composeAttachmentLabel.Anchor = composeAttachmentPicker.Anchor = openComposeAttachment.Anchor = removeAttachment.Anchor = AnchorStyles.Left;
        composeAttachmentLabel.Margin = new Padding(0, 0, 8, 0);
        composeAttachmentPicker.Margin = new Padding(0, 0, 8, 0);
        openComposeAttachment.Margin = new Padding(0, 0, 8, 0);
        removeAttachment.Margin = Padding.Empty;
        composeAttachmentPanel.Controls.Add(composeAttachmentLabel);
        composeAttachmentPanel.Controls.Add(composeAttachmentPicker);
        composeAttachmentPanel.Controls.Add(openComposeAttachment);
        composeAttachmentPanel.Controls.Add(removeAttachment);
        var attachmentEditNote = new Label
        {
            Text = "Edits to opened files won't update attachments. Remove and reattach edited files.",
            AutoSize = true, Margin = new Padding(0, 6, 0, 0)
        };
        composeAttachmentPanel.SetFlowBreak(removeAttachment, true);
        composeAttachmentPanel.Controls.Add(attachmentEditNote);
        composeAttachmentPanel.ClientSizeChanged += (_, _) => attachmentEditNote.MaximumSize =
            new Size(Math.Max(1, composeAttachmentPanel.ClientSize.Width), 0);
        var loadingFont = new Font(Font, FontStyle.Italic);
        previewAttachmentsLoading.Font = loadingFont;
        previewAttachmentsLoading.Disposed += (_, _) => loadingFont.Dispose();
        previewAttachmentPanel.Controls.Add(previewAttachmentsLoading);
        previewAttachmentLabel = AttachmentLabel();
        previewAttachmentPanel.Controls.Add(previewAttachmentLabel);
        previewAttachmentPanel.Controls.Add(previewAttachmentPicker);
        previewAttachmentPanel.Controls.Add(openAttachment);
        previewAttachmentPanel.Controls.Add(saveAttachment);
        previewAttachmentPanel.Controls.Add(saveAllAttachments);
        previewAttachmentPanel.Controls.Add(previewAttachmentStatus);
        previewAttachmentPanel.Controls.Add(retryPreviewAttachments);
        retryPreviewAttachments.Click += async (_, _) =>
        {
            if (SelectedFolder?.Account.Mailbox is not { } mailbox || PreviewMessage is not { } mail) return;
            ShowPreviewAttachmentsLoading();
            await LoadPreviewAttachmentsAsync(mailbox, mail.Id, previewRequest);
        };

        openComposeAttachment.Click += async (_, _) => await OpenComposeAttachmentAsync();
        attachFiles.Click += async (_, _) => await ChooseComposeFilesAsync();
        removeAttachment.Click += (_, _) =>
        {
            int index = composeAttachmentPicker.SelectedIndex;
            if (index < 0)
                return;
            composeFiles.RemoveAt(index);
            RefreshComposeAttachments(index);
        };
        openAttachment.Click += async (_, _) => await SaveReceivedAttachmentAsync(open: true);
        saveAttachment.Click += async (_, _) => await SaveReceivedAttachmentAsync(open: false);
        saveAllAttachments.Click += async (_, _) => await SaveAllReceivedAttachmentsAsync();
        previewAttachmentPicker.SelectedIndexChanged += (_, _) =>
        {
            string? name = (previewAttachmentPicker.SelectedItem as MailAttachmentInfo)?.FileName;
            attachmentNameTip.SetToolTip(previewAttachmentPicker, name);
        };
        previewAttachmentPicker.DropDown += (_, _) =>
        {
            int width = previewAttachmentPicker.Items.Cast<MailAttachmentInfo>()
                .Select(file => TextRenderer.MeasureText(file.FileName, previewAttachmentPicker.Font).Width)
                .DefaultIfEmpty(0).Max();
            int screenWidth = Screen.FromControl(previewAttachmentPicker).WorkingArea.Width;
            previewAttachmentPicker.DropDownWidth = Math.Max(previewAttachmentPicker.Width,
                Math.Min(screenWidth, width + SystemInformation.VerticalScrollBarWidth + 8));
        };
        Disposed += (_, _) =>
        {
            attachmentNameTip.Dispose();
            foreach (string file in openedAttachmentFiles)
                DeleteOpenedAttachment(file);
        };

        static Label AttachmentLabel() => new() { Text = "Attachments", AutoSize = true, Margin = new Padding(0, 7, 6, 0) };
    }

    private async Task OpenAttachmentFileAsync(string path)
    {
        if (string.Equals(Path.GetExtension(path), ".eml", StringComparison.OrdinalIgnoreCase))
            await OpenEmlAsync(path);
        else
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private async Task OpenComposeAttachmentAsync()
    {
        if (composeAttachmentPicker.SelectedItem is not MailFileAttachment attachment)
            return;
        string directory = Path.Combine(Path.GetTempPath(), "Lit3Mail", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, SafeAttachmentName(attachment.FileName));
        bool opened = false;
        openComposeAttachment.Enabled = false;
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(path, attachment.Bytes, mailboxLifetime.Token);
            // Draft attachments may have come from a forwarded email or a saved server draft.
            await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", mailboxLifetime.Token);
            if (IsDisposed)
                return;
            await OpenAttachmentFileAsync(path);
            openedAttachmentFiles.Add(path);
            opened = true;
        }
        catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed)
                ThemedPopup.Show(ComposeDialogOwner, MailOperationError(error, "Could not open the attachment."), Text);
        }
        finally
        {
            if (!opened)
                DeleteOpenedAttachment(path);
            if (!IsDisposed)
                openComposeAttachment.Enabled = true;
        }
    }

    private void EnableComposeFileDrop(Control control, bool includeChildren = true)
    {
        control.AllowDrop = true;
        control.DragEnter += UpdateDrop;
        control.DragOver += UpdateDrop;
        control.DragDrop += async (_, args) =>
        {
            if (CanDrop(args) && args.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                await AddComposeFilesAsync(paths);
        };
        if (!includeChildren)
            return;
        foreach (Control child in control.Controls)
            EnableComposeFileDrop(child);
        control.ControlAdded += (_, args) =>
        {
            if (args.Control is { } child)
                EnableComposeFileDrop(child);
        };

        bool CanDrop(DragEventArgs args) => composePage.Enabled && !loadingComposeFiles && !composeSession.OperationPending &&
            (args.AllowedEffect & DragDropEffects.Copy) != 0 &&
            args.Data?.GetDataPresent(DataFormats.FileDrop) == true;
        void UpdateDrop(object? sender, DragEventArgs args) =>
            args.Effect = CanDrop(args) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async Task ChooseComposeFilesAsync()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Attach files", Multiselect = true, CheckFileExists = true, RestoreDirectory = true
        };
        choosingComposeFiles = true;
        try
        {
            if (picker.ShowDialog(ComposeDialogOwner) != DialogResult.OK)
                return;
        }
        finally
        {
            choosingComposeFiles = false;
        }

        await AddComposeFilesAsync(picker.FileNames);
    }

    private async Task AddComposeFilesAsync(IEnumerable<string> paths)
    {
        if (!composePage.Enabled || loadingComposeFiles || composeSession.OperationPending)
            return;
        SetLoadingComposeFiles(true);
        var failed = new List<string>();
        var oversized = new List<string>();
        int totalBytes = composeFiles.Sum(file => file.Bytes.Length);
        var token = mailboxLifetime.Token;
        try
        {
            foreach (string path in paths)
            {
                string name = Path.GetFileName(path);
                try
                {
                    int remaining = ComposeAttachmentLimits.RemainingFileBytes(totalBytes);
                    var file = await Task.Run(async () =>
                    {
                        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        long length = input.Length;
                        if (length > remaining)
                            return null;
                        byte[] bytes = new byte[(int)length];
                        await input.ReadExactlyAsync(bytes, token);
                        return new MailFileAttachment(name, MimeKit.MimeTypes.GetMimeType(name), bytes);
                    }, token);
                    token.ThrowIfCancellationRequested();
                    if (file is null)
                    {
                        oversized.Add(name);
                        continue;
                    }
                    totalBytes += file.Bytes.Length;
                    composeFiles.Add(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    failed.Add(name);
                }
            }
            if (!IsDisposed)
            {
                RefreshComposeAttachments(composeFiles.Count - 1);
                string readError = failed.Count == 0 ? "" : $"Could not attach {string.Join(", ", failed)}.";
                string sizeError = oversized.Count == 0 ? "" :
                    $"{ComposeAttachmentLimits.Error} Skipped {string.Join(", ", oversized)}.";
                composeStatus.Text = $"{readError} {sizeError}".Trim();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!IsDisposed)
                SetLoadingComposeFiles(false);
        }
    }

    private async Task IncludeOriginalAttachmentsAsync(IMailbox mailbox, Guid messageId,
        IReadOnlyList<MailAttachmentInfo>? knownAttachments, bool isReply)
    {
        SetLoadingComposeFiles(true);
        composeStatus.Text = "Loading original attachments...";
        var token = mailboxLifetime.Token;
        var failed = new List<string>();
        var oversized = new List<string>();
        int totalBytes = composeFiles.Sum(file => file.Bytes.Length);
        try
        {
            var attachments = knownAttachments ?? await mailbox.GetAttachmentsAsync(messageId, token);
            attachments = await TnefAttachments.ResolveAsync(mailbox, messageId, attachments, token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed)
                return;
            string warning = attachments.Any(file => file.IsTnef)
                ? "Could not unpack winmail.dat. It was skipped. You can save it from the original message." : "";
            composeStatus.Text = warning;
            if (!attachments.Any(file => !file.IsTnef) ||
                (isReply && ThemedPopup.Show(ComposeDialogOwner, "Include attachments from the original email?", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes))
                return;

            composeStatus.Text = "Loading original attachments...";
            foreach (var attachment in attachments)
            {
                if (attachment.IsTnef)
                    continue;
                string name = SafeAttachmentName(attachment.FileName);
                try
                {
                    using var output = new ComposeAttachmentLimits.DecodeBuffer(
                        ComposeAttachmentLimits.RemainingFileBytes(totalBytes));
                    await attachment.CopyToAsync(mailbox, messageId, output, token);
                    token.ThrowIfCancellationRequested();
                    byte[] bytes = output.ToArray();
                    composeFiles.Add(new(name, attachment.MediaType, bytes));
                    totalBytes += bytes.Length;
                }
                catch (DraftSizeException)
                {
                    oversized.Add(name);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    failed.Add(name);
                }
            }

            if (!IsDisposed)
            {
                string downloadError = failed.Count == 0 ? "" : $"Could not attach {string.Join(", ", failed)}.";
                string sizeError = oversized.Count == 0 ? "" :
                    $"{ComposeAttachmentLimits.Error} Skipped {string.Join(", ", oversized)}.";
                composeStatus.Text = $"{warning} {downloadError} {sizeError}".Trim();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed)
                composeStatus.Text = MailOperationError(error, "Could not load original attachments.");
        }
        finally
        {
            if (!IsDisposed)
            {
                RefreshComposeAttachments(composeFiles.Count - 1);
                SetLoadingComposeFiles(false);
            }
        }
    }

    private void SetComposeAttachments(IReadOnlyList<MailFileAttachment>? files)
    {
        composeFiles.Clear();
        if (files is not null)
            composeFiles.AddRange(files);
        RefreshComposeAttachments(0);
    }

    private void RefreshComposeAttachments(int selectedIndex)
    {
        composeAttachmentPicker.Items.Clear();
        composeAttachmentPicker.Items.AddRange(composeFiles.Cast<object>().ToArray());
        composeAttachmentPanel.Visible = composeFiles.Count > 0;
        if (composeFiles.Count > 0)
            composeAttachmentPicker.SelectedIndex = Math.Clamp(selectedIndex, 0, composeFiles.Count - 1);
    }

    private void ResetPreviewAttachments()
    {
        previewAttachmentLoad?.Cancel();
        retryPreviewAttachments.Hide();
        previewAttachmentPanel.Hide();
        previewAttachmentPicker.Items.Clear();
        previewAttachmentStatus.Hide();
        previewAttachmentsLoading.Hide();
    }

    private void ShowPreviewAttachmentsLoading()
    {
        previewAttachmentStatus.Hide();
        retryPreviewAttachments.Hide();
        previewAttachmentLabel.Hide();
        previewAttachmentPicker.Hide();
        openAttachment.Hide();
        saveAttachment.Hide();
        saveAllAttachments.Hide();
        previewAttachmentsLoading.Show();
        previewAttachmentPanel.Show();
    }

    private async Task LoadPreviewAttachmentsAsync(IMailbox mailbox, Guid messageId, int request, IReadOnlyList<MailAttachmentInfo>? known = null)
    {
        using var load = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
        previewAttachmentLoad = load;
        try
        {
            var files = known ?? await mailbox.GetAttachmentsAsync(messageId, load.Token);
            var resolved = await TnefAttachments.ResolveAsync(mailbox, messageId, files, load.Token);
            if (load.IsCancellationRequested || IsDisposed || request != previewRequest)
                return;

            // Reuse the decoded files for replies without changing the cached server metadata.
            if (previewContent is not null)
                previewContent = previewContent with { AttachmentList = resolved };
            DisplayPreviewAttachments(resolved);
            if (known is null && !previewSignature.HasStatus && previewContent is { } body &&
                PreviewMessage is { } current && current.Id == messageId && mailbox is ServerMailbox server &&
                server.HasKnownSignature(messageId))
                CheckPreviewSignature(current, body, server);
            if ((known is null || files.Any(file => file.IsTnef)) && SelectedFolder is { } entry)
                UpdatePaperclip(entry.Account, messageId, resolved.Count > 0,
                    resolved.Any(file => file.ExtractedBytes is not null) ? PreviewMessage?.Folder : null);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed && request == previewRequest)
            {
                previewAttachmentPicker.Hide();
                openAttachment.Hide();
                saveAttachment.Hide();
                saveAllAttachments.Hide();
                previewAttachmentsLoading.Hide();
                previewAttachmentStatus.Text = MailOperationError(error, "Could not load attachments.");
                retryPreviewAttachments.Show();
                previewAttachmentStatus.Show();
                previewAttachmentPanel.Show();
            }
        }
        finally
        {
            if (ReferenceEquals(previewAttachmentLoad, load))
                previewAttachmentLoad = null;
        }
    }

    private void ShowOfflineAttachments()
    {
        previewAttachmentsLoading.Hide();
        previewAttachmentLabel.Hide();
        previewAttachmentPicker.Hide();
        openAttachment.Hide();
        saveAttachment.Hide();
        saveAllAttachments.Hide();
        previewAttachmentStatus.Text = "Reconnect and reopen this message to download attachments.";
        previewAttachmentStatus.Show();
        previewAttachmentPanel.Show();
    }

    private void DisplayPreviewAttachments(IReadOnlyList<MailAttachmentInfo> files, bool canDownload = true)
    {
        retryPreviewAttachments.Hide();
        if (!canDownload && files.Any(file => file.IsTnef))
        {
            files = files.Where(file => !file.IsTnef).ToArray();
            if (files.Count == 0 && PreviewMessage is { } current && ShowPaperclip(current))
            {
                ShowOfflineAttachments();
                return;
            }
        }
        if (PreviewMessage is { } mail)
            previewDetails.Text = MessagePreviewDetails(mail, files.Count > 0);
        previewAttachmentsLoading.Hide();
        previewAttachmentPicker.Items.Clear();
        if (files.Count == 0)
        {
            previewAttachmentPanel.Hide();
            return;
        }
        previewAttachmentLabel.Show();
        previewAttachmentPicker.Items.AddRange(files.Cast<object>().ToArray());
        previewAttachmentPicker.SelectedIndex = 0;
        previewAttachmentPicker.Show();
        openAttachment.Visible = saveAttachment.Visible = saveAllAttachments.Visible = canDownload;
        previewAttachmentStatus.Text = "Only file names are cached. Reconnect and reopen the message to download attachments.";
        previewAttachmentStatus.Visible = !canDownload;
        previewAttachmentPanel.Show();
    }

    private async Task SaveReceivedAttachmentAsync(bool open)
    {
        if (SelectedFolder?.Account.Mailbox is not { } mailbox || SelectedMessage is not { } message ||
            previewAttachmentPicker.SelectedItem is not MailAttachmentInfo attachment)
            return;

        string name = SafeAttachmentName(attachment.FileName);
        string path;
        if (open)
        {
            string directory = Path.Combine(Path.GetTempPath(), "Lit3Mail", Guid.NewGuid().ToString("N"));
            path = Path.Combine(directory, name);
        }
        else
        {
            using var picker = new SaveFileDialog { FileName = name, Title = "Save attachment", RestoreDirectory = true };
            if (picker.ShowDialog(ComposeDialogOwner) != DialogResult.OK)
                return;
            path = picker.FileName;
        }

        openAttachment.Enabled = saveAttachment.Enabled = saveAllAttachments.Enabled = false;
        bool opened = false;
        try
        {
            if (open)
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await DownloadAttachmentToFileAsync(mailbox, message.Id, attachment, path, open, mailboxLifetime.Token);
            if (open && !IsDisposed)
            {
                await OpenAttachmentFileAsync(path);
                openedAttachmentFiles.Add(path);
                opened = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed)
                ThemedPopup.Show(this, MailOperationError(error,
                    open ? "Could not open the attachment." : "Could not save the attachment."), Text);
        }
        finally
        {
            if (open && !opened)
                DeleteOpenedAttachment(path);
            if (!IsDisposed)
                openAttachment.Enabled = saveAttachment.Enabled = saveAllAttachments.Enabled = true;
        }
    }

    private async Task SaveAllReceivedAttachmentsAsync()
    {
        if (SelectedFolder?.Account.Mailbox is not { } mailbox || SelectedMessage is not { } message)
            return;

        var attachments = previewAttachmentPicker.Items.Cast<MailAttachmentInfo>().ToArray();
        using var picker = new FolderBrowserDialog
        {
            Description = "Choose a folder to save all attachments",
            UseDescriptionForTitle = true
        };
        if (attachments.Length == 0 || picker.ShowDialog(ComposeDialogOwner) != DialogResult.OK)
            return;

        openAttachment.Enabled = saveAttachment.Enabled = saveAllAttachments.Enabled = false;
        var token = mailboxLifetime.Token;
        try
        {
            var failed = await SaveAttachmentsToFolderAsync(mailbox, message.Id, attachments, picker.SelectedPath, token);

            if (failed.Count > 0 && !IsDisposed)
                ThemedPopup.Show(this, $"Could not save {string.Join(", ", failed)}.", Text);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!IsDisposed)
                openAttachment.Enabled = saveAttachment.Enabled = saveAllAttachments.Enabled = true;
        }
    }

    private static async Task<List<string>> SaveAttachmentsToFolderAsync(IMailbox? mailbox, Guid messageId,
        IEnumerable<MailAttachmentInfo> attachments, string directory, CancellationToken token)
    {
        var failed = new List<string>();
        foreach (var attachment in attachments)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string name = SafeAttachmentName(attachment.FileName);
                string target = Path.Combine(directory, name);
                for (int suffix = 2; File.Exists(target) || Directory.Exists(target); suffix++)
                    target = Path.Combine(directory,
                        $"{Path.GetFileNameWithoutExtension(name)} ({suffix}){Path.GetExtension(name)}");
                await DownloadAttachmentToFileAsync(mailbox, messageId, attachment, target,
                    requireInternetZone: false, token, overwrite: false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed.Add(attachment.FileName);
            }
        }
        return failed;
    }

    internal static string SafeAttachmentName(string original)
    {
        string name = original.Replace('\\', '/').Split('/').Last();
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        name = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim(' ', '.');
        string stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3]))
            name = "_" + name;
        return name.Length == 0 ? "attachment" : name;
    }

    internal static async Task DownloadAttachmentToFileAsync(IMailbox? mailbox, Guid id, MailAttachmentInfo attachment, string target,
        bool requireInternetZone, CancellationToken token, bool overwrite = true)
    {
        string partial = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.part");
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous))
                await attachment.CopyToAsync(mailbox, id, output, token);

            try
            {
                await File.WriteAllTextAsync(partial + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token);
            }
            catch (Exception error) when (!requireInternetZone &&
                error is (IOException or UnauthorizedAccessException or NotSupportedException))
            {
                // The destination volume can lack support for alternate streams.
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite);
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void DeleteOpenedAttachment(string file)
    {
        try
        {
            File.Delete(file);
            Directory.Delete(Path.GetDirectoryName(file)!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void ApplyAttachmentTheme(Color surface, Color chrome, Color ink, Color border, Color selected)
    {
        foreach (var picker in new[] { composeAttachmentPicker, previewAttachmentPicker })
        {
            picker.BackColor = chrome;
            picker.ForeColor = ink;
        }
        composeAttachmentPanel.ForeColor = previewAttachmentPanel.ForeColor = ink;
        previewAttachmentPanel.BackColor = surface;
        foreach (var button in composeAttachmentPanel.Controls.OfType<Button>()
            .Concat(previewAttachmentPanel.Controls.OfType<Button>()))
            StyleButton(button, chrome, ink, border, selected);
    }
}
