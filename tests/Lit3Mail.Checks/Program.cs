using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lit3Mail;
using Microsoft.Data.Sqlite;

internal static class Program
{
    private static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [STAThread]
    private static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("LIT3MAIL_CHECK_RESTART_PROBE") is { Length: > 0 } restartProbe)
        {
            File.WriteAllText(restartProbe, JsonSerializer.Serialize(new { Elevated = DesktopShell.IsElevated }));
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--shell-probe")
        {
            File.WriteAllText(args[1], JsonSerializer.Serialize(new { Elevated = DesktopShell.IsElevated, Arguments = args.Skip(2).ToArray() }));
            return 0;
        }
        if (args is ["--lease-probe", var path])
        {
            using var database = new LocalDatabase(path);
            try { database.EnsureLease(); return 0; }
            catch (IOException) { return 10; }
        }

        string root = Directory.CreateTempSubdirectory("Lit3Mail-checks-").FullName;
        try
        {
            if (args is ["--preview-check"])
            {
                CheckHtmlRendering(root);
                return 0;
            }
            CheckCache();
            CheckPlainTextPadding();
            CheckDatabase(Path.Combine(root, "database"));
            CheckPasswordControls(Path.Combine(root, "passwords"));
            CheckUpdater(Path.Combine(root, "update space ' $literal"));
            CheckDesktopShell(root);
            CheckHtmlRendering(root);
            Console.WriteLine("All regression checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static long Sql(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void CheckCache()
    {
        var cache = new BoundedCache<int, string>(3);
        cache.TryAdd(1, "one"); cache.TryAdd(2, "two"); cache.TryAdd(3, "three");
        cache.TryGetValue(1, out _);
        cache.TryAdd(4, "four");
        Check(!cache.ContainsKey(2) && cache.ContainsKey(1), "message cache evicts the least recently used location");
        cache.TryRemove(3, out _); cache.TryAdd(3, "again"); cache.TryAdd(5, "five");
        Check(cache.TryGetValue(3, out var value) && value == "again" && cache.Count == 3,
            "removal and reinsertion do not leave stale eviction entries");
        var concurrent = new BoundedCache<int, int>(200);
        Parallel.For(0, 100_000, index =>
        {
            concurrent.TryAdd(index, index);
            concurrent.TryGetValue(index, out _);
            if (index % 3 == 0) concurrent.TryRemove(index, out _);
        });
        Check(concurrent.Count <= 200, "message cache remains bounded under concurrent access");
    }

    private static void CheckPlainTextPadding()
    {
        using var body = new PaddedMailBody
        {
            Size = new Size(400, 200), ReadOnly = true, BorderStyle = BorderStyle.None,
            Text = "Hi,\n\nThanks for your email.\n\nI'm currently on leave."
        };
        _ = body.Handle;
        int inset = 16 * body.DeviceDpi / 96;
        var position = body.GetPositionFromCharIndex(0);
        Check(position.X >= inset && position.Y >= inset, "plain-text preview starts inside the reading inset");
        body.Size = new Size(500, 250);
        body.Clear(); body.Text = "Replacement message";
        position = body.GetPositionFromCharIndex(0);
        Check(position.X >= inset && position.Y >= inset, "plain-text inset survives resizing and changing messages");
        Check(body.Text == "Replacement message", "preview padding does not insert whitespace into copied email text");
    }

    private static void CheckHtmlRendering(string root)
    {
        Exception? failure = null;
        using var window = new Form { Opacity = 0, ShowInTaskbar = false, ClientSize = new Size(640, 400) };
        using var preview = new HtmlMailPreview(Path.Combine(root, "browser-profile")) { Dock = DockStyle.Fill, Visible = false };
        window.Controls.Add(preview);
        window.Shown += async (_, _) =>
        {
            try
            {
                var first = new MailContent("First message", Html: "<body style='margin:0;padding:0'>First message</body>");
                Task<bool> loading = preview.DisplayAsync(first, showRemoteImages: false);
                Check(preview.Visible && !preview.IsShowingDocument, "initial browser render stays visible behind its loading cover");
                Check(await loading, "blocked-content preview reaches a painted frame");
                Check(preview.IsShowingDocument, "loading cover is removed only after the preview is painted");

                preview.CoreWebView2.WebResourceRequested += (_, request) =>
                {
                    if (request.Request.Uri.StartsWith("https://tracking.example.test/", StringComparison.Ordinal))
                    {
                        Check(request.Response?.StatusCode == 403, "remote content remains blocked during covered rendering");
                    }
                };
                var second = new MailContent("Hi, Thanks for your email.", Html:
                    "<body style='padding:0!important;margin:0'><div>Hi,</div><p>Thanks for your email.</p>" +
                    "<img src='https://tracking.example.test/pixel.png' width='1' height='1'></body>");
                Check(await preview.DisplayAsync(second, showRemoteImages: false), "switching blocked-content messages completes without a stale frame");
                Check(await preview.CoreWebView2.ExecuteScriptAsync("document.querySelector('img').naturalWidth") == "0",
                    "remote image remains unloaded with automatic remote content disabled");
                string geometry = await preview.CoreWebView2.ExecuteScriptAsync("""
                    JSON.stringify({left:parseFloat(getComputedStyle(document.body).paddingLeft),top:parseFloat(getComputedStyle(document.body).paddingTop)})
                    """);
                using (var json = JsonDocument.Parse(JsonSerializer.Deserialize<string>(geometry)!))
                    Check(json.RootElement.GetProperty("left").GetDouble() >= 16 && json.RootElement.GetProperty("top").GetDouble() >= 16,
                        "preview padding is applied before the rendered message is revealed");
                using (var capture = new MemoryStream())
                {
                    await preview.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, capture);
                    File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "blocked-preview.png"), capture.ToArray());
                }
                var refresh = preview.DisplayAsync(second, showRemoteImages: false, preserveDisplay: true);
                Check(preview.Visible, "refreshing a visible message does not hide the browser");
                Check(await refresh, "preserved refresh also completes with remote content blocked");
                preview.ClearDisplay();
                Check(!preview.Visible, "clearing a message hides the browser and loading cover");
            }
            catch (Exception error) { failure = error; }
            finally
            {
                var exited = new TaskCompletionSource<bool>();
                var environment = preview.CoreWebView2?.Environment;
                if (environment is not null)
                    environment.BrowserProcessExited += (_, _) => exited.TrySetResult(true);
                preview.Dispose();
                if (environment is not null)
                {
                    try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (Exception error) { failure ??= error; }
                }
                window.Close();
            }
        };
        Application.Run(window);
        if (failure is not null) throw new Exception("HTML preview checks failed", failure);
    }

    private static void CheckDatabase(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "lit3mail.db");
        using (var database = new LocalDatabase(path))
        {
            database.LoadAccounts();
            Check(database.LoadAutomaticRemoteContent(), "automatic remote content remains enabled by default");
            Sql(path, "ALTER TABLE message_body_cache DROP COLUMN attachment_list");
            Sql(path, "PRAGMA user_version=20");
            SqliteConnection.ClearAllPools();
            database.LoadAccounts();
            Check(Sql(path, "PRAGMA user_version") == 21, "older database upgrades automatically");
            CheckLeaseProbe(path, expected: 10);
            File.WriteAllText(path + ".bak", "existing backup");
            File.WriteAllText(path + ".bak.1", "another backup");
            Sql(path, "PRAGMA user_version=99");
            string backup = database.BackUpDatabase();
            Check(backup == path + ".bak.2" && Sql(backup, "PRAGMA user_version") == 99,
                "newer database is preserved with an incrementing backup name");
            Check(File.ReadAllText(path + ".bak") == "existing backup", "existing backups are not overwritten");
            // The lease must remain held even when the original database no longer exists.
            CheckLeaseProbe(path, expected: 10);
            database.LoadAccounts();
            Check(Sql(path, "PRAGMA user_version") == 21, "fresh database opens while the recovery lease remains held");
        }
        CheckLeaseProbe(path, expected: 0);

        using var protectedDatabase = new LocalDatabase(path);
        protectedDatabase.LoadAccounts();
        using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
        writer.Open();
        using (var mode = writer.CreateCommand()) { mode.CommandText = "PRAGMA journal_mode=WAL"; mode.ExecuteScalar(); }
        using (var transaction = writer.BeginTransaction())
        {
            using var write = writer.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "UPDATE app_preferences SET theme=1";
            write.ExecuteNonQuery();
            try { protectedDatabase.BackUpDatabase(); throw new Exception("Active WAL writer was ignored"); }
            catch (SqliteException) { Check(File.Exists(path), "busy SQLite writer prevents recovery without moving the database"); }
            catch (IOException) { Check(File.Exists(path), "busy WAL checkpoint prevents recovery without moving the database"); }
            transaction.Rollback();
        }
    }

    private static void CheckLeaseProbe(string path, int expected)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--lease-probe"); start.ArgumentList.Add(path);
        using var child = Process.Start(start)!;
        if (!child.WaitForExit(15_000)) { child.Kill(entireProcessTree: true); throw new Exception("Lease probe timed out"); }
        Check(child.ExitCode == expected, expected == 10
            ? "another process is blocked from the database during the app session and recovery"
            : "database lease is released when its owner is disposed");
    }

    private static void CheckPasswordControls(string folder)
    {
        Directory.CreateDirectory(folder);
        using var database = new LocalDatabase(Path.Combine(folder, "lit3mail.db"));
        using var form = new MailForm(database);
        var accountType = typeof(MailForm).GetNestedType("MailAccount", BindingFlags.NonPublic)!;
        var addTab = typeof(MailForm).GetMethod("AddAccountTab", Instance)!;
        foreach (var signIn in new[] { new SavedSignIn("test", "incoming", "outgoing"), new SavedSignIn("test", "same", "same") })
        {
            var account = Activator.CreateInstance(accountType, Instance, null, ["Test", "test@example.com", null], null)!;
            accountType.GetProperty("SignIn")!.SetValue(account, signIn);
            var mailbox = accountType.GetMethod("CreateMailbox")!.Invoke(account, [signIn]);
            accountType.GetProperty("Mailbox")!.SetValue(account, mailbox);
            addTab.Invoke(form, [account]);
            var pages = (Control)typeof(MailForm).GetField("accountPages", Instance)!.GetValue(form)!;
            var controls = Descendants(pages.Controls[pages.Controls.Count - 1]).ToArray();
            var same = controls.OfType<CheckBox>().Single(control => control.Text == "Same as IMAP Password");
            var smtp = controls.OfType<TextBox>().Single(control => control.AccessibleName == "SMTP Password");
            Check(same.Checked == signIn.UsesSamePassword && smtp.Enabled != same.Checked,
                signIn.UsesSamePassword ? "shared saved passwords initialize the account controls correctly"
                    : "separate saved SMTP password stays separate when reconnect controls are created");
        }
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void CheckDesktopShell(string root)
    {
        string resultPath = Path.Combine(root, "shell launch.json");
        string[] arguments = ["", "email file.eml", "apostrophe's", "embedded\"quote", "trailing\\", "Unicode ✓"];
        DesktopShell.Start(Environment.ProcessPath!, new[] { "--shell-probe", resultPath }.Concat(arguments), root, show: 0);
        string? result = null;
        var elapsed = Stopwatch.StartNew();
        while (result is null && elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            try { result = File.ReadAllText(resultPath); }
            catch (IOException) { Thread.Sleep(25); }
        }
        Check(result is not null, "desktop shell launches the startup recovery probe");
        using var json = JsonDocument.Parse(result!);
        Check(!json.RootElement.GetProperty("Elevated").GetBoolean(), "desktop shell starts the app without administrator privileges");
        Check(json.RootElement.GetProperty("Arguments").EnumerateArray().Select(item => item.GetString()).SequenceEqual(arguments),
            "desktop relaunch preserves email paths, empty arguments, quotes and trailing backslashes");
    }

    private static void CheckUpdater(string root)
    {
        foreach (string scenario in new[] { "success", "changed-file", "changed-manifest" })
        {
            string work = Path.Combine(root, scenario);
            string source = Path.Combine(work, "source");
            string install = Path.Combine(root, "install-" + scenario);
            Directory.CreateDirectory(source); Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install, "a.txt"), "old a");
            File.WriteAllText(Path.Combine(install, "b.txt"), "old b");
            File.WriteAllText(Path.Combine(source, "a.txt"), "new a");
            File.WriteAllText(Path.Combine(source, "b.txt"), "new b");
            var files = new[] { "a.txt", "b.txt" }.Select(name => new ReleaseUpdate.UpdateFile(name,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, name)))))).ToArray();
            string probe = Path.Combine(root, "restart-" + scenario + ".json");
            using var staged = new ReleaseUpdate.StagedRelease(work, source, install, Environment.ProcessPath!, files);
            var start = staged.CreateInstallerStartInfo(appId: int.MaxValue, elevate: false);
            start.Environment["LIT3MAIL_CHECK_RESTART_PROBE"] = probe;
            var restart = staged.CreateRestartStartInfo(installerId: int.MaxValue);
            Check(!restart.UseShellExecute && restart.Verb == "" && restart.CreateNoWindow,
                "restart helper inherits the original app token without requesting elevation");
            var elevated = staged.CreateInstallerStartInfo(int.MaxValue, elevate: true);
            Check(elevated.UseShellExecute && elevated.Verb == "runas", "only the installer requests elevation");
            if (scenario == "changed-file") File.WriteAllText(Path.Combine(source, "b.txt"), "tampered");
            if (scenario == "changed-manifest") File.WriteAllText(Path.Combine(work, "manifest.json"), "[]");
            var result = RunScript(start, suppressErrorDialog: true);
            int exit = result.ExitCode;
            if (scenario == "success" && exit != 0) throw new Exception(result.Error);
            if (scenario == "success")
            {
                Check(exit == 0 && File.ReadAllText(Path.Combine(install, "a.txt")) == "new a" && File.Exists(Path.Combine(work, "installed")) && !File.Exists(probe),
                    "installer copies verified files and signals success without launching the mail app");
                restart.Environment["LIT3MAIL_CHECK_RESTART_PROBE"] = probe;
                var launched = RunScript(restart, suppressErrorDialog: false);
                Check(launched.ExitCode == 0, "restart helper launches the updated process after installation");
                var elapsed = Stopwatch.StartNew();
                string? probeResult = null;
                while (probeResult is null && elapsed.Elapsed < TimeSpan.FromSeconds(15))
                {
                    try { probeResult = File.ReadAllText(probe); }
                    catch (IOException) { Thread.Sleep(25); }
                }
                Check(probeResult is not null, "restarted process completes its probe");
                using var identity = JsonDocument.Parse(probeResult!);
                Check(identity.RootElement.GetProperty("Elevated").GetBoolean() == DesktopShell.IsElevated,
                    "restart preserves the original app's normal privilege level");
                Check(!Directory.Exists(work), "restart helper removes completed update staging files");
            }
            else
                Check(exit != 0 && File.ReadAllText(Path.Combine(install, "a.txt")) == "old a" &&
                    File.ReadAllText(Path.Combine(install, "b.txt")) == "old b" && !File.Exists(Path.Combine(work, "installed")),
                    scenario == "changed-file" ? "changed staging file is rejected and earlier replacements are rolled back"
                        : "changed installation manifest is rejected before replacing files");
        }
    }

    private static (int ExitCode, string Error) RunScript(ProcessStartInfo start, bool suppressErrorDialog)
    {
        if (suppressErrorDialog)
        {
            // Replace only the modal error report; exercise the actual copy,
            // hash verification and rollback code without blocking unattended checks.
            string script = Encoding.Unicode.GetString(Convert.FromBase64String(start.ArgumentList[^1]));
            script = script.Replace("[Windows.Forms.MessageBox]::Show($message, 'Lit3Mail update failed', 'OK', 'Error') > $null", "throw $message");
            start.ArgumentList[^1] = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { process.Kill(entireProcessTree: true); throw new Exception("Updater check timed out"); }
        Task.WaitAll(output, errors);
        return (process.ExitCode, errors.Result);
    }
}
