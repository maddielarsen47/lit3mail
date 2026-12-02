using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Lit3Mail;

internal static class DesktopShell
{
    internal static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return TokenIsElevated(identity.AccessToken);
        }
    }

    // Ask the existing desktop Explorer to launch the process as the signed-in
    // desktop user, including when UAC used a different administrator account.
    // https://devblogs.microsoft.com/oldnewthing/20131118-00/?p=2643
    internal static void Start(string executable, IEnumerable<string> arguments, string directory, int show = 1)
    {
        nint window = GetShellWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out uint processId) == 0)
            throw new InvalidOperationException("The Windows desktop shell is unavailable.");
        using (var process = OpenProcess(0x1000, false, processId))
        {
            if (process.IsInvalid || !OpenProcessToken(process, 0x0008, out var token))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using (token)
                if (TokenIsElevated(token))
                    throw new InvalidOperationException("The Windows desktop shell is also running as administrator.");
        }

        var objects = new List<object>();
        try
        {
            dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!)!;
            objects.Add(windows);
            object location = 0; // CSIDL_DESKTOP
            object? root = null;
            int handle;
            dynamic desktop = windows.FindWindowSW(ref location, ref root, 8, out handle, 1);
            if (desktop is null)
                throw new InvalidOperationException("Could not locate the Windows desktop.");
            objects.Add(desktop);
            dynamic folder = desktop.Document;
            objects.Add(folder);
            dynamic shell = folder.Application;
            objects.Add(shell);
            shell.ShellExecute(executable, string.Join(" ", arguments.Select(QuoteArgument)), directory, "open", show);
        }
        finally
        {
            var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var instance in objects.AsEnumerable().Reverse())
                if (released.Add(instance) && Marshal.IsComObject(instance))
                    Marshal.FinalReleaseComObject(instance);
        }
    }

    internal static string QuoteArgument(string argument)
    {
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            result.Append(character);
            slashes = 0;
        }
        result.Append('\\', slashes * 2);
        return result.Append('"').ToString();
    }

    private static bool TokenIsElevated(SafeAccessTokenHandle token)
    {
        if (!GetTokenInformation(token, 20, out int elevated, sizeof(int), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return elevated != 0;
    }

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int information, int length, out int returnedLength);
}
