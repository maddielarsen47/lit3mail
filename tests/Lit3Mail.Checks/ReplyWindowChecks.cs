using System.Reflection;
using Lit3Mail;

internal static partial class Program
{
    private static byte[] WinmailSample(string? name = null, bool inline = false, bool outlook = false,
        bool includeReport = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Attribute(byte level, int tag, byte[] value)
        {
            writer.Write(level);
            writer.Write(tag);
            writer.Write(value.Length);
            writer.Write(value);
            writer.Write((ushort)value.Sum(b => (int)b));
        }
        writer.Write(0x223e9f78);
        writer.Write((ushort)1);
        Attribute(1, 0x89006, [0, 0, 1, 0]);
        Attribute(1, 0x69007, [0xe4, 4, 0, 0, 0, 0, 0, 0]);
        const string cid = "12345678-1234-4321-1234-123456789012";
        byte[] Property(int tag, byte[] value)
        {
            using var bytes = new MemoryStream();
            using var field = new BinaryWriter(bytes);
            field.Write(tag);
            field.Write(1);
            field.Write(value.Length);
            field.Write(value);
            while (bytes.Length % 4 != 0) field.Write((byte)0);
            return bytes.ToArray();
        }
        if (outlook)
            Attribute(1, 0x69003, [1,0,0,0, .. Property(0x10130102,
                System.Text.Encoding.UTF8.GetBytes($"<html><body>Regards<img src=\"cid:{cid}\"></body></html>"))]);
        if (name is not null)
        {
            Attribute(2, 0x69002, [1, 0, 255, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0]);
            Attribute(2, 0x18010, System.Text.Encoding.ASCII.GetBytes(name + "\0"));
            Attribute(2, 0x6800f, [42, 43]);
            if (outlook)
                Attribute(2, 0x69005, [3,0,0,0,
                    .. Property(0x3712001f, System.Text.Encoding.Unicode.GetBytes(cid + "\0")),
                    .. Property(0x3707001f, System.Text.Encoding.Unicode.GetBytes(name + "\0")),
                    .. Property(0x370e001f, System.Text.Encoding.Unicode.GetBytes("image/png\0"))]);
            else if (inline)
                Attribute(2, 0x69005, [1,0,0,0, 30,0,18,55, 1,0,0,0, 4,0,0,0, 97,64,98,0]);
        }
        if (includeReport)
        {
            Attribute(2, 0x69002, [1, 0, 255, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0]);
            Attribute(2, 0x18010, "report.html\0"u8.ToArray());
            Attribute(2, 0x6800f, "<p>Report</p>"u8.ToArray());
        }
        return stream.ToArray();
    }

