using System.Runtime.CompilerServices;

namespace Lit3Mail;

internal static class WindowChromeTheme
{
    private static readonly ConditionalWeakTable<Form, WindowTheme> Windows = new();

    internal static void Apply(Form form, bool dark)
    {
        if (!form.IsDisposed)
        {
            Windows.GetValue(form, static window => new WindowTheme(window)).Apply(dark);
            ThemedPopup.RefreshColors(form);
        }
    }

    private sealed class WindowTheme
    {
        private readonly Form window;
        private bool dark;

        internal WindowTheme(Form window)
        {
            this.window = window;
            window.HandleCreated += (_, _) => Apply(dark);
        }

        internal void Apply(bool value)
        {
            dark = value;
            MailForm.ApplyWindowTitleBar(window, dark);
            ScrollbarTheme.Apply(window, dark);
        }
    }
}
