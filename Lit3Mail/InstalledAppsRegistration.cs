using Microsoft.Win32;

namespace Lit3Mail;

internal static class InstalledAppsRegistration
{
    internal const string UnregisterArgument = "--unregister-installed-app";
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Lit3Mail";

    public static bool IsRegistered
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key is not null;
        }
    }

    public static void Register()
    {
        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not locate Lit3Mail.exe.");
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        WriteRegistration(key, executable, ReleaseUpdate.InstalledVersion);
        RegisterMailto(Registry.CurrentUser, executable);
        NotifyAssociationsChanged();
    }

    public static void Unregister()
    {
        UnregisterMailto(Registry.CurrentUser);
        Registry.CurrentUser.DeleteSubKey(KeyPath, throwOnMissingSubKey: false);
        NotifyAssociationsChanged();
    }

    internal static void RegisterMailto(RegistryKey root, string executable)
    {
        using var client = root.CreateSubKey(@"Software\Clients\Mail\Lit3Mail");
        client.SetValue("", "Lit3Mail");
        using var capabilities = client.CreateSubKey("Capabilities");
        capabilities.SetValue("ApplicationName", "Lit3Mail");
        capabilities.SetValue("ApplicationDescription", "Portable email app for reading and composing mail.");
        capabilities.SetValue("ApplicationIcon", $"\"{executable}\",0");
        using var associations = capabilities.CreateSubKey("URLAssociations");
        associations.SetValue("mailto", "Lit3Mail.Url.mailto");
        using var applications = root.CreateSubKey(@"Software\RegisteredApplications");
        applications.SetValue("Lit3Mail", @"Software\Clients\Mail\Lit3Mail\Capabilities");
        using var protocol = root.CreateSubKey(@"Software\Classes\Lit3Mail.Url.mailto");
        protocol.SetValue("", "Lit3Mail email link");
        protocol.SetValue("URL Protocol", "");
        using var icon = protocol.CreateSubKey("DefaultIcon");
        icon.SetValue("", $"\"{executable}\",0");
        using var command = protocol.CreateSubKey(@"shell\open\command");
        command.SetValue("", $"\"{executable}\" \"%1\"");
    }

    internal static void UnregisterMailto(RegistryKey root)
    {
        using var applications = root.OpenSubKey(@"Software\RegisteredApplications", writable: true);
        applications?.DeleteValue("Lit3Mail", throwOnMissingValue: false);
        root.DeleteSubKeyTree(@"Software\Clients\Mail\Lit3Mail", throwOnMissingSubKey: false);
        root.DeleteSubKeyTree(@"Software\Classes\Lit3Mail.Url.mailto", throwOnMissingSubKey: false);
    }

    private static void NotifyAssociationsChanged() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    public static void RefreshIfRegistered()
    {
        if (IsRegistered)
            Register();
    }

    internal static void WriteRegistration(RegistryKey key, string executable, Version version)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.Contains('"'))
            throw new ArgumentException("The app path must be an absolute executable path.", nameof(executable));
        key.SetValue("DisplayName", "Lit3Mail");
        key.SetValue("DisplayVersion", version.ToString(3));
        key.SetValue("Publisher", "Maddie Larsen");
        key.SetValue("InstallLocation", Path.GetDirectoryName(executable)!);
        key.SetValue("DisplayIcon", $"\"{executable}\",0");
        key.SetValue("UninstallString", $"\"{executable}\" {UnregisterArgument}");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }
}
