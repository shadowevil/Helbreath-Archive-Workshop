using System;
using System.IO;
using System.Text.Json;

namespace Hba.Workbench;

// Portable settings persisted as settings.json NEXT TO THE EXE (AppContext.BaseDirectory),
// so the whole tool stays self-contained to its runtime folder - no AppData, no temp.
public sealed class Settings
{
    public string Theme { get; set; } = "System"; // System | Light | Dark
    public string CanvasBackdrop { get; set; } = "Dark"; // Dark | Light | Grey
    public bool AutoSave { get; set; } // off by default
    public int CompressionLevel { get; set; } = 9; // near-max ratio at a fraction of level 19's time
    public string ExtractImageFormat { get; set; } = "png"; // png | webp (both keep transparency)
    public bool ShowCrosshair { get; set; } // viewport crosshair overlay, off by default

    // Defaults applied to NEWLY created archives. Splitting is off by default; an archive that
    // was opened already-split carries its own state (stored in the .hba), overriding these.
    public bool SplitByDefault { get; set; } // off by default
    public int PartSizeMB { get; set; } = 99; // per-file cap when splitting is enabled

    // Claude Code integration (togglable local MCP control surface). Mode persists so the toggle
    // survives a restart; the token is generated once on first enable and kept so the `claude mcp
    // add` command stays valid across launches (it is a local-loopback secret).
    public string IntegrationMode { get; set; } = "Off"; // Off | Observe | Full
    public int IntegrationPort { get; set; } = 8787;
    public string IntegrationToken { get; set; } = "";

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
            }
        }
        catch
        {
            // corrupt / unreadable settings fall back to defaults
        }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // best-effort; a read-only folder just means settings don't persist
        }
    }
}
