using System.IO.Compression;

namespace Lit3Mail;

public partial class MailForm
{
    private readonly Button exportMail = new() { Text = "Export...", AutoSize = true, Dock = DockStyle.Bottom };
    private CancellationTokenSource? exportCancellation;
    private Task exportCompletion = Task.CompletedTask;
    private ContextMenuStrip exportMenu = null!;

    private void InitializeExport()
    {
        exportMenu = new ContextMenuStrip(components!) { ShowImageMargin = false };
        var selection = new ToolStripMenuItem("Export selected messages...");
        var folder = new ToolStripMenuItem("Export entire folder...");
        selection.Click += async (_, _) => await ExportMessagesAsync(selectionOnly: true);
        folder.Click += async (_, _) => await ExportMessagesAsync(selectionOnly: false);
        exportMenu.Items.AddRange([selection, folder]);

        var messageMenu = new ContextMenuStrip(components!);
        var saveMessage = new ToolStripMenuItem("Export mail...") { ShortcutKeyDisplayString = "Ctrl+S" };
        saveMessage.Click += async (_, _) => await ExportMessagesAsync(true);
        messageMenu.Items.Add(saveMessage);
        messageMenu.Opening += (_, e) => e.Cancel = !selectionMade || messages.SelectedRows.Count == 0;
        messages.ContextMenuStrip = messageMenu;
        messages.CellMouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0) return;
            if (!messages.Rows[e.RowIndex].Selected)
            {
                messages.ClearSelection();
                messages.CurrentCell = messages.Rows[e.RowIndex].Cells.Cast<DataGridViewCell>().First(cell => cell.Visible);
                messages.Rows[e.RowIndex].Selected = true;
            }
            _ = SelectCurrentMessage();
        };
        exportMail.Click += (_, _) =>
        {
            bool available = SelectedFolder?.Account.Mailbox is not null && !updatingMessageFolders && exportCancellation is null;
            selection.Enabled = available && selectionMade && messages.SelectedRows.Count > 0;
            folder.Enabled = available;
            exportMenu.Show(exportMail, new Point(0, exportMail.Height));
        };
    }

    private sealed class ExportMenuColors(Color background, Color border) : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => background;
        public override Color MenuBorder => border;
    }

    private sealed class ExportMenuRenderer(Color background, Color ink, Color muted, Color border,
        Color hover, Color hoverText) : ToolStripProfessionalRenderer(new ExportMenuColors(background, border))
    {
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            bool highlighted = e.Item.Enabled && e.Item.Selected;
            using var fill = new SolidBrush(highlighted ? hover : background);
            e.Graphics.FillRectangle(fill, new Rectangle(Point.Empty, e.Item.Size));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? muted : e.Item.Selected ? hoverText : ink;
            base.OnRenderItemText(e);
        }
    }

    private async Task ExportMessagesAsync(bool selectionOnly, FolderEntry? targetFolder = null,
        MailSummary? capturedMessage = null, IWin32Window? owner = null, byte[]? originalEml = null)
    {
        if (updatingMessageFolders || exportCancellation is not null ||
            originalEml is null && (targetFolder ?? SelectedFolder)?.Account.Mailbox is null)
            return;
        var entry = targetFolder ?? SelectedFolder;
        var mailbox = entry?.Account.Mailbox;
        var folder = entry?.Folder ?? "";
        var ids = capturedMessage is not null ? new HashSet<Guid> { capturedMessage.Id }
            : selectionOnly ? SelectedMessageIds() : null;
        if (selectionOnly && capturedMessage is null && (!selectionMade || ids?.Count == 0))
            return;

        if (ids is null)
        {
            try { ids = (await mailbox!.GetExportMessageIdsAsync(folder, mailboxLifetime.Token)).ToHashSet(); }
            catch (OperationCanceledException) when (mailboxLifetime.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!IsDisposed) ShowBatchStatus(MailOperationError(error, "Could not prepare the export."));
                return;
            }
        }
        if (IsDisposed || mailboxLifetime.IsCancellationRequested || exportCancellation is not null)
            return;
        if (ids.Count == 0)
        {
            ShowBatchStatus("There are no messages to export.");
            return;
        }
        bool single = ids.Count == 1;
        var singleMessage = capturedMessage ?? (single ? messages.Rows.Cast<DataGridViewRow>()
            .Select(row => (MailSummary)row.Tag!).FirstOrDefault(mail => ids.Contains(mail.Id)) : null);

        using var picker = new SaveFileDialog
        {
            Filter = single ? "Email message (*.eml)|*.eml" : "ZIP archive (*.zip)|*.zip",
            DefaultExt = single ? "eml" : "zip", AddExtension = true,
            FileName = single ? new ExportFileNames().Message(singleMessage?.Date, singleMessage?.Subject)
                : $"{ExportFileNames.SafeStem(entry!.Account.Counts.GetValueOrDefault(folder)?.LabelName ?? folder, "Mail")}.zip",
            RestoreDirectory = true
        };
        if (picker.ShowDialog(owner ?? ComposeDialogOwner) != DialogResult.OK)
            return;

        string target = picker.FileName;
        string partial = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.part");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(mailboxLifetime.Token);
        exportCancellation = cancellation;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        exportCompletion = completion.Task;
        var progress = new Progress<(int Done, int Total)>(state =>
        {
            if (!IsDisposed && ReferenceEquals(exportCancellation, cancellation))
                batchStatus.Text = $"Exporting {state.Done:N0} of {state.Total:N0} messages...";
        });
        ShowBatchStatus("Preparing export...", cancellable: true);
        try
        {
            await Task.Run(async () =>
            {
                await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    if (originalEml is not null)
                        await output.WriteAsync(originalEml, cancellation.Token);
                    else
                        await WriteMailExportAsync(mailbox!, folder, ids, output, progress, cancellation.Token);
                }

                cancellation.Token.ThrowIfCancellationRequested();
                File.Move(partial, target, overwrite: true);
            }, cancellation.Token);
            if (!IsDisposed)
                ShowBatchStatus("Export complete.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!IsDisposed)
                ShowBatchStatus("Export cancelled.");
        }
        catch (Exception error)
        {
            if (!IsDisposed)
                ShowBatchStatus($"{MailOperationError(error, "Export failed.")} The destination file was left unchanged.");
        }
        finally
        {
            exportCancellation = null;
            try { File.Delete(partial); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            completion.TrySetResult();
        }
    }

    internal static async Task WriteMailExportAsync(IMailbox mailbox, string folder, IReadOnlySet<Guid> ids,
        Stream output, IProgress<(int Done, int Total)> progress, CancellationToken token)
    {
        if (ids.Count == 1)
            await mailbox.ExportMessageAsync(folder, ids.Single(), output, token);
        else
        {
            using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            await mailbox.ExportAsync(folder, ids, archive, progress, token);
        }
    }
}
