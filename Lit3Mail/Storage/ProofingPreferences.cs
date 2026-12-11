using System.Text.Json;

namespace Lit3Mail;

internal sealed class ProofingPreferences(string path)
{
    private sealed record Settings(string? Language = null, string[]? Words = null);
    private static readonly object gate = new();

    internal string? Language
    {
        get { lock (gate) return Read().Language; }
        set { lock (gate) Write(Read(strict: true) with { Language = value }); }
    }

    internal HashSet<string> AcceptedWords()
    {
        lock (gate) return new(Read().Words ?? [], StringComparer.OrdinalIgnoreCase);
    }

    internal void AddWord(string word)
    {
        word = word.Trim();
        if (word.Length == 0 || word.Any(char.IsWhiteSpace))
            throw new ArgumentException("Add one word at a time.", nameof(word));
        lock (gate)
        {
            var settings = Read(strict: true);
            var words = new HashSet<string>(settings.Words ?? [], StringComparer.OrdinalIgnoreCase) { word };
            Write(settings with { Words = words.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray() });
        }
    }

    private Settings Read(bool strict = false)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception error) when (!strict && error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void Write(Settings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
