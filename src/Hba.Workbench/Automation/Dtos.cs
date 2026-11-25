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

// BaselineLevel is the compression level the archive is assumed stored at (the setting when it was
// opened / reloaded, then the level of each successful save). A save at a different
// settings.compressionLevel recompresses the whole archive, so an agent compares the two to know
// whether the next save will be a full recompress. Encrypted is true when the archive's
// encryption algorithm is anything but None (the archive is open, so the key already passed the
// open check). KeyId is the id of the key-store entry (list_keys) that opened it; null for a plain
// archive, or when the key has since been removed from the store.
public sealed record ArchiveInfo(
    string Path, string BaseName, bool Dirty, int EntryCount, bool Spanned, bool Saving, int BaselineLevel = 0,
    bool Encrypted = false, string? KeyId = null);

// One key in this instance's in-memory key store. The key bytes are never part of any DTO: the
// Fingerprint (first 16 hex chars of SHA-256, upper case) stands in for them. UsedBy lists the paths
// of the open archives whose KeyId is this key.
public sealed record KeyInfo(
    string Id, string Name, string Fingerprint, string? Source, IReadOnlyList<string> UsedBy);

// Result of add_key: Added is false when the same key bytes were already stored (Key is then the
// existing entry).
public sealed record KeyResult(bool Ok, string Message, bool Added = false, KeyInfo? Key = null);

// Frames is populated only when the caller asks for it (list_entries includeFrames:true); the
// null-ignoring serializer keeps it off the wire otherwise, so existing callers see no change.
public sealed record EntryInfo(
    string Path, string Type, ulong RawSize, ulong StoredSize, string Flags,
    int? Width, int? Height, int? FrameCount, IReadOnlyList<FrameInfo>? Frames = null, string? Archive = null);

// Pivot convention throughout: the signed offset from the draw anchor to the frame's TOP-LEFT,
// screen-Y down. The consumer blits at dest = anchor + pivot, so "above the anchor" is negative.
public sealed record FrameInfo(int Index, int X, int Y, int W, int H, int PivotX, int PivotY);

// A frame-table reply that can also carry a failure reason: used by get_frames (so a bad path is a
// structured error, not a bare null) and by distribute_pivots (which returns the table it produced,
// saving the caller a follow-up get_frames).
public sealed record FramesResult(bool Ok, string? Error, IReadOnlyList<FrameInfo>? Frames, string? Message = null);

// Result of a navigation/action tool: a success flag plus a short human/agent-readable message.
public sealed record ActionResult(bool Ok, string Message);

// open_archive's reply. PendingSaveFiles lists the ".tmp" files of an interrupted save that made the
// open refuse (finish_save finishes it); null otherwise.
public sealed record OpenResult(bool Ok, string Message, IReadOnlyList<string>? PendingSaveFiles = null);

// finish_save's reply. Ok is false when the library did not run (archive open, path not found) or errored
// (Reason "Error"); a library refusal such as CurrentSetVerifies / NoTmp is Ok with Finished false.
// Reason is empty when the save was finished.
public sealed record FinishSaveReport(
    bool Ok, string Message, bool Finished, string Reason,
    IReadOnlyList<string> Swapped, IReadOnlyList<string> Removed, string? Detail);

// Disk proof returned by save_archive: every file the save wrote (1 .hba + any .hbap parts),
// RE-READ from disk after the atomic swap, so a caller can verify the bytes that actually landed
// without reopening the archive.
public sealed record SavedFile(string Path, long Bytes, string Sha256);

// Entries is the number of entries actually serialised into the file. Bytes and a hash prove WHICH
// bytes landed; this proves WHAT is in them, so a caller can assert that the thing it just added is
// accounted for rather than trusting an "ok".
//
// Level and Recompressed describe the completed save (the level it encoded at, and whether it
// recompressed every entry rather than copying unchanged ones); they are meaningful only when Ok.
// CorruptEntries is set only on a save Hba.Core refused for corrupt entries.
public sealed record SaveReport(
    bool Ok, string Message, IReadOnlyList<SavedFile>? Files, int Entries = 0,
    int Level = 0, bool Recompressed = false, IReadOnlyList<CorruptEntry>? CorruptEntries = null);

// What a completed durable save produced, as returned by MainWindow.SaveArchiveAsync: the files it
// swapped into place, their re-read disk proof (null only if the proof read itself failed - the save
// still succeeded), and a note explaining that case.
public sealed record SaveOutcome(
    IReadOnlyList<string> Written, IReadOnlyList<SavedFile>? Proof, string? ProofNote);

// A single entry with optional decoded text (for data/json entries) and frame table (spritesheets).
// Text is one slice of the decoded text (get_entry offset/maxChars). Truncated, TotalChars, TextOffset and
// NextOffset are set only when text was requested for a data entry: Truncated says text remains after the
// slice, NextOffset is where to resume.
public sealed record EntryDetail(
    EntryInfo Info, string? Text, IReadOnlyList<FrameInfo>? Frames,
    bool? Truncated = null, int? TotalChars = null, int? TextOffset = null, int? NextOffset = null,
    AudioDetail? Audio = null, string? Note = null);

// get_entry's audio block (WB-0060). StoredAs is "audio" for an Audio entry, "data" for a Data entry whose
// bytes AudioProbe recognised. DurationSec is null when the header does not give it cheaply.
public sealed record AudioDetail(string Format, int SampleRate, int Channels, double? DurationSec, string StoredAs);

// audio_control's host reply: Status is the player's state after the action (null when there is no player).
public sealed record AudioControlResult(bool Ok, string Message, AudioStatus? Status);

// get_entry's host reply: the detail, or an error (ambiguous path / unknown archive). Both null = no such entry.
public sealed record EntryDetailResult(EntryDetail? Detail, string? Error);

// list_entries' host reply: Total is the match count after the prefix filter and before paging.
public sealed record EntryListing(bool Ok, string? Error, int Total, IReadOnlyList<EntryInfo> Entries);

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
