using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hba.Workbench;

// Data-transfer records serialized to Claude as JSON text blocks. Positional records + web options
// give camelCase keys (appVersion, currentEntry, ...) that read cleanly on the wire.

public sealed record AppState(
    string AppVersion,
    string IntegrationMode,
    IReadOnlyList<ArchiveInfo> Archives,
    string? ActiveArchive,
    EntryInfo? CurrentEntry,
    int? CurrentFrameIndex,
    IReadOnlyList<WindowInfo> Windows,
    SettingsInfo Settings);

public sealed record ArchiveInfo(string Path, string BaseName, bool Dirty, int EntryCount, bool Spanned);

public sealed record EntryInfo(
    string Path, string Type, ulong RawSize, ulong StoredSize, string Flags,
    int? Width, int? Height, int? FrameCount);

public sealed record FrameInfo(int Index, int X, int Y, int W, int H, int PivotX, int PivotY);

// Result of a navigation/action tool: a success flag plus a short human/agent-readable message.
public sealed record ActionResult(bool Ok, string Message);

// A single entry with optional decoded text (for data/json entries) and frame table (spritesheets).
public sealed record EntryDetail(EntryInfo Info, string? Text, IReadOnlyList<FrameInfo>? Frames);

public sealed record WindowInfo(string Title, string Kind, double Width, double Height, bool IsActive, bool IsVisible);

public sealed record SettingsInfo(
    string Theme, string CanvasBackdrop, bool AutoSave, int CompressionLevel, string ExtractImageFormat);

// Screenshot results stay in-process (the controller unpacks them into MCP image content blocks),
// so these field names are never seen on the wire.
public sealed record ScreenshotResult(string Target, IReadOnlyList<CapturedImage> Images);

public sealed record CapturedImage(string Title, string Base64Png, int Width, int Height);

public static class JsonOpts
{
    public static readonly JsonSerializerOptions Compact = Build(indented: false);
    public static readonly JsonSerializerOptions Pretty = Build(indented: true);

    private static JsonSerializerOptions Build(bool indented) => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = indented,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // This is a loopback JSON API, not HTML output, so relax the aggressive default escaping of
        // ' " < > & - keeps apostrophes in descriptions and nested JSON readable and compact.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };
}