    private static void CheckReplyWindows(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "drafts.db"));
        using var form = new MailForm(store);
        using var host = new Form { Opacity = 0, ShowInTaskbar = false };
        object Field(MailForm editor, string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(editor)!;
        var accounts = (System.Collections.IList)Field(form, "accounts");
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "me@example.test", null], null)!;
        accounts.Clear(); accounts.Add(account);
        var folderType = typeof(MailForm).GetNestedType("FolderEntry", BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(folderType, Instance, null, [account, "Inbox"], null)!;
        var open = typeof(MailForm).GetMethod("OpenResponseAsync", Instance)!;
        var save = typeof(MailForm).GetMethod("AutoSaveComposeAsync", Instance)!;
        Exception? failure = null;
        host.Shown += async (_, _) =>
        {
            try
            {
                foreach (string name in new[] { "First", "Second" })
                {
                    var mail = new MailSummary(Guid.NewGuid(), "Inbox", false, false, false, name, "", DateTime.Now,
                        name.ToLowerInvariant() + "@example.test", "me@example.test", "copy@example.test", "",
                        BccAddresses: "hidden@example.test", ExplicitReplyToAddresses: name == "First" ? "reply@example.test" : "",
                        Contacts: name == "First" ? [new("first@example.test", "Original Sender"),
                            new("me@example.test", "Original Recipient"), new("reply@example.test", "Reply Contact")] : null);
                    await (Task)open.Invoke(form, [true, false, entry, mail, new MailContent("Original " + name), false])!;
                }
                var editors = ((IEnumerable<MailForm>)Field(form, "replyEditors")).ToArray();
                var source = new SlowCountsMailbox { AttachmentData = new(TaskCreationOptions.RunContinuationsAsynchronously) };
                MailAttachmentInfo[] wrapper = [new("2", "WINMAIL.DAT", "application/octet-stream")];
                var include = typeof(MailForm).GetMethod("IncludeOriginalAttachmentsAsync", Instance)!;
                var loading = (Task)include.Invoke(editors[0], [source, Guid.NewGuid(), wrapper, true])!;
                Check(!loading.IsCompleted && ((Control)Field(editors[0], "composeBody")).Enabled &&
                    !((Control)Field(editors[0], "saveDraft")).Enabled && !((Control)Field(editors[0], "attachFiles")).Enabled,
                    "Editor stays enabled while attachments load");
                source.AttachmentData.SetResult(WinmailSample());
                await loading;
                Check(((Control)Field(editors[0], "saveDraft")).Enabled &&
                    ((Control)Field(editors[0], "composeStatus")).Text == "" &&
                    ((List<MailFileAttachment>)Field(editors[0], "composeFiles")).Count == 0,
                    "Formatting-only TNEF is skipped without prompting");
                async Task<IReadOnlyList<MailAttachmentInfo>> Resolve(byte[] data)
                {
                    source.AttachmentData = new();
                    source.AttachmentData.SetResult(data);
                    return await TnefAttachments.ResolveAsync(source, Guid.NewGuid(), wrapper, default);
                }
                var extracted = (await Resolve(WinmailSample("report.txt"))).Single();
                Check(extracted.FileName == "report.txt" && extracted.ExtractedBytes is [42, 43], "TNEF file is preserved");
                Check((await Resolve(WinmailSample("logo.png", true))).Count == 0, "Inline TNEF image is skipped");
                Check((await Resolve(WinmailSample("image.png", outlook: true))).Count == 0, "Outlook signature with GUID content ID is skipped");
                var report = (await Resolve(WinmailSample("image.png", outlook: true, includeReport: true))).Single();
                Check(report.FileName == "report.html" && report.ExtractedBytes.AsSpan().SequenceEqual("<p>Report</p>"u8),
                    "Named HTML attachment survives alongside an Outlook HTML body and signature");
                Check((await Resolve(WinmailSample("photo.png"))).Single().FileName == "photo.png",
                    "Standalone TNEF image stays available");
                Check((await Resolve([1, 2, 3])).Single() == wrapper[0], "Invalid TNEF remains downloadable");
                await (Task)include.Invoke(editors[0], [source, Guid.NewGuid(), new[] { extracted }, false])!;
                var forwarded = (List<MailFileAttachment>)Field(editors[0], "composeFiles");
                Check(forwarded.Single().Bytes is [42, 43], "Forward uses the extracted bytes instead of the wrapper");
                forwarded.Clear();
                Check(editors.Length == 2 && editors.All(editor => ((Form)Field(editor, "composeWindow")).Visible),
                    "Two replies open in separate visible windows");
                Check(editors.All(editor => ((Control)Field(editor, "composeBcc")).Text == ""),
                    "Inbox replies do not copy BCC recipients");
                string firstQuote = ((MailBodyEditor)Field(editors[0], "composeBody")).Text;
                Check(firstQuote.Contains("From: Original Sender <first@example.test>") &&
                    firstQuote.Contains("To: Original Recipient <me@example.test>") &&
                    firstQuote.Contains("CC: copy@example.test") &&
                    firstQuote.Contains("Reply-To: Reply Contact <reply@example.test>") &&
                    !firstQuote.Contains("hidden@example.test"),
                    "Quote headers include original names, retain unnamed addresses and omit BCC");
                Check(((MailBodyEditor)Field(editors[1], "composeBody")).Text.Contains("From: second@example.test"),
                    "Messages without names retain address-only quote headers");
                for (int i = 0; i < 2; i++)
                {
                    ((MailBodyEditor)Field(editors[i], "composeBody")).SetPlainText("Reply " + i);
                    ((List<MailFileAttachment>)Field(editors[i], "composeFiles")).Add(new("file" + i, "text/plain", [(byte)i]));
                    Check(await (Task<bool>)save.Invoke(editors[i], null)!, "Reply saves independently");
                }
                var drafts = store.ListLocalDrafts().Select(item => store.LoadLocalDraft(item.Id)!).ToArray();
                Check(drafts.Length == 2 && drafts.Any(draft => draft.Editor.Subject == "Re: First" &&
                    draft.Editor.To == "reply@example.test" && draft.Editor.BodyRtf.Contains("Reply 0") && draft.Files.Single().FileName == "file0") &&
                    drafts.Any(draft => draft.Editor.Subject == "Re: Second" && draft.Editor.To == "second@example.test" &&
                    draft.Editor.BodyRtf.Contains("Reply 1") && draft.Files.Single().FileName == "file1"),
                    "Recipients, bodies, attachments and automatic drafts remain separate");
                var activeBody = (MailBodyEditor)Field(editors[0], "composeBody");
                activeBody.SetPlainText("Changes since automatic save");
                bool deleteDisabled = false;
                using (var pickerTimer = new System.Windows.Forms.Timer { Interval = 50 })
                {
                    pickerTimer.Tick += (_, _) =>
                    {
                        var picker = Application.OpenForms.OfType<Form>().FirstOrDefault(window => window.Text == "Local Drafts");
                        if (picker is null) return;
                        pickerTimer.Stop();
                        var list = picker.Controls.OfType<ListBox>().Single();
                        list.SelectedItem = list.Items.Cast<LocalDraftEntry>().Single(item => item.Subject == "Re: First");
                        var actions = picker.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>();
                        deleteDisabled = !actions.Single(button => button.Text == "Delete").Enabled;
                        actions.Single(button => button.Text == "Open").PerformClick();
                    };
                    pickerTimer.Start();
                    await (Task)typeof(MailForm).GetMethod("OpenLocalDraftAsync", Instance)!.Invoke(form, null)!;
                }
                Check(deleteDisabled && typeof(MailForm).GetField("composeWindow", Instance)!.GetValue(form) is null &&
                    activeBody.GetVisibleText() == "Changes since automatic save",
                    "Local Drafts protects open replies and reuses the editor with the latest changes");
                activeBody.SetPlainText("Reply 0");
                using (var promptTimer = new System.Windows.Forms.Timer { Interval = 50 })
                {
                    promptTimer.Tick += (_, _) =>
                    {
                        var prompt = Application.OpenForms.Cast<Form>().FirstOrDefault(window => window.Text == "Close draft");
                        if (prompt is null) return;
                        prompt.DialogResult = DialogResult.Cancel;
                        promptTimer.Stop();
                    };
                    promptTimer.Start();
                    await (Task)typeof(MailForm).GetMethod("CloseReplyEditorsBeforeExitAsync", Instance)!.Invoke(form, null)!;
                }
                Check(editors.All(editor => ((Form)Field(editor, "composeWindow")).Visible),
                    "Keep Editing cancels application exit and preserves both replies");
                var pending = new TaskCompletionSource<bool>();
                typeof(MailForm).GetField("composeAutoSaveTask", Instance)!.SetValue(editors[0], pending.Task);
                Check((bool)typeof(MailForm).GetProperty("HasPendingShutdownWork", Instance)!.GetValue(form)!,
                    "Application shutdown waits for reply window saves");
                pending.SetResult(true);
                typeof(MailForm).GetField("composeAutoSaveTask", Instance)!.SetValue(editors[0], null);
                ((ComboBox)Field(form, "theme")).SelectedIndex = 2;
                Check(editors.All(editor => ((ComboBox)Field(editor, "theme")).SelectedIndex == 2),
                    "Theme changes reach every reply editor");
                typeof(MailForm).GetMethod("FinishCompose", Instance)!.Invoke(editors[0], null);
                Check(((Form)Field(editors[1], "composeWindow")).Visible &&
                    ((MailBodyEditor)Field(editors[1], "composeBody")).Text.Contains("Reply 1"),
                    "Closing one reply leaves the other open and editable");
                Check(ReferenceEquals(Field(form, "sendGate"), Field(editors[1], "sendGate")),
                    "Reply windows share the existing send serialization gate");
                var newMail = typeof(MailForm).GetMethod("OpenNewCompose", Instance)!;
                newMail.Invoke(form, [account]);
                newMail.Invoke(form, [account]);
                form.OpenMailto("mailto:one@example.test?subject=First%20link&body=First%20body");
                form.OpenMailto("mailto:two@example.test?subject=Second%20link");
                var openEditors = ((IEnumerable<MailForm>)Field(form, "replyEditors"))
                    .Where(editor => Field(editor, "composeWindow") is Form { Visible: true }).ToArray();
                Check(openEditors.Length == 5,
                    "New Email and mailto links each open immediately alongside an existing reply");
                Check(openEditors.Count(editor => ((TextBox)Field(editor, "composeSubject")).Text == "") == 2 &&
                    openEditors.Any(editor => ((TextBox)Field(editor, "composeSubject")).Text == "First link" &&
                        ((Control)Field(editor, "composeTo")).Text.Contains("one@example.test") &&
                        ((MailBodyEditor)Field(editor, "composeBody")).Text.Contains("First body")) &&
                    openEditors.Any(editor => ((TextBox)Field(editor, "composeSubject")).Text == "Second link" &&
                        ((Control)Field(editor, "composeTo")).Text.Contains("two@example.test")),
                    "New messages remain blank and separate mailto requests retain their own content");
                Check(((MailBodyEditor)Field(editors[1], "composeBody")).Text.Contains("Reply 1"),
                    "Opening new messages preserves an existing draft");
                var page = (Panel)Field(editors[1], "composePage");
                var scroll = page.Controls.OfType<Panel>().Single();
                var table = scroll.Controls.OfType<TableLayoutPanel>().Single();
                foreach (bool quoteVisible in new[] { false, true, false })
                {
                    typeof(MailForm).GetMethod("SetComposeQuoteVisible", Instance)!.Invoke(editors[1], [quoteVisible]);
                    foreach (int height in new[] { 650, 1200, 650 })
                    {
                        ((Form)Field(editors[1], "composeWindow")).Height = height;
                        scroll.AutoScrollPosition = new Point(0, 10000);
                        Application.DoEvents();
                        Check(table.Height >= scroll.ClientSize.Height - 2 &&
                            table.Height - table.Controls.Cast<Control>().Where(control => control.Visible)
                                .Max(control => control.Bottom + control.Margin.Bottom) <= 2,
                            $"Compose content has no trailing space at height {height}, quote visible: {quoteVisible}");
                    }
                }
                var sent = Activator.CreateInstance(folderType, Instance, null, [account, "Sent"], null)!;
                var original = new MailSummary(Guid.NewGuid(), "Sent", true, false, false, "Private copies", "", DateTime.Now,
                    "me@example.test", "reader@example.test", "", "", BccAddresses: "hidden@example.test; second@example.test");
                foreach (var (reply, all) in new[] { (true, false), (true, true), (false, false) })
                {
                    var content = new MailContent("Original", Html: all ? "<p>Original</p>" : null);
                    await (Task)open.Invoke(form, [reply, all, sent, original, content, false])!;
                    var editor = ((IEnumerable<MailForm>)Field(form, "replyEditors")).Last();
                    var bcc = (Control)Field(editor, "composeBcc");
                    Check(reply ? bcc.Text == original.BccAddresses && bcc.Visible && ((Control)Field(editor, "composeReplyTo")).Visible
                        : bcc.Text == "", "Sent replies visibly restore BCC recipients and forwards omit them");
                    Check(!((MailBodyEditor)Field(editor, "composeBody")).Text.Contains("hidden@example.test"),
                        "Sent BCC stays out of quoted headers");
                    var buttons = (List<Button>)Field(editor, "discardQuoteButtons");
                    Check(buttons.Count == 2 && buttons.All(button => button.Visible &&
                        button.Parent!.Controls[button.Parent.Controls.IndexOf(button) - 1].Text == "Save Draft"),
                        "Discard Quote follows Save Draft in both action rows");
                    if (all)
                    {
                        var theme = (ComboBox)Field(editor, "theme");
                        var saveButton = (Button)Field(editor, "saveDraft");
                        foreach (int index in new[] { 1, 2 })
                        {
                            theme.SelectedIndex = index;
                            var toolbar = (Control)Field(editor, "composeFormatting");
                            var links = toolbar.Controls.OfType<Button>().Where(b => b.Text is "Link" or "Unlink").ToArray();
                            var reset = toolbar.Controls.OfType<Button>().Single(b => b.Text == "Reset");
                            Check(links.Length == 2 && links.All(b => b.BackColor == reset.BackColor &&
                                b.ForeColor == reset.ForeColor && b.FlatStyle == FlatStyle.Flat &&
                                (!SystemInformation.HighContrast || b.BackColor == SystemColors.Control)),
                                $"Link and Unlink match the formatting toolbar in {theme.Text}");
                            using var dialog = new ComposeLinkDialog("Document", "https://example.org/");
                            Check(dialog.AcceptButton is Button apply && apply.Enabled &&
                                apply.BackColor == saveButton.BackColor && apply.ForeColor == saveButton.ForeColor,
                                $"Link dialog matches the {theme.Text} theme");
                            Check(buttons.All(button => button.BackColor == saveButton.BackColor &&
                                button.ForeColor == saveButton.ForeColor && button.FlatStyle == FlatStyle.Flat &&
                                (!SystemInformation.HighContrast || button.BackColor == SystemColors.Control)),
                                $"Discard Quote matches Save Draft in {theme.Text}");
                        }
                    }
                    var body = (MailBodyEditor)Field(editor, "composeBody");
                    body.Select(0, 0);
                    body.SelectedText = "Keep this";
                    if (all)
                    {
                        var toolbar = (Control)Field(editor, "composeFormatting");
                        body.Select(5, 4);
                        body.BeginInvoke(() =>
                        {
                            var dialog = Application.OpenForms.OfType<ComposeLinkDialog>().Single();
                            var address = dialog.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TextBox>().Single(box => box.AccessibleName == "Link address");
                            address.Text = "https://example.org/";
                            ((Button)dialog.AcceptButton!).PerformClick();
                        });
                        toolbar.Controls.OfType<Button>().Single(b => b.Text == "Link").PerformClick();
                        Check(body.GetVisibleText() == "Keep this" && body.Text.Contains("https://example.org/"),
                            "Link dialog applies the address to the selected text");
                        ClickLinkText(body, body.Text.LastIndexOf("this") + 1);
                        toolbar.Controls.OfType<Button>().Single(b => b.Text == "Unlink").PerformClick();
                        Check(body.Text == "Keep this", "Unlink button removes the destination and keeps the label");
                        body.SetPlainText("Go https://example.org/ now");
                        ClickLinkText(body, 12);
                        toolbar.Controls.OfType<Button>().Single(b => b.Text == "Unlink").PerformClick();
                        Check(body.GetVisibleText() == "Go https://example.org/ now" &&
                            !MailBodyEditor.GetMessageContent(body.Rtf!, body.GetVisibleText()).Html!.Contains("<a "),
                            "Unlink works after clicking an automatic link");
                        body.SetPlainText("Keep this");
                    }
                    body.Select(0, 4);
                    body.ToggleFormat(MailBodyEditor.Format.Bold);
                    buttons[reply ? 0 : 1].PerformClick();
                    body.Select(0, 4);
                    var session = Field(editor, "composeSession");
                    Check(body.Text == "Keep this" && body.HasFormat(MailBodyEditor.Format.Bold) &&
                        buttons.All(button => !button.Visible) && !((Control)Field(editor, "composeQuoteHost")).Visible &&
                        session.GetType().GetField("HtmlQuote", Instance)!.GetValue(session) is null &&
                        session.GetType().GetField("Response", Instance)!.GetValue(session) is not null,
                        "Discard Quote removes the original and preserves formatted text and response metadata");
                }
            }
            catch (Exception error) { failure = error; }
            finally { host.Close(); }
        };
        Application.Run(host);
        if (failure is not null) throw new InvalidOperationException("Reply window checks failed", failure);
    }
}
