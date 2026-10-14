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
    Task<IReadOnlyList<EntryInfo>> ListEntriesAsync(string? archivePath, bool includeFrames);
    Task<EntryDetail?> GetEntryAsync(string path, bool includeText);
    Task<FramesResult> GetFramesAsync(string? path);

    // Navigate (changes view state, not archive content)
    Task<ActionResult> OpenArchiveAsync(string path, string? keyPath);
    Task<ActionResult> CloseArchiveAsync(string path);

    // Key store (in memory, per Workbench instance; key bytes never cross this interface)
    Task<IReadOnlyList<KeyInfo>> ListKeysAsync();
    Task<KeyResult> AddKeyAsync(string keyPath, string? name);
    Task<ActionResult> RenameKeyAsync(string id, string name);
    Task<ActionResult> RemoveKeyAsync(string id);
    Task<ActionResult> ReloadArchiveAsync(string? archivePath, bool force);
    Task<ActionResult> QuitAsync(bool force);
    Task<ActionResult> SelectEntryAsync(string path);
    Task<ActionResult> SelectFrameAsync(int index);
    Task<IReadOnlyList<int>?> GetSelectionAsync();
    Task<ActionResult> SelectFramesAsync(int[] indices);
    Task<ActionResult> SetThemeAsync(string mode);
    Task<ActionResult> SetBackdropAsync(string mode);
    Task<ActionResult> ViewAnimationAsync(string? backdrop, int? speedMs, bool? play, bool? guides, bool? onion,
        bool? trail, int? referenceHeight);
    Task<ActionResult> AnimationControlAsync(string action, int? speedMs, int? frame);

    // Full mode: mutate archive content in memory (marks the archive dirty) or save it to disk.
    Task<ActionResult> AddFrameAsync(int x, int y, int w, int h, int? pivotX, int? pivotY);
    Task<ActionResult> UpdateFrameAsync(int index, int? x, int? y, int? w, int? h, int? pivotX, int? pivotY);
    Task<ActionResult> RemoveFrameAsync(int index);
    Task<ActionResult> CenterPivotAsync(int? index);
    Task<ActionResult> CenterAllPivotsAsync(string? path);
    Task<FramesResult> DistributePivotsAsync(string? path, string anchor, double fromY, double toY,
        string horizontal, int? constantX, double? fromX, double? toX, string easing);
    Task<ActionResult> AutoRectangleAsync(string? path);
    Task<ActionResult> CombineFramesAsync(int[] indices, string? path);
    Task<ActionResult> MoveFrameAsync(int index, int to, string? path);
    Task<ActionResult> ExtractFrameAsync(int index, string destFile, string? format, string? path);
    Task<ActionResult> ReplaceFrameAsync(int index, string sourceFile, string? path);
    Task<ActionResult> ExportFramesJsonAsync(string destFile, string? path);
    Task<ActionResult> ImportFramesJsonAsync(string? sourceFile, string? inlineJson, string? path);
    Task<ActionResult> DeleteAllFramesAsync(string? path);
    Task<ActionResult> ArrangeFramesAsync(bool tight, int? columns, int? spacing, int? margin, int? maxWidth, int? maxHeight, string? path);
    Task<ActionResult> UndoAsync();
    Task<ActionResult> RedoAsync();
    Task<ActionResult> SetEntryTextAsync(string path, string text);
    Task<ActionResult> AddFileAsync(string entryPath, string sourceFilePath, string? archivePath);
    Task<ActionResult> ReplaceEntryAsync(string path, string sourceFilePath);
    Task<ActionResult> RenameEntryAsync(string oldPath, string newPath);
    Task<ActionResult> DeleteEntryAsync(string path);
    Task<SaveReport> SaveAsync(string? archivePath, bool recompress);
    Task<ActionResult> ExtractEntryAsync(string path, string destFile, string? format);
    Task<ActionResult> ExtractAllAsync(string? archivePath, string destDir);
    Task<ActionResult> SetSettingAsync(string key, string value);
}
