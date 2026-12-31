using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lit3Mail;

internal static class ReleaseUpdate
{
    internal const string AdministratorUpdateArgument = "--install-update-as-administrator";
    internal static bool IsAdministratorUpdateArgument(string argument) =>
        argument is AdministratorUpdateArgument or "--run-as-administrator";

    internal static bool IsAdministratorUpdate =>
        Environment.GetCommandLineArgs().Any(IsAdministratorUpdateArgument);
    private const string Repository = "maddielarsen47/lit3mail";
    internal const string RepositoryUrl = "https://github.com/" + Repository + "/";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(3) };

    static ReleaseUpdate() => Client.DefaultRequestHeaders.UserAgent.ParseAdd("Lit3Mail-Updater");

    internal sealed record Release(Version Version, Uri Download, string? Digest);

    public static Version InstalledVersion => Version.Parse(typeof(ReleaseUpdate).Assembly.GetName().Version!.ToString(3));

    // A bundled app's BaseDirectory can point to its temporary extraction folder.
    internal static string InstallDirectory =>
        string.Equals(Path.GetFileName(Environment.ProcessPath), "Lit3Mail.exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(Environment.ProcessPath!)!
            : Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static async Task<Release?> CheckAsync(CancellationToken token)
    {
        const int pageSize = 100;
        Version version = InstalledVersion;
        JsonElement release = default;
        string tag = "";
        for (int page = 1; ; page++)
        {
            using var response = await Client.GetAsync(
                $"https://api.github.com/repos/{Repository}/releases?per_page={pageSize}&page={page}", token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            foreach (var candidate in json.RootElement.EnumerateArray())
            {
                if (candidate.GetProperty("draft").GetBoolean())
                    continue;

                string candidateTag = candidate.GetProperty("tag_name").GetString() ?? "";
                if (!Regex.IsMatch(candidateTag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
                    !Version.TryParse(candidateTag[1..], out var candidateVersion) || candidateVersion <= version)
                    continue;

                tag = candidateTag;
                version = candidateVersion;
                release = candidate.Clone();
            }

            if (json.RootElement.GetArrayLength() < pageSize)
                break;
        }

        if (release.ValueKind == JsonValueKind.Undefined)
            return null;

        var assets = release.GetProperty("assets").EnumerateArray()
            .Where(asset => asset.GetProperty("name").GetString()?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        string architecture = RuntimeInformation.ProcessArchitecture.ToString();
        var matching = assets.Where(asset => Regex.IsMatch(asset.GetProperty("name").GetString()!,
            $@"(?:^|[^a-z0-9]){architecture}(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase)).ToArray();
        if (matching.Length != 1 && (matching.Length != 0 || assets.Length != 1))
            throw new InvalidDataException("Could not identify a portable ZIP for this version of Lit3Mail.");

        var selected = matching.Length == 1 ? matching[0] : assets[0];
        if (!Uri.TryCreate(selected.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com" || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || !url.AbsolutePath.StartsWith($"/{Repository}/releases/download/{tag}/", StringComparison.Ordinal))
            throw new InvalidDataException("The release ZIP has an unexpected download address.");
        return new(version, url, selected.TryGetProperty("digest", out var digest) ? digest.GetString() : null);
    }

    public static bool RequiresAdministrator()
    {
        try
        {
            CheckInstallWriteAccess(InstallDirectory);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw;
            return true;
        }
    }

    private static void CheckInstallWriteAccess(string install)
    {
        using var probe = File.Create(Path.Combine(install, $".lit3mail-update-{Guid.NewGuid():N}"), 1, FileOptions.DeleteOnClose);
    }

    public static async Task<StagedRelease> StageAsync(Release release, CancellationToken token)
    {
        string executable = Environment.ProcessPath ?? "";
        string install = InstallDirectory;
        if (!Path.GetFileName(executable).Equals("Lit3Mail.exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(install, "Lit3Mail.dll")))
            throw new InvalidOperationException("Start Lit3Mail.exe from its portable installation folder to update.");

        string work = Directory.CreateTempSubdirectory("Lit3Mail-update-").FullName;
        try
        {
            using var download = CancellationTokenSource.CreateLinkedTokenSource(token);
            download.CancelAfter(TimeSpan.FromMinutes(3));
            string zip = Path.Combine(work, "release.zip");
            // Keep the downloaded archive locked against writes until both its
            // validation and the installation manifest have been completed.
            await using var archiveFile = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            {
                using var response = await Client.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, download.Token);
                response.EnsureSuccessStatusCode();
                await response.Content.CopyToAsync(archiveFile, download.Token);
            }
            await archiveFile.FlushAsync(token);
            archiveFile.Position = 0;
            if (release.Digest is { Length: > 0 } digest)
            {
                string actual = "sha256:" + Convert.ToHexString(await SHA256.HashDataAsync(archiveFile, token));
                if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded ZIP failed its checksum verification.");
            }
            archiveFile.Position = 0;

            string extracted = Path.Combine(work, "extracted");
            var staged = await Task.Run(() =>
            {
                using var archive = new ZipArchive(archiveFile, ZipArchiveMode.Read, leaveOpen: true);
                archive.ExtractToDirectory(extracted);
                var candidates = Directory.GetFiles(extracted, "Lit3Mail.exe", SearchOption.AllDirectories);
                if (candidates.Length != 1)
                    throw new InvalidDataException("The release ZIP must contain one Lit3Mail.exe.");
                string root = Path.GetDirectoryName(candidates[0])!;
                string assembly = Path.Combine(root, "Lit3Mail.dll");
                if (!File.Exists(assembly) ||
                    AssemblyName.GetAssemblyName(assembly).Version?.ToString(3) != release.Version.ToString(3) ||
                    ReadMachine(executable) != ReadMachine(candidates[0]) ||
                    !File.Exists(Path.Combine(root, "Lit3Mail.runtimeconfig.json")) ||
                    !File.Exists(Path.Combine(root, "Lit3Mail.deps.json")))
                    throw new InvalidDataException("The ZIP does not contain the expected Lit3Mail version and architecture.");
                var entries = archive.Entries.Where(entry => entry.Name.Length > 0).ToDictionary(
                    entry => Path.GetFullPath(Path.Combine(extracted, entry.FullName)), StringComparer.OrdinalIgnoreCase);
                var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(file =>
                {
                    // Hash the locked, verified archive entry, not mutable staging files.
                    using var content = entries[Path.GetFullPath(file)].Open();
                    return new UpdateFile(Path.GetRelativePath(root, file), Convert.ToHexString(SHA256.HashData(content)));
                }).ToArray();
                return (Source: root, Files: files);
            }, token);

            // Detect unexpected access errors before the app closes. Normal
            // permission restrictions will be handled by the elevated installer.
            _ = RequiresAdministrator();
            return new(work, staged.Source, install, executable, staged.Files);
        }
        catch
        {
            DeleteStaging(work);
            throw;
        }
    }

    private static Machine ReadMachine(string executable)
    {
        using var stream = File.OpenRead(executable);
        using var reader = new PEReader(stream);
        return reader.PEHeaders.CoffHeader.Machine;
    }

    private static void DeleteStaging(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal sealed record UpdateFile(string Name, string Hash);

    internal sealed record StagedRelease(string Work, string Source, string Install, string Executable,
        IReadOnlyList<UpdateFile> Files) : IDisposable
    {
        public void Dispose() => DeleteStaging(Work);

        public void Start()
        {
            bool elevate = RequiresAdministrator();
            using var installer = Process.Start(CreateInstallerStartInfo(Environment.ProcessId, elevate))
                ?? throw new InvalidOperationException("Could not start the updater.");
            // This helper inherits the mail app's original token, never the
            // elevated installer's token. It alone restarts the updated app.
            using var restart = Process.Start(CreateRestartStartInfo(installer.Id))
                ?? throw new InvalidOperationException("Could not start the update restart helper.");
        }

        private string ScriptValues(int appId) =>
                $"$work = {QuotePowerShell(Work)}\n$source = {QuotePowerShell(Source)}\n" +
                $"$install = {QuotePowerShell(Install)}\n$exe = {QuotePowerShell(Executable)}\n" +
                $"$appId = {appId}\n";

        internal ProcessStartInfo CreateInstallerStartInfo(int appId, bool elevate)
        {
            // Bind the installation to the files verified by this process. Hash
            // the copied temporary file before replacing any privileged target.
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(Files);
            string manifestPath = Path.Combine(Work, "manifest.json");
            File.WriteAllBytes(manifestPath, manifest);
            string manifestHash = Convert.ToBase64String(SHA256.HashData(manifest));
            string script = ScriptValues(appId) + $"$manifestPath = {QuotePowerShell(manifestPath)}\n" +
                $"$manifestHash = '{manifestHash}'\n" + InstallScript;
            return ScriptStartInfo(PowerShellPath, script, elevate);
        }

        internal ProcessStartInfo CreateRestartStartInfo(int installerId) =>
            ScriptStartInfo(PowerShellPath, ScriptValues(Environment.ProcessId) + $"$installerId = {installerId}\n" +
                RestartScript, elevate: false);
    }

    private static string PowerShellPath => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    internal static string QuotePowerShell(string value) => "'" + value.Replace("'", "''") + "'";

    private static ProcessStartInfo ScriptStartInfo(string powershell, string script, bool elevate)
    {
        var info = new ProcessStartInfo(powershell)
        {
            UseShellExecute = elevate, Verb = elevate ? "runas" : "",
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetTempPath()
        };
        foreach (string option in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            info.ArgumentList.Add(option);
        return info;
    }

    private const string RestartScript = """
        $ErrorActionPreference = 'Stop'
        $installer = Get-Process -Id $installerId -ErrorAction SilentlyContinue
        if ($installer) { $installer.WaitForExit() }
        if ([IO.File]::Exists((Join-Path $work 'installed'))) {
            try {
                Start-Process -FilePath $exe -WorkingDirectory $install
                Set-Location -LiteralPath ([IO.Path]::GetTempPath())
                [IO.Directory]::Delete($work, $true)
            }
            catch {
                Add-Type -AssemblyName System.Windows.Forms
                [Windows.Forms.MessageBox]::Show("The update was installed, but Lit3Mail could not restart. Open it normally from its installation folder.`n$($_.Exception.Message)", 'Lit3Mail', 'OK', 'Warning') > $null
            }
        }
        """;

    private const string InstallScript = """
        $ErrorActionPreference = 'Stop'
        $backup = Join-Path $work 'backup'
        $changed = [Collections.Generic.List[object]]::new()

        try {
            $manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                if ([Convert]::ToBase64String($sha.ComputeHash($manifestBytes)) -ne $manifestHash) {
                    throw 'The update manifest changed.'
                }
            } finally { $sha.Dispose() }
            $files = [Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json
            $app = Get-Process -Id $appId -ErrorAction SilentlyContinue
            if ($app -and !$app.WaitForExit(60000)) { throw 'Lit3Mail did not exit.' }

            foreach ($file in $files) {
                $relative = $file.Name
                $target = Join-Path $install $relative
                $saved = Join-Path $backup $relative
                for ($path = $target; $path -and $path.Length -ge $install.TrimEnd('\').Length; $path = [IO.Path]::GetDirectoryName($path)) {
                    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
                    if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                        throw "Cannot replace a redirected path: $path"
                    }
                }
                $original = [IO.File]::Exists($target)
                if ($original) {
                    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved)) > $null
                    [IO.File]::Copy($target, $saved)
                }
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) > $null
                $temporary = "$target.lit3mail-$([Guid]::NewGuid().ToString('N')).tmp"
                try {
                    [IO.File]::Copy((Join-Path $source $relative), $temporary)
                    $hashStream = [IO.File]::OpenRead($temporary)
                    $sha = [Security.Cryptography.SHA256]::Create()
                    try { $actualHash = [BitConverter]::ToString($sha.ComputeHash($hashStream)).Replace('-', '') }
                    finally { $sha.Dispose(); $hashStream.Dispose() }
                    if ($actualHash -ne $file.Hash) {
                        throw "The staged update file changed: $relative"
                    }
                    if ($original) { [IO.File]::Replace($temporary, $target, [NullString]::Value) }
                    else { [IO.File]::Move($temporary, $target) }
                    $changed.Add(@{ Target = $target; Backup = $saved; Original = $original })
                }
                finally { [IO.File]::Delete($temporary) }
            }
            [IO.File]::WriteAllText((Join-Path $work 'installed'), 'OK')
        }
        catch {
            $message = $_.Exception.Message
            $restored = $true
            for ($i = $changed.Count - 1; $i -ge 0; $i--) {
                $entry = $changed[$i]
                try {
                    if ($entry.Original) { [IO.File]::Copy($entry.Backup, $entry.Target, $true) }
                    else { [IO.File]::Delete($entry.Target) }
                }
                catch { $restored = $false }
            }
            if ($restored) { $message += "`nThe previous installation was kept." }
            else { $message += "`nSome files could not be restored. Backups are in $backup." }
            Add-Type -AssemblyName System.Windows.Forms
            [Windows.Forms.MessageBox]::Show($message, 'Lit3Mail update failed', 'OK', 'Error') > $null
        }
        """;
}
