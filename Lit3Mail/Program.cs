namespace Lit3Mail
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            const string desktopRestartArgument = "--restarted-by-desktop";
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            // Older updaters restarted the entire mail app with their elevated
            // token. Drop back to the desktop user before touching account data.
            try
            {
                if (DesktopShell.IsElevated)
                {
                    if (args.Contains(desktopRestartArgument))
                        throw new InvalidOperationException("Windows is configured to run this installation as administrator. Turn off 'Run this program as an administrator' in its compatibility settings.");
                    DesktopShell.Start(Environment.ProcessPath ?? throw new InvalidOperationException("Could not locate Lit3Mail.exe."),
                        args.Append(desktopRestartArgument), AppContext.BaseDirectory);
                    return;
                }
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or
                System.Runtime.InteropServices.COMException or InvalidOperationException or
                Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                ThemedPopup.Show($"Could not start Lit3Mail without administrator permissions. Open Lit3Mail normally from your Windows desktop.\n\n{error.Message}",
                    "Lit3Mail", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            args = args.Where(argument => argument != desktopRestartArgument).ToArray();
            MailForm form;
            try
            {
                LocalDataReset.ApplyPending();
                form = new MailForm();
            }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or
                IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or
                System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
            {
                ThemedPopup.Show($"Could not prepare local data or open the account database. {error.Message}",
                    "Lit3Mail", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // Updater control arguments are not paths to email messages. Accept the
            // legacy flag too, since an older installation can launch this version.
            string? emlPath = args.FirstOrDefault(argument => !ReleaseUpdate.IsAdministratorUpdateArgument(argument));
            if (emlPath is not null)
                form.Shown += async (_, _) => await form.OpenEmlAsync(emlPath);
            Application.Run(form);
        }
    }
}

