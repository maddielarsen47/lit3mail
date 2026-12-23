using System.Reflection;
using Lit3Mail;

internal static partial class Program
{
    private static void CheckComposeTools(string folder)
    {
        var languages = Task.Run(ComposeProofing.Languages).GetAwaiter().GetResult();
        Check(languages.Length > 0, "Windows spelling dictionaries can be enumerated");
        string language = languages.FirstOrDefault(tag => tag.Equals("en-AU", StringComparison.OrdinalIgnoreCase)) ??
            languages.First(tag => tag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        string text = "Hello mispellled world. They is ready. This is the the message. i agree.\nhttps://example.test/mispellled\n--- Original Message ---\nmispellled";
        var found = Task.Run(() => ComposeProofing.Check(text, language)).GetAwaiter().GetResult();
        var spelling = found.First(issue => issue.Spelling && issue.Text == "mispellled");
        Check(spelling.Suggestions.Length > 0 && text.Substring(spelling.Start, spelling.Length) == spelling.Text,
            "Windows spelling returns correction suggestions with editor-compatible offsets");
        Check(found.Any(issue => !issue.Spelling && issue.Text == "They is" && issue.Suggestions.Contains("They are")) &&
            found.Any(issue => issue.Description == "Repeated word" && issue.Text == "the the") &&
            found.Any(issue => issue.Description == "Capitalise I"), "Basic English grammar suggestions cover agreement, repetition and capital I");
        Check(found.Count(issue => issue.Text == "mispellled") == 1,
            "Proofing excludes URLs and plain-text original-message quotes");
        Check(ComposeProofing.Check("", language).Count == 0, "Empty messages need no corrections");
        string identifiers = "po_versoin _mispellled mispellled_ file_2_versoin i_am 商品_versoin";
        Check(ComposeProofing.MaskExcludedText(identifiers).Length == identifiers.Length &&
            string.IsNullOrWhiteSpace(ComposeProofing.MaskExcludedText(identifiers)) &&
            ComposeProofing.Check(identifiers, language).Count == 0,
            "Underscore identifiers are excluded from spelling and grammar without changing offsets");
        string identifierProse = "po_versoin, mispellled.";
        Check(ComposeProofing.Check(identifierProse, language).Any(issue => issue.Text == "mispellled" &&
            issue.Start == identifierProse.IndexOf("mispellled", StringComparison.Ordinal)),
            "Prose following an underscore identifier is still checked at the correct position");
        Directory.CreateDirectory(folder);
        string settingsPath = Path.Combine(folder, "proofing.json");
        var dictionary = new ProofingPreferences(settingsPath) { Language = language };
        dictionary.AddWord("mispellled");
        var reopened = new ProofingPreferences(settingsPath);
        Check(reopened.Language == language && reopened.AcceptedWords().Contains("MISPELLLED") &&
            !ComposeProofing.Check("mispellled", language, personalDictionary: reopened).Any(issue => issue.Spelling),
            "Personal words and selected language persist on disk and apply to fresh spelling checkers");
        Task.WhenAll(Task.Run(() => dictionary.AddWord("FreshTrack")),
            Task.Run(() => reopened.AddWord("Lit3Mail"))).GetAwaiter().GetResult();
        Check(new ProofingPreferences(settingsPath).AcceptedWords().IsSupersetOf(["FreshTrack", "Lit3Mail", "mispellled"]),
            "Separate compose windows preserve each other's dictionary additions");
        var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "--proofing-dictionary-probe", settingsPath, "mispellled", language }) start.ArgumentList.Add(argument);
        using (var child = System.Diagnostics.Process.Start(start)!)
        {
            if (!child.WaitForExit(15_000)) { child.Kill(entireProcessTree: true); throw new Exception("Dictionary restart probe timed out"); }
            Check(child.ExitCode == 0, "Added words remain accepted after a real process restart");
        }
        using (var probe = new MailBodyEditor())
        {
            probe.InsertHtmlOrText("<p>Hello <a href=\"mailto:mispellled@example.test\">Contact mispellled</a> and mispellled.</p>");
            string raw = probe.Text;
            string rtf = probe.Rtf!;
            probe.Select(0, 0);
            var linkIssues = ComposeProofing.Check(raw, language);
            Check(linkIssues.Count(issue => issue.Text == "mispellled") == 2 &&
                !linkIssues.Any(issue => issue.Text.Contains("mailto", StringComparison.OrdinalIgnoreCase) ||
                    issue.Start >= raw.IndexOf("HYPERLINK", StringComparison.Ordinal) &&
                    issue.Start < raw.IndexOf("Contact", StringComparison.Ordinal)),
                "Proofing skips hidden HTML hyperlink instructions but checks visible link labels and following text");
            Check(probe.Rtf == rtf && probe.SelectionStart == 0,
                "Excluding link metadata leaves the original message and caret unchanged");
            var last = linkIssues.Last(issue => issue.Text == "mispellled");
            probe.Select(last.Start, last.Length);
            Check(probe.SelectedText == "mispellled", "Correction positions stay accurate after hidden link fields");
            probe.SelectedText = "correct";
            Check(probe.GetVisibleText().EndsWith("and correct.") && probe.Text.Contains("mailto:mispellled@example.test"),
                "Corrections update visible words without changing hidden link targets");
        }

