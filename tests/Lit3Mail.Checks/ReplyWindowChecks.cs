using System.Reflection;
using Lit3Mail;

internal static partial class Program
{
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
                    await (Task)open.Invoke(form, [reply, all, sent, original, new MailContent("Original"), false])!;
                    var editor = ((IEnumerable<MailForm>)Field(form, "replyEditors")).Last();
                    var bcc = (Control)Field(editor, "composeBcc");
                    Check(reply ? bcc.Text == original.BccAddresses && bcc.Visible && ((Control)Field(editor, "composeReplyTo")).Visible
                        : bcc.Text == "", "Sent replies visibly restore BCC recipients and forwards omit them");
                    Check(!((MailBodyEditor)Field(editor, "composeBody")).Text.Contains("hidden@example.test"),
                        "Sent BCC stays out of quoted headers");
                }
            }
            catch (Exception error) { failure = error; }
            finally { host.Close(); }
        };
        Application.Run(host);
        if (failure is not null) throw new InvalidOperationException("Reply window checks failed", failure);
    }
}
