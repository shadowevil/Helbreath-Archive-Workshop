using System.Collections.Generic;
using System.Threading.Tasks;

namespace Hba.Workbench;

// The semantic automation surface the Claude Code integration drives. Implemented by MainWindow
// (see MainWindow.Automation.cs); every method marshals onto the Avalonia UI thread. Observe-level:
// read state + navigate the UI (open/select/theme/animation) + screenshots. Full-level: archive
// content mutation, save-to-disk, delete, extract.
public interface IAutomationHost
{
    // Observe
    Task<AppState> GetStateAsync();
    Task<ScreenshotResult> ScreenshotAsync(string? target);
    // archivePath null = every open archive (entries tagged with their archive); prefix filters to a folder;
    // offset/limit page the filtered list.
    Task<EntryListing> ListEntriesAsync(string? archivePath, bool includeFrames, int offset = 0, int? limit = null, string? prefix = null);
    Task<EntryDetailResult> GetEntryAsync(string path, bool includeText, string? archive = null, int offset = 0, int maxChars = 200_000);
    Task<FramesResult> GetFramesAsync(string? path, string? archive = null);

    // Navigate (changes view state, not archive content)
    Task<OpenResult> OpenArchiveAsync(string path, string? keyPath);
    Task<ActionResult> CloseArchiveAsync(string path, bool force = false);

    // Key store (in memory, per Workbench instance; key bytes never cross this interface)
    Task<IReadOnlyList<KeyInfo>> ListKeysAsync();
    Task<KeyResult> AddKeyAsync(string keyPath, string? name);
    Task<ActionResult> RenameKeyAsync(string id, string name);
    Task<ActionResult> RemoveKeyAsync(string id);
    Task<ActionResult> ReloadArchiveAsync(string? archivePath, bool force);
    Task<FinishSaveReport> FinishInterruptedSaveAsync(string path, string? keyPath);
    Task<ActionResult> QuitAsync(bool force);
    Task<ActionResult> SelectEntryAsync(string path, string? archive = null);
    Task<ActionResult> SelectFrameAsync(int index);
    Task<IReadOnlyList<int>?> GetSelectionAsync();
    Task<ActionResult> SelectFramesAsync(int[] indices);
    Task<ActionResult> SetThemeAsync(string mode);
    Task<ActionResult> SetBackdropAsync(string mode);
    Task<ActionResult> ViewAnimationAsync(string? backdrop, int? speedMs, bool? play, bool? guides, bool? onion,
        bool? trail, int? referenceHeight);
    Task<ActionResult> AnimationControlAsync(string action, int? speedMs, int? frame);
    Task<AudioControlResult> AudioControlAsync(string action, double? positionSec);

    // Full mode: mutate archive content in memory (marks the archive dirty) or save it to disk.
    Task<ActionResult> AddFrameAsync(int x, int y, int w, int h, int? pivotX, int? pivotY);
    Task<ActionResult> UpdateFrameAsync(int index, int? x, int? y, int? w, int? h, int? pivotX, int? pivotY);
    Task<ActionResult> RemoveFrameAsync(int index);
    Task<ActionResult> CenterPivotAsync(int? index);
    Task<ActionResult> CenterAllPivotsAsync(string? path, string? archive = null);
    Task<FramesResult> DistributePivotsAsync(string? path, string anchor, double fromY, double toY,
        string horizontal, int? constantX, double? fromX, double? toX, string easing, string? archive = null);
    Task<ActionResult> AutoRectangleAsync(string? path, string? archive = null);
    Task<ActionResult> CombineFramesAsync(int[] indices, string? path, string? archive = null);
    Task<ActionResult> MoveFrameAsync(int index, int to, string? path, string? archive = null);
    Task<ActionResult> ExtractFrameAsync(int index, string destFile, string? format, string? path, string? archive = null);
    Task<ActionResult> ReplaceFrameAsync(int index, string sourceFile, string? path, string? archive = null);
    Task<ActionResult> ExportFramesJsonAsync(string destFile, string? path, string? archive = null);
    Task<ActionResult> ImportFramesJsonAsync(string? sourceFile, string? inlineJson, string? path, string? archive = null);
    Task<ActionResult> DeleteAllFramesAsync(string? path, string? archive = null);
    Task<ActionResult> ArrangeFramesAsync(bool tight, int? columns, int? spacing, int? margin, int? maxWidth, int? maxHeight, string? path, string? archive = null);
    Task<ActionResult> UndoAsync();
    Task<ActionResult> RedoAsync();
    Task<ActionResult> SetEntryTextAsync(string path, string text, string? archive = null);
    // framesJsonFile (WB-0065): optional frame-data JSON, parsed before anything changes; null = plain add/replace.
    Task<ActionResult> AddFileAsync(string entryPath, string sourceFilePath, string? archivePath, string? framesJsonFile = null);
    Task<ActionResult> ReplaceEntryAsync(string path, string sourceFilePath, string? archive = null, string? framesJsonFile = null);
    Task<ActionResult> RenameEntryAsync(string oldPath, string newPath, string? archive = null);
    Task<ActionResult> DeleteEntryAsync(string path, string? archive = null);
    Task<SaveReport> SaveAsync(string? archivePath, bool recompress);
    Task<ActionResult> ExtractEntryAsync(string path, string destFile, string? format, string? archive = null, bool framesJson = false);
    Task<ActionResult> ExtractAllAsync(string? archivePath, string destDir, bool framesJson = false);

    // Clipboard (WB-0065; Full mode: it writes the user's system clipboard, and reads it back).
    // path null = the entry on screen. CopyFrame index null = the selected frame (refused when none).
    Task<ActionResult> CopyEntryAsync(string? path, string? archive = null);
    Task<ActionResult> CopyFrameAsync(int? index, string? path, string? archive = null);
    Task<ActionResult> CopyFramesJsonAsync(string? path, string? archive = null);
    Task<ClipboardResult> GetClipboardAsync();
    Task<ActionResult> SetSplitAsync(string archive, int partSizeMB);
    Task<ActionResult> SetSettingAsync(string key, string value);
}
