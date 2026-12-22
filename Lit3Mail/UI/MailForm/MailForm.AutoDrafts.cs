namespace Lit3Mail;

public partial class MailForm
{
    private readonly Label composeAutoSaveStatus = new()
    {
        AutoSize = true, Margin = new Padding(0, 8, 0, 0), AccessibleName = "Automatic draft save status"
    };
    private Task<bool>? composeAutoSaveTask;
    private bool closingComposeDraft;
    private bool savingDraftBeforeExit;

    private void InitializeAutomaticDraftSaving()
    {
        var timer = new System.Windows.Forms.Timer(components!) { Interval = 30_000 };
        timer.Tick += async (_, _) =>
        {
            if (composeAutoSaveTask is null && !backgroundShutdown && !savingDraftBeforeExit && !closingComposeDraft)
                await AutoSaveComposeAsync();
        };
        timer.Start();
    }

    private async Task<bool> AutoSaveComposeAsync()
    {
        if (composeAutoSaveTask is { } pending)
            await pending;
        if (database is null || IsDisposed || Disposing || composeSession.OperationPending ||
            composeSession.LoadingDraft || choosingComposeFiles || loadingComposeFiles || !composePage.Enabled ||
            composeWindow is not { Visible: true } || composeSession.Baseline is not { } baseline)
            return false;
        var snapshot = CaptureDraft();
        if (SameDraft(snapshot, baseline))
            return true;
        var session = composeSession;
        var save = SaveAutomaticDraftSnapshotAsync(snapshot, session);
        composeAutoSaveTask = session.AutomaticSave = save;
        try { return await save; }
        finally
        {
            if (ReferenceEquals(composeAutoSaveTask, save))
                composeAutoSaveTask = null;
            if (ReferenceEquals(session.AutomaticSave, save))
                session.AutomaticSave = null;
        }
    }

    private async Task<bool> SaveAutomaticDraftSnapshotAsync(ComposeDraft snapshot, ComposeSession session)
    {
        var savedSnapshot = DraftForSave(snapshot);
        if (snapshot.HtmlQuote is { } quote)
        {
            var source = session.QuoteImageSource;
            bool showImages = session.ShowQuoteImages || automaticRemoteContent.Checked;
            var savedQuote = await Task.Run(() => BuildComposeQuote(quote, source, showImages));
            savedSnapshot = savedSnapshot with { HtmlQuote = savedQuote };
        }
        bool saved = await SaveDraftLocallyAsync(savedSnapshot, session, automatic: true);
        if (saved)
            session.Baseline = snapshot;
        if (!IsDisposed && ReferenceEquals(composeSession, session) && composeWindow is { Visible: true })
            composeAutoSaveStatus.Text = saved
                ? $"Last automatic save on this computer: {DateTime.Now:t}"
                : "Automatic save failed. Your changes are still in the editor; please try Save Draft.";
        return saved;
    }

    private async Task SaveComposeBeforeExitAsync()
    {
        if (savingDraftBeforeExit)
            return;
        savingDraftBeforeExit = true;
        try
        {
            await LeaveComposeAsync();
            if (IsDisposed || Disposing || composeWindow is { Visible: true } || composeSession.OperationPending)
                return;
            this.PostIfHandleAvailable(Close);
        }
        finally { savingDraftBeforeExit = false; }
    }
}
