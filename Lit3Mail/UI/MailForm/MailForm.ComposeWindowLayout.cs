using System.Text.Json;

namespace Lit3Mail;

public partial class MailForm
{
    private sealed record ComposeWindowSize(int Width, int Height);
    private static string ComposeWindowSizePath =>
        Path.Combine(LocalDatabase.DefaultFolder, "compose-window-size.json");

    private static void InitializeComposeWindowSize(Form window)
    {
        var initialState = window.WindowState;
        window.WindowState = FormWindowState.Normal;
        try
        {
            if (File.Exists(ComposeWindowSizePath) &&
                JsonSerializer.Deserialize<ComposeWindowSize>(File.ReadAllText(ComposeWindowSizePath))
                    is { Width: > 0, Height: > 0 } saved)
            {
                var area = Screen.FromControl(window).WorkingArea;
                window.Size = new Size(
                    Math.Clamp(saved.Width, window.MinimumSize.Width, Math.Max(window.MinimumSize.Width, area.Width)),
                    Math.Clamp(saved.Height, window.MinimumSize.Height, Math.Max(window.MinimumSize.Height, area.Height)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }

        var restoredSize = window.Size;
        var previousState = initialState;
        bool restoring = false;
        window.WindowState = initialState;
        window.Resize += (_, _) =>
        {
            var state = window.WindowState;
            bool restore = previousState == FormWindowState.Maximized && state == FormWindowState.Normal;
            previousState = state;
            if (!restore || restoring)
                return;

            // Aero drag-to-restore can choose its own size after the state change.
            // Apply the remembered size once that native transition has finished.
            restoring = true;
            window.PostIfHandleAvailable(() =>
            {
                try
                {
                    if (window.IsDisposed || window.WindowState != FormWindowState.Normal)
                        return;
                    var bounds = window.Bounds;
                    var cursor = Cursor.Position;
                    bool dragging = Control.MouseButtons.HasFlag(MouseButtons.Left);
                    double anchor = Math.Clamp((cursor.X - bounds.Left) / (double)Math.Max(1, bounds.Width), 0, 1);
                    window.Size = restoredSize;
                    if (dragging)
                        window.Left = cursor.X - (int)Math.Round(restoredSize.Width * anchor);
                }
                finally { restoring = false; }
            });
        };
        window.ResizeEnd += (_, _) =>
        {
            if (!restoring && window.WindowState == FormWindowState.Normal)
                restoredSize = window.Size;
            RememberComposeWindowSize(window);
        };
    }

    private static void RememberComposeWindowSize(Form window)
    {
        var size = window.WindowState == FormWindowState.Normal ? window.Size : window.RestoreBounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
            return;
        try
        {
            Directory.CreateDirectory(LocalDatabase.DefaultFolder);
            string temporary = ComposeWindowSizePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new ComposeWindowSize(size.Width, size.Height)));
            File.Move(temporary, ComposeWindowSizePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
