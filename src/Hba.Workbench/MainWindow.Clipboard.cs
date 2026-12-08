using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Hba.Core;

namespace Hba.Workbench;

public partial class MainWindow
{
    // --- copy to clipboard --------------------------------------------------------------

    // The window's HWND, which owns what the Win32 clipboard layer puts on the clipboard.
    private System.IntPtr ClipboardOwnerHandle => TryGetPlatformHandle()?.Handle ?? System.IntPtr.Zero;

    // The text a text-like entry copies: a Data entry that is not a font or audio by content and
    // whose bytes are valid UTF-8 (a leading BOM dropped). Null, with the reason, for anything else.
    private static string? EntryText(Entry entry, out string why)
    {
        why = "";
        if (entry.Type != EntryType.Data || IsFontPath(entry.Path))
        {
            why = $"{entry.Path} is not a text entry.";
            return null;
        }
        if (!TryReadPayload(entry, out byte[] raw, out string readError))
        {
            why = readError;
            return null;
        }
        return ClipboardText.Decode(raw, entry.Path, out why);
    }

    // Whether the entry menu offers Copy: an image/sheet with viewable pixels, or a Data entry that may
    // be text. Metadata only - the payload is never read to build a menu; the copy refuses binary.
    private static bool CanCopyEntry(Entry entry)
    {
        if (Whiteouts.Is(entry))
        {
            return false;
        }
        if (entry.Type is EntryType.Image or EntryType.Spritesheet)
        {
            return IsExtractableImage(entry, out _, out _); // metadata only
        }
        if (entry.Type != EntryType.Data || IsFontPath(entry.Path))
        {
            return false;
        }
        return ClipboardText.MayBeText(entry.Path, entry.RawSize);
    }

    // Encodes the pixels off the UI thread, then puts them on the clipboard (on the UI thread).
    private async Task<string?> PutImageOnClipboard(byte[] rgba, int w, int h)
    {
        ClipboardImage.ImagePayload payload;
        try
        {
            payload = await Task.Run(() => ClipboardImage.BuildPayload(rgba, w, h));
        }
        catch (System.Exception ex) { return $"could not encode the image: {ex.Message}"; }
        return await ClipboardImage.SetImageAsync(ClipboardOwnerHandle, payload);
    }

    // Text goes through the Win32 layer on Windows, so the write is recorded as the Workbench's own
    // while the clipboard is still open (get_clipboard shows text only while it is still ours);
    // Avalonia's text clipboard is the fallback elsewhere.
    private async Task<string?> PutTextOnClipboard(string text)
    {
        if (System.OperatingSystem.IsWindows())
        {
            return await ClipboardImage.SetTextAsync(ClipboardOwnerHandle, text);
        }
        if (Clipboard is not { } clipboard)
        {
            return "no clipboard is available.";
        }
        try
        {
            await clipboard.SetTextAsync(text);
            return null;
        }
        catch (System.Exception ex) { return $"could not set the clipboard text: {ex.Message}"; }
    }

    // Copies an entry: an image / spritesheet as a bitmap of the whole image, a text-like entry as
    // its text; anything else (and a whiteout) is refused.
    private async Task<(bool Ok, string Msg)> CopyEntryToClipboardCore(Entry entry)
    {
        if (Whiteouts.Refuse(entry, "copy") is { } whiteout)
        {
            return (false, whiteout);
        }
        if (entry.Type is EntryType.Image or EntryType.Spritesheet)
        {
            if (!IsExtractableImage(entry, out int w, out int h))
            {
                return (false, $"{entry.Path} has no viewable pixel data.");
            }
            if (!TryReadPayload(entry, out byte[] rgba, out string readError))
            {
                return (false, readError);
            }
            return await PutImageOnClipboard(rgba, w, h) is { } err
                ? (false, $"Copy failed: {err}")
                : (true, $"Copied {entry.Path} ({w}x{h}) to the clipboard as an image.");
        }
        if (EntryText(entry, out string why) is not { } text)
        {
            return (false, $"Copy refused: {why}");
        }
        return await PutTextOnClipboard(text) is { } textErr
            ? (false, $"Copy failed: {textErr}")
            : (true, $"Copied {entry.Path} ({text.Length:N0} characters) to the clipboard as text.");
    }

