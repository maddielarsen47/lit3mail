namespace Lit3Mail;

public partial class MailForm
{
    private readonly MailForm? composeOwner;
    private readonly List<MailForm> replyEditors = [];
    private bool closingReplyEditors;

    private MailForm CreateReplyEditor()
    {
        var editor = new MailForm(database!, this)
        {
            Size = Size, MinimumSize = MinimumSize, WindowState = WindowState
        };
        replyEditors.Add(editor);
        // Keep controllers alive until their saves, sends and flag updates finish.
        var cleanup = new System.Windows.Forms.Timer(editor.components!) { Interval = 1_000 };
        cleanup.Tick += (_, _) =>
        {
            if (editor.composeWindow is not null || editor.HasPendingShutdownWork || editor.HasUnsavedDrafts() ||
                editor.composeSession.LoadingDraft || editor.closingComposeDraft)
                return;
            replyEditors.Remove(editor);
            editor.Dispose();
        };
        cleanup.Start();
        return editor;
    }

    private async Task CloseReplyEditorsBeforeExitAsync()
    {
        if (closingReplyEditors)
            return;
        closingReplyEditors = true;
        try
        {
            foreach (var editor in replyEditors.ToArray())
            {
                if (editor.composeWindow is not { Visible: true })
                    continue;
                await editor.LeaveComposeAsync();
                if (editor.composeWindow is { Visible: true })
                    return;
            }
            this.PostIfHandleAvailable(Close);
        }
        finally { closingReplyEditors = false; }
    }
}
