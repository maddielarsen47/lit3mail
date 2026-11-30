using System.Runtime.InteropServices;

namespace Lit3Mail;

internal static class AccessibilityShutdown
{
    [DllImport("UIAutomationCore.dll", ExactSpelling = true)]
    private static extern int UiaDisconnectAllProviders();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint InSendMessageEx(nint reserved);

    // Keep guards alive until the controls destroy their native windows.
    private static readonly List<ProviderGuard> Guards = [];

    internal static async Task DisconnectAsync()
    {
        // COM cannot disconnect providers inside a cross-thread SendMessage call.
        if (InSendMessageEx(0) != 0 || Guards.Count > 0)
            return;
        foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
            Guard(form);
        // UI Automation may call back into STA providers while disconnecting.
        // Keep the UI message loop running until those callbacks have finished.
        int result = await Task.Run(UiaDisconnectAllProviders);
        if (result < 0)
            Restore();
    }

    internal static void Restore()
    {
        foreach (var guard in Guards)
            guard.ReleaseHandle();
        Guards.Clear();
    }

    private static void Guard(Control control)
    {
        if (control.IsHandleCreated)
            Guards.Add(new ProviderGuard(control.Handle));
        foreach (Control child in control.Controls)
            Guard(child);
    }

    private sealed class ProviderGuard : NativeWindow
    {
        internal ProviderGuard(nint handle) => AssignHandle(handle);

        protected override void WndProc(ref Message message)
        {
            // A reentrant request must not recreate a provider being disconnected.
            if (message.Msg == 0x003D) // WM_GETOBJECT
            {
                message.Result = 0;
                return;
            }
            base.WndProc(ref message);
        }
    }
}
