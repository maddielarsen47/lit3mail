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
                        args.Append(desktopRestartArgument), ReleaseUpdate.InstallDirectory);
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
            if (args.Contains(InstalledAppsRegistration.UnregisterArgument, StringComparer.Ordinal))
            {
                if (ThemedPopup.Show("Remove Lit3Mail from Windows Installed apps?\n\nThe portable app files, saved mail and settings will be kept. You can delete the portable app folder separately.",
                    "Lit3Mail", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    try { InstalledAppsRegistration.Unregister(); }
                    catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                    {
                        ThemedPopup.Show($"Could not unregister Lit3Mail. {error.Message}", "Lit3Mail",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
                return;
            }
            try { InstalledAppsRegistration.RefreshIfRegistered(); }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not update Installed apps registration. {error.Message}");
            }
            MailForm form;
            string? mailto = args.FirstOrDefault(argument => argument.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
            // Updater control arguments are not paths to email messages.
            string? emlPath = args.FirstOrDefault(argument => !ReleaseUpdate.IsAdministratorUpdateArgument(argument) &&
                !argument.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
            try
            {
                // Forward activation before acquiring the database lease.
                string? activation = mailto ?? (emlPath is not null ? Path.GetFullPath(emlPath) : null);
                if (activation is not null && MailtoActivation.TryForwardAsync(activation).GetAwaiter().GetResult())
                    return;
                LocalDataReset.ApplyPending();
                form = new MailForm();
            }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or
                IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException or NotSupportedException or
                System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
            {
                ThemedPopup.Show($"Could not prepare local data or open the account database. {error.Message}",
                    "Lit3Mail", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (emlPath is not null)
                form.Shown += async (_, _) => await form.OpenEmlAsync(emlPath);
            if (mailto is not null)
                form.Shown += (_, _) => form.OpenMailto(mailto);
            _ = form.Handle;
            using var mailtoActivation = MailtoActivation.Start(value => form.PostIfHandleAvailable(async () =>
            {
                if (value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                    form.OpenMailto(value);
                else
                    await form.OpenEmlAsync(value);
            }));
            Application.Run(form);
        }
    }
}