    // Copies one frame as a bitmap of its rectangle - the same crop extract_frame writes, so the
    // clipboard image hashes equal to the extracted frame's pixels.
    private async Task<(bool Ok, string Msg)> CopyFrameToClipboardCore(Entry entry, int index)
    {
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return (false, $"frame index {index} out of range.");
        }
        if (!IsExtractableImage(entry, out int w, out int h))
        {
            return (false, "this sheet has no viewable pixel data.");
        }
        var f = sheet.Frames[index];
        if (f.W == 0 || f.H == 0)
        {
            return (false, $"frame {index} has zero size.");
        }
        if (!TryReadPayload(entry, out byte[] raw, out string readError))
        {
            return (false, readError);
        }
        byte[] crop;
        try { crop = SheetMath.CropFrameRgba(raw, w, h, f); }
        catch (System.Exception ex) { return (false, $"Copy failed: {ex.Message}"); }
        return await PutImageOnClipboard(crop, f.W, f.H) is { } err
            ? (false, $"Copy failed: {err}")
            : (true, $"Copied frame {index} of {entry.Path} ({f.W}x{f.H}) to the clipboard as an image.");
    }

    // Copies the frame table as JSON text (FramesToJson, the export_frames_json shape). Explicit only:
    // a plain Copy never carries frame data.
    private async Task<(bool Ok, string Msg)> CopyFramesJsonToClipboardCore(Entry entry)
    {
        if (entry.Sheet is not { Frames.Count: > 0 } sheet)
        {
            return (false, $"{entry.Path} has no frames.");
        }
        return await PutTextOnClipboard(FramesToJson(sheet)) is { } err
            ? (false, $"Copy failed: {err}")
            : (true, $"Copied the frame data of {entry.Path} ({sheet.Frames.Count} frames) to the clipboard.");
    }

    // What the clipboard holds now (formats, text, bitmap size + RGBA hash), for verification.
    private Task<ClipboardContent> ReadClipboardCore() => ClipboardImage.ReadAsync(ClipboardOwnerHandle);

    // Menu / shortcut wrappers: run the core and leave its message in the status bar.
    private async void CopyEntry(Entry entry) => await ShowCopyResult(CopyEntryToClipboardCore(entry));

    private async void CopyFrame(Entry entry, int index) => await ShowCopyResult(CopyFrameToClipboardCore(entry, index));

    private async void CopyFramesJson(Entry entry) => await ShowCopyResult(CopyFramesJsonToClipboardCore(entry));

    private async Task ShowCopyResult(Task<(bool Ok, string Msg)> copy)
    {
        try
        {
            StatusText.Text = (await copy).Msg;
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Copy failed: {ex.Message}";
        }
    }

    // Ctrl+C outside a text input: the explorer copies its selected entry (or frame node); the viewer
    // copies the canvas' selected frame, or the entry on screen when no frame is selected. Returns
    // false when the key is not ours (a text box or editor has focus, or nothing is selected), so a
    // text control's own copy is never taken over.
    private bool HandleCopyShortcut()
    {
        if (FocusManager?.GetFocusedElement() is not Visual focused)
        {
            return false;
        }
        var chain = Avalonia.VisualTree.VisualExtensions.GetSelfAndVisualAncestors(focused).ToList();
        if (chain.Any(v => v is TextBox or AvaloniaEdit.TextEditor or AvaloniaEdit.Editing.TextArea))
        {
            return false;
        }
        if (chain.Contains(Explorer))
        {
            if (Explorer.SelectedItem is TreeNode { Entry: { } entry } node && !node.IsManifest)
            {
                if (node.IsFrame)
                {
                    CopyFrame(entry, node.FrameIndex);
                }
                else
                {
                    CopyEntry(entry);
                }
                return true;
            }
            return false;
        }
        if (chain.Contains(ViewerHost) && _currentEntry is { } current)
        {
            int sel = _currentCanvas?.SelectedIndex ?? -1;
            if (sel >= 0 && current.Sheet is { } sheet && sel < sheet.Frames.Count)
            {
                CopyFrame(current, sel);
            }
            else
            {
                CopyEntry(current);
            }
            return true;
        }
        return false;
    }
}