        Directory.CreateDirectory(folder);
        using var store = new LocalDatabase(Path.Combine(folder, "drafts.db"));
        using var form = new MailForm(store);
        var accounts = (System.Collections.IList)typeof(MailForm).GetField("accounts", Instance)!.GetValue(form)!;
        var account = accounts[0]!;
        account.GetType().GetProperty("Email")!.SetValue(account, "me@example.test");
        using var host = new Form { Opacity = 0, ShowInTaskbar = false };
        Exception? failure = null;
        host.Shown += async (_, _) =>
        {
            try
            {
                typeof(MailForm).GetMethod("OpenNewCompose", Instance)!.Invoke(form, [account]);
                var controller = ((IEnumerable<MailForm>)typeof(MailForm).GetField("replyEditors", Instance)!.GetValue(form)!).Single();
                var editor = (MailBodyEditor)typeof(MailForm).GetField("composeBody", Instance)!.GetValue(controller)!;
                var toolbar = (Control)typeof(MailForm).GetField("composeFormatting", Instance)!.GetValue(controller)!;
                var parent = editor.Parent;
                var toolbarParent = (TableLayoutPanel)toolbar.Parent!;
                var cell = toolbarParent.GetCellPosition(toolbar);
                editor.SetPlainText("Keep this bold message");
                editor.Select(0, 4);
                editor.ToggleFormat(MailBodyEditor.Format.Bold);
                editor.Select(editor.TextLength, 0);
                IntPtr handle = editor.Handle;
                typeof(MailForm).GetMethod("ExpandComposeEditor", Instance)!.Invoke(controller, null);
                var window = (Form?)typeof(MailForm).GetField("expandedComposeEditor", Instance)!.GetValue(controller);
                bool expanded = ReferenceEquals(editor.FindForm(), window) && window?.WindowState == FormWindowState.Maximized;
                var expandButton = (Button)typeof(MailForm).GetField("expandComposeButton", Instance)!.GetValue(controller)!;
                var back = toolbar.Controls.OfType<Button>().Single(button => button.Text.StartsWith("Return to message"));
                Check(expandButton.Text == "Collapse" && back.FlatStyle == expandButton.FlatStyle &&
                    back.BackColor == expandButton.BackColor && back.ForeColor == expandButton.ForeColor &&
                    back.Height == expandButton.Height && back.FlatAppearance.BorderColor == expandButton.FlatAppearance.BorderColor,
                    "Expanded mode shows Collapse and the return button matches the toolbar style");
                editor.SelectedText = " edited";
                expandButton.PerformClick();
                Check(expandButton.Text == "Expand", "Collapse toggles back to Expand");
                Check(expanded && ReferenceEquals(editor.Parent, parent) && ReferenceEquals(toolbar.Parent, toolbarParent) &&
                    toolbarParent.GetCellPosition(toolbar) == cell && editor.Text.EndsWith(" edited") && editor.Handle == handle,
                    "Full-screen editing uses the live editor and restores its original layout and edits");
                editor.Select(0, 4);
                Check(editor.HasFormat(MailBodyEditor.Format.Bold), "Formatting survives full-screen editing");
                editor.Undo();
                Check(editor.Text == "Keep this bold message", "Undo history survives full-screen editing");
                editor.SetPlainText("They is ready.");
                editor.Select(8, 5);
                editor.ToggleFormat(MailBodyEditor.Format.Bold);
                using var proofing = new ComposeProofingDialog(editor);
                using var timer = new System.Windows.Forms.Timer { Interval = 50 };
                int ticks = 0;
                bool replaced = false;
                timer.Tick += (_, _) =>
                {
                    try
                    {
                        if (++ticks > 600) throw new Exception("Proofing dialog did not finish checking in time");
                        var list = (ListBox)typeof(ComposeProofingDialog).GetField("issues", Instance)!.GetValue(proofing)!;
                        var button = (Button)typeof(ComposeProofingDialog).GetField("change", Instance)!.GetValue(proofing)!;
                        bool checking = (bool)typeof(ComposeProofingDialog).GetField("busy", Instance)!.GetValue(proofing)!;
                        var languageControl = (ComboBox)typeof(ComposeProofingDialog).GetField("language", Instance)!.GetValue(proofing)!;
                        if (checking)
                            Check(languageControl.Enabled && list.Enabled, "Proofing controls keep their themed appearance while checks are running");
                        if (replaced)
                        {
                            if (editor.Text == "They are ready." && !checking) proofing.Close();
                            return;
                        }
                        if (checking) return;
                        var proofLayout = proofing.Controls.OfType<TableLayoutPanel>().Single();
                        var suggestions = (ComboBox)typeof(ComposeProofingDialog).GetField("replacement", Instance)!.GetValue(proofing)!;
                        var languagePicker = (ComboBox)typeof(ComposeProofingDialog).GetField("language", Instance)!.GetValue(proofing)!;
                        Check(languagePicker.FlatStyle == FlatStyle.Flat && suggestions.FlatStyle == FlatStyle.Flat &&
                            languagePicker.BackColor == button.BackColor && suggestions.BackColor == button.BackColor &&
                            suggestions.DropDownStyle == ComboBoxStyle.DropDown,
                            "Proofing dropdowns use app chrome and flat styling while allowing typed corrections");
                        Check(proofing.Icon is not null && proofing.ShowIcon && button.FlatStyle == FlatStyle.Flat &&
                            proofing.BackColor == toolbarParent.BackColor,
                            "Proofing window uses the app icon, theme and flat button styling");
                        Check(proofLayout.GetControlFromPosition(0, 3)?.Text == "Errors and grammar suggestions" &&
                            proofLayout.GetControlFromPosition(0, 5)?.Text == "Suggestions / replacement" &&
                            list.Bottom + 8 <= proofLayout.GetControlFromPosition(0, 5)!.Top &&
                            suggestions.Bottom < proofLayout.GetControlFromPosition(0, 8)!.Top,
                            "Proofing lists have visible labels and separated controls");
                        int index = list.Items.Cast<ProofingIssue>().ToList().FindIndex(issue => issue.Text == "They is");
                        if (index < 0) return;
                        list.SelectedIndex = index;
                        replaced = true;
                        button.PerformClick();
                    }
                    catch (Exception error) { failure = error; proofing.Close(); }
                };
                timer.Start();
                proofing.ShowDialog(editor.FindForm());
                timer.Stop();
                if (failure is not null) throw failure;
                Check(replaced && editor.Text == "They are ready.", "Proofing dialog applies the chosen correction to the live draft");
                editor.Select(9, 5);
                Check(editor.HasFormat(MailBodyEditor.Format.Bold), "Corrections preserve formatting outside the replaced text");
                var checkButton = toolbar.Controls.OfType<Button>().Single(button => button.Text.StartsWith("Check"));
                async Task WaitFor(Func<bool> ready)
                {
                    for (int i = 0; i < 200 && !ready(); i++) await Task.Delay(50);
                    Check(ready(), "Live proofing completes after the typing pause");
                }
                editor.SetPlainText("Hello mispellled world.");
                editor.Select(6, 0);
                string rtf = editor.Rtf!;
                await WaitFor(() => checkButton.Text == "Check !");
                Check(checkButton.ForeColor == Color.Firebrick || checkButton.ForeColor == Color.Salmon,
                    "Check button turns red when live spelling finds a mistake");
                Check(editor.Rtf == rtf && editor.SelectionStart == 6 && editor.SelectionLength == 0,
                    "Live checking leaves message formatting and the caret untouched");
                using (var review = new ComposeProofingDialog(editor))
                {
                    var ignore = (Button)typeof(ComposeProofingDialog).GetField("ignore", Instance)!.GetValue(review)!;
                    var issues = (ListBox)typeof(ComposeProofingDialog).GetField("issues", Instance)!.GetValue(review)!;
                    review.Show(editor.FindForm());
                    await WaitFor(() => ignore.Enabled && issues.SelectedItem is ProofingIssue { Text: "mispellled" });
                    ignore.PerformClick();
                    Check(issues.Items.Count == 0 && !editor.ShouldReport(spelling), "Ignore removes the selected spelling issue");
                    review.Close();
                }
                editor.SetPlainText("Hello again mispellled world.");
                await WaitFor(() => checkButton.AccessibleDescription?.StartsWith("No spelling") == true);
                using (var review = new ComposeProofingDialog(editor))
                {
                    var status = (Label)typeof(ComposeProofingDialog).GetField("status", Instance)!.GetValue(review)!;
                    review.Show(editor.FindForm());
                    await WaitFor(() => status.Text.StartsWith("No spelling"));
                    review.Close();
                }
                using var otherEditor = new MailBodyEditor();
                Check(!editor.ShouldReport(spelling) && otherEditor.ShouldReport(spelling),
                    "Ignore survives edits and reopening proofing only in the current message");
                editor.SetPlainText("Hello mispellled world. They is ready.");
                await WaitFor(() => checkButton.Text == "Check !");
                editor.SetPlainText("Hello world.");
                await WaitFor(() => checkButton.AccessibleDescription?.StartsWith("No spelling") == true);
                Check(checkButton.Text == "Check" && checkButton.ForeColor != Color.Firebrick && checkButton.ForeColor != Color.Salmon,
                    "Correcting the text clears the live warning");
                typeof(MailForm).GetMethod("DisposeComposeWindow", Instance)!.Invoke(controller, null);
                Check(editor.ShouldReport(spelling), "Closing the compose window clears ignored words");
            }
            catch (Exception error) { failure = error; }
            finally { host.Close(); }
        };
        Application.Run(host);
        if (failure is not null) throw new InvalidOperationException("Compose tools checks failed", failure);
    }
}
