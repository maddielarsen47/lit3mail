using Lit3Mail;

internal static partial class Program
{
    private static void CheckPreviewRecovery()
    {
        Exception? failure = null;
        using var form = new MailForm { Opacity = 0, ShowInTaskbar = false };
        form.Shown += async (_, _) =>
        {
            try
            {
                object? Field(string name) => typeof(MailForm).GetField(name, Instance)!.GetValue(form);
                void Set(string name, object value) => typeof(MailForm).GetField(name, Instance)!.SetValue(form, value);
                var content = new MailContent("Text fallback [cid:example]", Html: "<p>Recovered preview</p>");
                Set("previewContent", content);
                Set("openedEml", new MailSummary(Guid.NewGuid(), "Inbox", false, false, false,
                    "Recovery", "", DateTime.Now, "sender@example.test", "reader@example.test", "", ""));
                var host = (Control)Field("preview")!;
                for (Control? parent = host; parent is not null; parent = parent.Parent) parent.Show();
                ((Control)Field("settingsPage")!).Hide();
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
                host.ControlAdded -= fail;
                retry.PerformClick();
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline && Field("htmlPreview") is HtmlMailPreview { IsShowingDocument: false })
                    await Task.Delay(50);
                Check(Field("htmlPreview") is HtmlMailPreview { IsShowingDocument: true } && !retry.Visible,
                    "Manual retry recovers the HTML preview and hides the retry control");
            }
            catch (Exception error) { failure = error; }
            finally { form.Close(); }
        };
        Application.Run(form);
        if (failure is not null) throw new Exception("Preview recovery checks failed", failure);
    }
}
