using Lit3Mail;

internal static partial class Program
{
    private static void CheckPreviewRecovery(string root)
    {
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(root, "browser-profile"));
        Exception? failure = null;
        using var store = new LocalDatabase(Path.Combine(root, "preview.db"));
        using var form = new MailForm(store) { Opacity = 0, ShowInTaskbar = false };
        form.Shown += async (_, _) =>
        {
            try
            {
                object? Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(form);
                void Set(string name, object value) => typeof(MailForm).GetField(name, Instance)!.SetValue(form, value);
                var content = new MailContent("Text fallback [cid:example]", Html: "<p>Recovered preview</p>");
                Set("previewContent", content);
                Set("openedEml", new MailSummary(Guid.NewGuid(), "Inbox", false, false, true,
                    "Recovery", "", DateTime.Now, "sender@example.test", "reader@example.test", "", ""));
                var host = (Control)Field("preview")!;
                for (Control? parent = host; parent is not null; parent = parent.Parent) parent.Show();
                ((Control)Field("settingsPage")!).Hide();
                var indicator = (SignatureIndicator)Field("previewSignature")!;
                var signed = ((MailSummary)Field("openedEml")!) with { SmimeSigned = true };
                indicator.BeginLoading(signed, null);
                Check(indicator.Visible && indicator.Text.Contains("Loading signed"), "Signed status appears before the body loads");
                var checking = indicator.CheckAsync(signed, content, null, null, default, _ => Task.CompletedTask);
                Check(indicator.Visible && (indicator.Text.Contains("Checking") || checking.IsCompleted),
                    "Signature check shows progress in the preview header");
                await checking;
                Check(indicator.Visible && indicator.Enabled && indicator.Text.Contains("unverified"),
                    "Offline signed preview offers signature details without claiming trust");
                typeof(SignatureIndicator).GetField("result", Instance)!.SetValue(indicator,
                    new SignatureResult(SignatureState.TrustUnconfirmed, "Test certificate"));
                typeof(SignatureIndicator).GetMethod("UpdateAppearance", Instance)!.Invoke(indicator, null);
                Check(indicator.Text.Contains("Signature valid — certificate trust unconfirmed"),
                    "A valid signature with unresolved trust has a distinct preview label");
                var pendingCheck = indicator.CheckAsync(signed, content, null, null, default, _ => Task.CompletedTask);
                await indicator.CheckAsync(signed with { SmimeSigned = false }, content, null, null, default, _ => Task.CompletedTask);
                await pendingCheck;
                Check(!indicator.Visible && indicator.MessageId is null, "Changing selection clears stale signature results");
                int attempts = 0;
                ControlEventHandler fail = (_, args) =>
                {
                    if (args.Control is HtmlMailPreview preview)
                    {
                        attempts++;
                        typeof(HtmlMailPreview).GetField("initialization", Instance)!.SetValue(preview,
                            Task.FromException(new IOException("Simulated renderer failure")));
                    }
                };
                host.ControlAdded += fail;
                var render = (Task)typeof(MailForm).GetMethod("DisplayHtmlBodyAsync", Instance)!.Invoke(form,
                    [content, (int)Field("previewRequest")!, false, false])!;
                await render;
                var retry = (Button)Field("retryPreview")!;
                Check(attempts == 2 && retry.Visible && retry.Enabled,
                    $"Preview failure recreates the browser once, then offers a manual retry (attempts={attempts}, visible={retry.Visible}, enabled={retry.Enabled})");
                Check(((RichTextBox)Field("previewBody")!).Text.Contains("[Image unavailable in text preview]"),
                    "Failed HTML preview retains the friendly text fallback");
                var source = new SlowCountsMailbox { AttachmentData = new() };
                await (Task)typeof(MailForm).GetMethod("LoadPreviewAttachmentsAsync", Instance)!.Invoke(form,
                    [source, Guid.NewGuid(), Field("previewRequest"), null])!;
                var retryFiles = (Button)Field("retryPreviewAttachments")!;
                Check(retryFiles.Visible && retryFiles.Enabled, "Main preview offers retry after attachment lookup fails");
                source.AttachmentData.SetResult(WinmailSample("report.txt"));
                MailAttachmentInfo[] files = [new("2", "file.dat", "application/ms-tnef")];
                await (Task)typeof(MailForm).GetMethod("LoadPreviewAttachmentsAsync", Instance)!.Invoke(form,
                    [source, Guid.NewGuid(), Field("previewRequest"), files])!;
                Check(((ComboBox)Field("previewAttachmentPicker")!).SelectedItem is MailAttachmentInfo
                    { FileName: "report.txt", ExtractedBytes: [42, 43] }, "Preview offers the unpacked file");
                var details = (Control)Field("previewDetails")!;
                Check(details.Text.Contains("Has attachments"), "Preview header shows a genuine attachment");
                Check(!retryFiles.Visible, "Successful attachment load removes the retry button");
                source.AttachmentData = new();
                source.AttachmentData.SetResult(WinmailSample("image.png", outlook: true));
                await (Task)typeof(MailForm).GetMethod("LoadPreviewAttachmentsAsync", Instance)!.Invoke(form,
                    [source, Guid.NewGuid(), Field("previewRequest"), files])!;
                Check(!details.Text.Contains("Has attachments") &&
                    !((Control)Field("previewAttachmentPanel")!).Visible &&
                    ((ComboBox)Field("previewAttachmentPicker")!).Items.Count == 0 &&
                    ((MailContent)Field("previewContent")!).AttachmentList is { Count: 0 },
                    "Outlook body and signature leave no preview indicator, toolbar or reply attachments");
                host.ControlAdded -= fail;
                retry.PerformClick();
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline && Field("htmlPreview") is HtmlMailPreview { IsShowingDocument: false })
                    await Task.Delay(50);
                Check(Field("htmlPreview") is HtmlMailPreview { IsShowingDocument: true } && !retry.Visible,
                    "Manual retry recovers the HTML preview and hides the retry control");
            }
            catch (Exception error) { failure = error; }
            finally
            {
                if (typeof(MailForm).GetField("htmlPreview", Instance)!.GetValue(form) is HtmlMailPreview preview &&
                    preview.CoreWebView2?.Environment is { } environment)
                {
                    var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    environment.BrowserProcessExited += (_, _) => exited.TrySetResult(true);
                    preview.Dispose();
                    try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (Exception error) { failure ??= error; }
                }
                form.Close();
            }
        };
        Application.Run(form);
        if (failure is not null) throw new Exception("Preview recovery checks failed", failure);
    }
}
