using System.Globalization;
using System.Runtime.InteropServices;

namespace Lit3Mail;

internal sealed class ComposeProofingIndicator : IDisposable
{
    private static readonly Lazy<Task<string[]>> dictionaries = new(() => Task.Run(ComposeProofing.Languages));
    private readonly MailBodyEditor editor;
    private readonly Button button;
    private readonly ToolTip hints;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 900 };
    private readonly string culture = CultureInfo.CurrentCulture.Name;
    private Color normalColor;
    private bool busy, disposed, settingColor, flagged;
    private int version;

    internal ComposeProofingIndicator(MailBodyEditor editor, Button button, ToolTip hints)
    {
        this.editor = editor;
        this.button = button;
        this.hints = hints;
        normalColor = button.ForeColor;
        timer.Tick += Tick;
        editor.TextChanged += Schedule;
        editor.ProofingCompleted += Schedule;
        editor.Disposed += Disposed;
        button.Disposed += Disposed;
        button.ForeColorChanged += ColorChanged;
        Schedule(null, EventArgs.Empty);
    }

    private void Schedule(object? sender, EventArgs args)
    {
        if (disposed) return;
        ++version;
        timer.Stop();
        Update(false, "Spelling and grammar (F7) — checking after you pause typing");
        if (string.IsNullOrWhiteSpace(editor.Text)) Update(false, "Spelling and grammar (F7)");
        else timer.Start();
    }

    private async void Tick(object? sender, EventArgs args)
    {
        timer.Stop();
        if (busy || disposed) return;
        busy = true;
        int request = version;
        string text = editor.Text;
        string? preference = ComposeProofing.PreferredLanguage;
        try
        {
            string[] languages = await dictionaries.Value;
            if (disposed) return;
            string? language = languages.FirstOrDefault(tag => tag.Equals(preference ?? culture, StringComparison.OrdinalIgnoreCase)) ??
                languages.FirstOrDefault(tag => tag.Equals("en-AU", StringComparison.OrdinalIgnoreCase)) ?? languages.FirstOrDefault();
            if (language is null)
            {
                if (request == version) Update(false, "Spelling unavailable: install a Windows language dictionary. F7 opens proofing.");
                return;
            }
            var found = await Task.Run(() => ComposeProofing.Check(text, language, includeSuggestions: false));
            if (disposed || request != version) return;
            int count = found.Count(editor.ShouldReport);
            Update(count > 0, count > 0 ? $"{count} spelling or basic grammar suggestions — click Check or press F7" :
                "No spelling or basic grammar suggestions (F7)");
        }
        catch (Exception error) when (error is COMException or TypeLoadException or UnauthorizedAccessException)
        {
            if (!disposed && request == version) Update(false, "Live spelling check unavailable. Press F7 to review language dictionaries.");
        }
        finally
        {
            busy = false;
            if (!disposed && request != version && !string.IsNullOrWhiteSpace(editor.Text)) timer.Start();
        }
    }

    private void Update(bool alert, string description)
    {
        if (disposed) return;
        flagged = alert;
        button.Text = alert ? "Check !" : "Check";
        button.AccessibleName = alert ? "Spelling and grammar: suggestions found (F7)" : "Spelling and grammar (F7)";
        button.AccessibleDescription = description;
        hints.SetToolTip(button, description);
        SetColor();
    }

    private void SetColor()
    {
        settingColor = true;
        try { button.ForeColor = flagged ? (button.BackColor.GetBrightness() < .4f ? Color.Salmon : Color.Firebrick) : normalColor; }
        finally { settingColor = false; }
    }

    private void ColorChanged(object? sender, EventArgs args)
    {
        if (settingColor || disposed) return;
        normalColor = button.ForeColor;
        SetColor();
    }

    private void Disposed(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        timer.Dispose();
        editor.TextChanged -= Schedule;
        editor.ProofingCompleted -= Schedule;
        editor.Disposed -= Disposed;
        button.Disposed -= Disposed;
        button.ForeColorChanged -= ColorChanged;
    }
}
