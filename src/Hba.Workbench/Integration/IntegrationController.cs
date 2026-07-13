using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace Hba.Workbench;

// Owns the lifecycle of the Claude Code integration: the MCP server, the current permission mode,
// the port and the token. Tools are registered once; tools/list and tools/call are filtered by the
// live mode. The UI calls SetMode; screenshots and state come from the injected IAutomationHost.
public sealed class IntegrationController : IDisposable
{
    private readonly IAutomationHost _host;
    private readonly CommandRegistry _registry = new();
    private readonly string _version;
    private McpServer? _server;

    public IntegrationMode Mode { get; private set; } = IntegrationMode.Off;
    public int Port { get; private set; }
    public string Token { get; private set; }
    public bool IsRunning => _server is not null;

    public event Action? Changed;
    public event Action<string>? Log;

    public IntegrationController(IAutomationHost host, int port, string token)
    {
        _host = host;
        Port = port;
        Token = token;
        _version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
        RegisterTools();
    }

    // The one-liner the user pastes into a terminal to register this app with Claude Code.
    public string ConnectCommand =>
        $"claude mcp add --transport http hba-workbench http://127.0.0.1:{Port}/mcp " +
        $"--header \"Authorization: Bearer {Token}\"";

    // A ready-to-paste project `.mcp.json` fragment. Once this is in a project's .mcp.json, Claude
    // Code auto-connects to the workbench whenever it is running (with the server enabled).
    public string McpJsonConfig => $$"""
        {
          "mcpServers": {
            "hba-workbench": {
              "type": "http",
              "url": "http://127.0.0.1:{{Port}}/mcp",
              "headers": { "Authorization": "Bearer {{Token}}" }
            }
          }
        }
        """;

    // Switch permission mode. Off stops the server; any other mode ensures it is running. Returns an
    // error string if the server could not start (e.g. the port is in use), otherwise null.
    public string? SetMode(IntegrationMode mode)
    {
        if (mode == IntegrationMode.Off)
        {
            Stop();
            return null;
        }

        if (_server is null)
        {
            try
            {
                var server = new McpServer(Port, Token, _registry, () => Mode, _version, s => Log?.Invoke(s));
                server.Start();
                _server = server;
            }
            catch (Exception ex)
            {
                Mode = IntegrationMode.Off;
                Changed?.Invoke();
                return ex.Message;
            }
        }

        Mode = mode;
        Log?.Invoke($"{mode} mode - http://127.0.0.1:{Port}/mcp");
        Changed?.Invoke();
        return null;
    }

    public void Stop()
    {
        if (_server is not null)
        {
            _server.Dispose();
            _server = null;
            Log?.Invoke("stopped");
        }
        Mode = IntegrationMode.Off;
        Changed?.Invoke();
    }

    public void Dispose() => Stop();

    private void RegisterTools()
    {
        _registry.Register(new ToolDef(
            "ping",
            "Health check: confirms the Hba.Workbench integration is reachable and reports its version and current permission mode.",
            EmptySchema,
            IntegrationMode.Observe,
            _ => Task.FromResult(ToolResult.Json(new
            {
                ok = true,
                app = "hba-workbench",
                version = _version,
                mode = Mode.ToString(),
            }))));

        _registry.Register(new ToolDef(
            "get_state",
            "Return a structured snapshot of the workbench: open archives (path, dirty flag, entry count), the active archive, the entry currently on screen and the selected frame, every open window, and current settings. This is the primary way to 'see' the app - call it before and after acting instead of relying on screenshots.",
            EmptySchema,
            IntegrationMode.Observe,
            async _ => ToolResult.Json(await _host.GetStateAsync())));

        _registry.Register(new ToolDef(
            "screenshot",
            "Capture a PNG of one or more application windows and return them as images. 'target' picks what to capture: 'main' (default), 'animation', 'all', or a case-insensitive window-title substring. Spawned windows (e.g. the animation preview) are captured individually, even when occluded.",
            new
            {
                type = "object",
                properties = new
                {
                    target = new
                    {
                        type = "string",
                        description = "'main' (default), 'animation', 'all', or a window-title substring.",
                    },
                },
            },
            IntegrationMode.Observe,
            async args =>
            {
                string? target = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("target", out var t)
                    ? t.GetString()
                    : null;
                var shot = await _host.ScreenshotAsync(target);
                var items = new List<object>
                {
                    new
                    {
                        type = "text",
                        text = shot.Images.Count == 0
                            ? $"No window matched '{target}'."
                            : $"Captured {shot.Images.Count} window(s): " +
                              string.Join(", ", shot.Images.Select(i => $"{i.Title} ({i.Width}x{i.Height})")),
                    },
                };
                items.AddRange(shot.Images.Select(i =>
                    (object)new { type = "image", data = i.Base64Png, mimeType = "image/png" }));
                return new ToolResult(items);
            }));

        // Serializes an ActionResult as the tool result, flagging isError when the action failed.
        static ToolResult AsResult(ActionResult r) =>
            new(new object[] { new { type = "text", text = JsonSerializer.Serialize(r, JsonOpts.Pretty) } }, !r.Ok);

        _registry.Register(new ToolDef(
            "list_entries",
            "List entries in an open archive: path, type, sizes, on-disk flags, and image/sheet dimensions (no payload is decoded). 'archive' picks which open archive by full path or base name; omit for the active one.",
            new { type = "object", properties = new { archive = new { type = "string", description = "Full path or base name of an open archive; omit for the active one." } } },
            IntegrationMode.Observe,
            async a => ToolResult.Json(await _host.ListEntriesAsync(Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "get_entry",
            "Get one entry's details by full archive path. Set includeText=true to also return decoded text for data/json entries (capped). Spritesheet entries include their frame table.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "The entry path inside the archive (e.g. 'sprites/hero.spr')." },
                    includeText = new { type = "boolean", description = "Include decoded text for data/json entries." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                if (path is null) return ToolResult.Err("'path' is required.");
                var detail = await _host.GetEntryAsync(path, Bool(a, "includeText") ?? false);
                return detail is null ? ToolResult.Err($"no entry found at '{path}'.") : ToolResult.Json(detail);
            }));

        _registry.Register(new ToolDef(
            "get_frames",
            "Return the frame table (index, x, y, w, h, pivotX, pivotY) of a spritesheet. 'path' selects the sheet; omit to use the entry currently on screen.",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." } } },
            IntegrationMode.Observe,
            async a =>
            {
                var frames = await _host.GetFramesAsync(Str(a, "path"));
                return frames is null ? ToolResult.Err("no spritesheet selected or found at that path.") : ToolResult.Json(frames);
            }));

        _registry.Register(new ToolDef(
            "open_archive",
            "Open a .hba archive from disk and add it to the workbench - this is how Claude opens files instead of the user. 'path' is an absolute path; 'keyPath' optionally points at a 32-byte keyfile for an encrypted archive.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Absolute path to the .hba file." },
                    keyPath = new { type = "string", description = "Optional path to a 32-byte keyfile for an encrypted archive." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                return path is null ? ToolResult.Err("'path' is required.") : AsResult(await _host.OpenArchiveAsync(path, Str(a, "keyPath")));
            }));

        _registry.Register(new ToolDef(
            "close_archive",
            "Close an open archive by full path or base name. Refuses (no data loss) if the archive has unsaved changes.",
            new { type = "object", properties = new { path = new { type = "string", description = "Full path or base name of the open archive." } }, required = new[] { "path" } },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                return path is null ? ToolResult.Err("'path' is required.") : AsResult(await _host.CloseArchiveAsync(path));
            }));

        _registry.Register(new ToolDef(
            "select_entry",
            "Select an entry in the explorer tree by full archive path, showing it in the viewer (image/sheet/text/audio/font) - exactly as if the user clicked it.",
            new { type = "object", properties = new { path = new { type = "string", description = "The entry path inside the archive." } }, required = new[] { "path" } },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                return path is null ? ToolResult.Err("'path' is required.") : AsResult(await _host.SelectEntryAsync(path));
            }));

        _registry.Register(new ToolDef(
            "select_frame",
            "Select a frame (by index) of the spritesheet currently on screen, highlighting it on the canvas and loading it into the frame editor.",
            new { type = "object", properties = new { index = new { type = "integer", description = "Zero-based frame index." } }, required = new[] { "index" } },
            IntegrationMode.Observe,
            async a =>
            {
                int? i = Int(a, "index");
                return i is null ? ToolResult.Err("'index' is required.") : AsResult(await _host.SelectFrameAsync(i.Value));
            }));

        _registry.Register(new ToolDef(
            "get_selection",
            "Return the frame indices currently selected on the spritesheet canvas (the multi-selection built via Ctrl+click or select_frames). Empty array when nothing is selected or no sheet is on screen.",
            EmptySchema,
            IntegrationMode.Observe,
            async _ => ToolResult.Json(await _host.GetSelectionAsync() ?? (IReadOnlyList<int>)System.Array.Empty<int>())));

        _registry.Register(new ToolDef(
            "select_frames",
            "Set the spritesheet canvas' multi-selection to the given frame indices - the programmatic equivalent of Ctrl+clicking each frame. The last index becomes the primary loaded into the frame editor. Pair with combine_frames (which combines the current selection when called with no indices).",
            new { type = "object", properties = new { indices = new { type = "array", items = new { type = "integer" }, description = "Frame indices to select." } }, required = new[] { "indices" } },
            IntegrationMode.Observe,
            async a => AsResult(await _host.SelectFramesAsync(IntArray(a, "indices")))));

        _registry.Register(new ToolDef(
            "set_theme",
            "Set the application theme: System, Light, or Dark.",
            new { type = "object", properties = new { mode = new { type = "string", @enum = new[] { "System", "Light", "Dark" } } }, required = new[] { "mode" } },
            IntegrationMode.Observe,
            async a =>
            {
                string? m = Str(a, "mode");
                return m is null ? ToolResult.Err("'mode' is required.") : AsResult(await _host.SetThemeAsync(m));
            }));

        _registry.Register(new ToolDef(
            "set_backdrop",
            "Set the image/sheet viewer backdrop: Dark, Light, or Grey.",
            new { type = "object", properties = new { mode = new { type = "string", @enum = new[] { "Dark", "Light", "Grey" } } }, required = new[] { "mode" } },
            IntegrationMode.Observe,
            async a =>
            {
                string? m = Str(a, "mode");
                return m is null ? ToolResult.Err("'mode' is required.") : AsResult(await _host.SetBackdropAsync(m));
            }));

        _registry.Register(new ToolDef(
            "view_animation",
            "Open the non-blocking animation preview for the spritesheet currently on screen (requires a sheet with frames and pixel data). Optional: backdrop (Dark/Light/Grey), speedMs (frame duration), play (start/pause), guides (show the measurement overlay: a sprite-pixel grid + a crosshair through the pivot anchor - the impact column and ground line - for pixel-perfect alignment checks), onion (onion-skin the previous frame faintly under the current one, so motion + pivot drift are visible).",
            new
            {
                type = "object",
                properties = new
                {
                    backdrop = new { type = "string", @enum = new[] { "Dark", "Light", "Grey" } },
                    speedMs = new { type = "integer", description = "Frame duration in milliseconds (5-60000)." },
                    play = new { type = "boolean", description = "Start playing (true) or open paused (false)." },
                    guides = new { type = "boolean", description = "Show the measurement overlay (pixel grid + anchor crosshair)." },
                    onion = new { type = "boolean", description = "Onion-skin the previous frame faintly under the current one." },
                },
            },
            IntegrationMode.Observe,
            async a => AsResult(await _host.ViewAnimationAsync(Str(a, "backdrop"), Int(a, "speedMs"), Bool(a, "play"), Bool(a, "guides"), Bool(a, "onion")))));

        _registry.Register(new ToolDef(
            "animation_control",
            "Control the open animation preview window and step through frames manually. action = play, pause, close, next, prev, first, last, goto, guides_on, guides_off, onion_on, or onion_off. 'goto' needs a 'frame' index (0-based). Stepping (next/prev/first/last/goto) pauses playback so you can inspect a single frame; the reply reports the current frame. guides_on/guides_off toggle the measurement overlay (pixel grid + anchor crosshair); onion_on/onion_off toggle the previous-frame onion-skin underlay. Optional speedMs updates the frame duration.",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "play", "pause", "close", "next", "prev", "first", "last", "goto", "guides_on", "guides_off", "onion_on", "onion_off" } },
                    frame = new { type = "integer", description = "Target frame index for 'goto' (0-based)." },
                    speedMs = new { type = "integer", description = "Frame duration in milliseconds (5-60000)." },
                },
                required = new[] { "action" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? act = Str(a, "action");
                return act is null ? ToolResult.Err("'action' is required.") : AsResult(await _host.AnimationControlAsync(act, Int(a, "speedMs"), Int(a, "frame")));
            }));

        // --- Full mode: content mutation (gated by IntegrationMode.Full) ------------------

        _registry.Register(new ToolDef(
            "add_frame",
            "Add a frame to the spritesheet currently on screen. Rect x/y/w/h in sheet pixels; pivotX/pivotY default to 0. Marks the archive dirty (call save_archive to persist).",
            new
            {
                type = "object",
                properties = new
                {
                    x = new { type = "integer" }, y = new { type = "integer" },
                    w = new { type = "integer" }, h = new { type = "integer" },
                    pivotX = new { type = "integer" }, pivotY = new { type = "integer" },
                },
                required = new[] { "x", "y", "w", "h" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? x = Int(a, "x"); int? y = Int(a, "y"); int? w = Int(a, "w"); int? h = Int(a, "h");
                if (x is null || y is null || w is null || h is null) return ToolResult.Err("x, y, w, h are required.");
                return AsResult(await _host.AddFrameAsync(x.Value, y.Value, w.Value, h.Value, Int(a, "pivotX"), Int(a, "pivotY")));
            }));

        _registry.Register(new ToolDef(
            "update_frame",
            "Update fields of a frame (by index) on the current spritesheet. Any of x/y/w/h/pivotX/pivotY may be given; omitted fields are unchanged.",
            new
            {
                type = "object",
                properties = new
                {
                    index = new { type = "integer" },
                    x = new { type = "integer" }, y = new { type = "integer" },
                    w = new { type = "integer" }, h = new { type = "integer" },
                    pivotX = new { type = "integer" }, pivotY = new { type = "integer" },
                },
                required = new[] { "index" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index");
                return i is null ? ToolResult.Err("'index' is required.")
                    : AsResult(await _host.UpdateFrameAsync(i.Value, Int(a, "x"), Int(a, "y"), Int(a, "w"), Int(a, "h"), Int(a, "pivotX"), Int(a, "pivotY")));
            }));

        _registry.Register(new ToolDef(
            "remove_frame",
            "Remove a frame (by index) from the current spritesheet.",
            new { type = "object", properties = new { index = new { type = "integer" } }, required = new[] { "index" } },
            IntegrationMode.Full,
            async a => { int? i = Int(a, "index"); return i is null ? ToolResult.Err("'index' is required.") : AsResult(await _host.RemoveFrameAsync(i.Value)); }));

        _registry.Register(new ToolDef(
            "center_pivot",
            "Snap a frame's pivot to its centre (matching the client's blit). 'index' selects the frame; omit to use the selected one.",
            new { type = "object", properties = new { index = new { type = "integer" } } },
            IntegrationMode.Full,
            async a => AsResult(await _host.CenterPivotAsync(Int(a, "index")))));

        _registry.Register(new ToolDef(
            "center_all_pivots",
            "Snap EVERY frame's pivot to its frame centre on a spritesheet (a batch of center_pivot, same -W/2,-H/2 convention). 'path' selects the sheet by full archive path; omit to use the entry on screen. Marks the archive dirty (call save_archive to persist).",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." } } },
            IntegrationMode.Full,
            async a => AsResult(await _host.CenterAllPivotsAsync(Str(a, "path")))));

        _registry.Register(new ToolDef(
            "auto_rectangle",
            "Auto-detect frame rectangles from an image's pixels: every group of touching (8-connected) non-transparent pixels (alpha > 0) becomes a tight rectangle, then any rectangles whose areas overlap are merged into one enclosing rectangle. Frames are returned in reading order (top-to-bottom, then left-to-right) with pivot (0,0). 'path' selects the entry by full archive path; omit for the one on screen. A plain image entry is promoted to a spritesheet so the detected frames have a home (its pixels are unchanged); an existing spritesheet's frames are replaced. Marks the archive dirty (call save_archive to persist).",
            new { type = "object", properties = new { path = new { type = "string", description = "Image or spritesheet entry path; omit for the current entry." } } },
            IntegrationMode.Full,
            async a => AsResult(await _host.AutoRectangleAsync(Str(a, "path")))));

        _registry.Register(new ToolDef(
            "combine_frames",
            "Combine two or more frames of a spritesheet into one frame = their bounding-box union (the merged frame's pivot resets to 0,0). 'indices' lists the frames to merge; omit it to combine the canvas' current multi-selection (from select_frames / Ctrl+click). 'path' selects the sheet (omit for the entry on screen). Marks the archive dirty.",
            new
            {
                type = "object",
                properties = new
                {
                    indices = new { type = "array", items = new { type = "integer" }, description = "Frame indices to combine (2+); omit to use the current selection." },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." },
                },
            },
            IntegrationMode.Full,
            async a => AsResult(await _host.CombineFramesAsync(IntArray(a, "indices"), Str(a, "path")))));

        _registry.Register(new ToolDef(
            "move_frame",
            "Reorder a frame within its spritesheet: move the frame at 'index' to position 'to' (both 0-based). Move up = to index-1, move down = to index+1, or jump to any absolute position (handy with many frames). 'path' selects the sheet; omit for the entry on screen. Marks the archive dirty.",
            new
            {
                type = "object",
                properties = new
                {
                    index = new { type = "integer", description = "Current 0-based index of the frame to move." },
                    to = new { type = "integer", description = "Target 0-based index." },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." },
                },
                required = new[] { "index", "to" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index"); int? t = Int(a, "to");
                return i is null || t is null ? ToolResult.Err("'index' and 'to' are required.") : AsResult(await _host.MoveFrameAsync(i.Value, t.Value, Str(a, "path")));
            }));

        _registry.Register(new ToolDef(
            "extract_frame",
            "Extract a single frame's pixels to an image file on disk (cropped from the sheet). 'index' is the frame; 'destFile' the output path (encoding from its extension, or 'format' png/webp). 'path' selects the sheet; omit for the entry on screen.",
            new
            {
                type = "object",
                properties = new
                {
                    index = new { type = "integer", description = "Zero-based frame index." },
                    destFile = new { type = "string", description = "Absolute output file path." },
                    format = new { type = "string", @enum = new[] { "png", "webp" } },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." },
                },
                required = new[] { "index", "destFile" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index"); string? df = Str(a, "destFile");
                return i is null || df is null ? ToolResult.Err("'index' and 'destFile' are required.") : AsResult(await _host.ExtractFrameAsync(i.Value, df, Str(a, "format"), Str(a, "path")));
            }));

        _registry.Register(new ToolDef(
            "replace_frame",
            "Replace a single frame's pixels from an image file on disk. The image MUST match the frame's exact width and height, or it is rejected (the frame table is unchanged - only those pixels). 'index' selects the frame, 'sourceFilePath' the image. 'path' selects the sheet; omit for the entry on screen. Marks the archive dirty.",
            new
            {
                type = "object",
                properties = new
                {
                    index = new { type = "integer", description = "Zero-based frame index." },
                    sourceFilePath = new { type = "string", description = "Absolute path of the replacement image (must equal the frame's WxH)." },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." },
                },
                required = new[] { "index", "sourceFilePath" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index"); string? sp = Str(a, "sourceFilePath");
                return i is null || sp is null ? ToolResult.Err("'index' and 'sourceFilePath' are required.") : AsResult(await _host.ReplaceFrameAsync(i.Value, sp, Str(a, "path")));
            }));

        _registry.Register(new ToolDef(
            "export_frames_json",
            "Write a spritesheet's frame table (sheet dimensions plus every frame's x/y/w/h/pivotX/pivotY) to a JSON file on disk. 'path' selects the sheet; omit for the entry on screen. (To read the frames inline instead, use get_frames.)",
            new { type = "object", properties = new { destFile = new { type = "string", description = "Absolute output .json path." }, path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." } }, required = new[] { "destFile" } },
            IntegrationMode.Full,
            async a => { string? df = Str(a, "destFile"); return df is null ? ToolResult.Err("'destFile' is required.") : AsResult(await _host.ExportFramesJsonAsync(df, Str(a, "path"))); }));

        _registry.Register(new ToolDef(
            "import_frames_json",
            "Replace an entry's entire frame table from a JSON file (accepts {\"frames\":[...]} or a bare array of {x,y,w,h,pivotX,pivotY}) - handy for bulk-editing frames externally. Works on any image or spritesheet with viewable pixels; a plain image is promoted to a spritesheet so the imported frames have a home (undoable). 'path' selects the entry; omit for the one on screen. Marks the archive dirty.",
            new { type = "object", properties = new { sourceFilePath = new { type = "string", description = "Absolute path of the frame-data .json." }, path = new { type = "string", description = "Image or spritesheet entry path; omit for the current entry." } }, required = new[] { "sourceFilePath" } },
            IntegrationMode.Full,
            async a => { string? sp = Str(a, "sourceFilePath"); return sp is null ? ToolResult.Err("'sourceFilePath' is required.") : AsResult(await _host.ImportFramesJsonAsync(sp, Str(a, "path"))); }));

        _registry.Register(new ToolDef(
            "delete_all_frames",
            "Remove every frame rectangle from a spritesheet (the pixels are kept). 'path' selects the sheet; omit for the entry on screen. Marks the archive dirty.",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." } } },
            IntegrationMode.Full,
            async a => AsResult(await _host.DeleteAllFramesAsync(Str(a, "path")))));

        _registry.Register(new ToolDef(
            "arrange_frames",
            "Compact a spritesheet: crop away everything outside the frames and repack the frame contents. 'tight' (default true) shelf-packs, wrapping at maxWidth; tight=false lays out a grid of 'columns' where each column's width and row's height is driven by the largest frame in it. Optional spacing, margin, maxWidth, maxHeight. 'path' selects the sheet; omit for the entry on screen. Replaces the pixels + frame table; marks the archive dirty.",
            new
            {
                type = "object",
                properties = new
                {
                    tight = new { type = "boolean", description = "Shelf-pack (true, default) vs grid (false)." },
                    columns = new { type = "integer", description = "Columns for grid mode (tight=false)." },
                    spacing = new { type = "integer", description = "Pixels between frames." },
                    margin = new { type = "integer", description = "Border pixels around the sheet." },
                    maxWidth = new { type = "integer", description = "Wrap width for tight mode." },
                    maxHeight = new { type = "integer", description = "Height cap (advisory)." },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." },
                },
            },
            IntegrationMode.Full,
            async a => AsResult(await _host.ArrangeFramesAsync(
                Bool(a, "tight") ?? true, Int(a, "columns"), Int(a, "spacing"), Int(a, "margin"), Int(a, "maxWidth"), Int(a, "maxHeight"), Str(a, "path")))));

        _registry.Register(new ToolDef(
            "undo",
            "Undo the last edit to the spritesheet/image currently on screen (frames, pivots, auto-rectangle, combine, arrange, delete-all, image->sheet promotion). Per-entry history.",
            EmptySchema,
            IntegrationMode.Full,
            async _ => AsResult(await _host.UndoAsync())));

        _registry.Register(new ToolDef(
            "redo",
            "Redo the last undone edit to the entry currently on screen.",
            EmptySchema,
            IntegrationMode.Full,
            async _ => AsResult(await _host.RedoAsync())));

        _registry.Register(new ToolDef(
            "set_entry_text",
            "Replace the text content of a data/json entry (by full path). Marks the archive dirty.",
            new { type = "object", properties = new { path = new { type = "string" }, text = new { type = "string" } }, required = new[] { "path", "text" } },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path"); string? text = Str(a, "text");
                return path is null || text is null ? ToolResult.Err("'path' and 'text' are required.") : AsResult(await _host.SetEntryTextAsync(path, text));
            }));

        _registry.Register(new ToolDef(
            "add_file",
            "Add a file from disk into an archive at entryPath (reads sourceFilePath). Known image files (png/webp/bmp/jpg/gif) are decoded to a straight-alpha RGBA Image entry so they render and can be sliced with auto_rectangle; other files are stored as raw Data. 'archive' picks which open archive; omit for the active one. Overwrites an existing entry at that path.",
            new
            {
                type = "object",
                properties = new
                {
                    entryPath = new { type = "string", description = "Destination path inside the archive." },
                    sourceFilePath = new { type = "string", description = "Absolute path of the file on disk to read." },
                    archive = new { type = "string", description = "Full path or base name of the target archive; omit for active." },
                },
                required = new[] { "entryPath", "sourceFilePath" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? ep = Str(a, "entryPath"); string? sp = Str(a, "sourceFilePath");
                return ep is null || sp is null ? ToolResult.Err("'entryPath' and 'sourceFilePath' are required.") : AsResult(await _host.AddFileAsync(ep, sp, Str(a, "archive")));
            }));

        _registry.Register(new ToolDef(
            "replace_entry",
            "Replace an existing entry's content in place from a file on disk (images/spritesheets decode the file to RGBA and update dimensions; other types take the raw bytes).",
            new { type = "object", properties = new { path = new { type = "string" }, sourceFilePath = new { type = "string" } }, required = new[] { "path", "sourceFilePath" } },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path"); string? sp = Str(a, "sourceFilePath");
                return path is null || sp is null ? ToolResult.Err("'path' and 'sourceFilePath' are required.") : AsResult(await _host.ReplaceEntryAsync(path, sp));
            }));

        _registry.Register(new ToolDef(
            "rename_entry",
            "Rename/move an entry or a whole folder prefix (oldPath -> newPath). Marks the archive dirty.",
            new { type = "object", properties = new { oldPath = new { type = "string" }, newPath = new { type = "string" } }, required = new[] { "oldPath", "newPath" } },
            IntegrationMode.Full,
            async a =>
            {
                string? op = Str(a, "oldPath"); string? np = Str(a, "newPath");
                return op is null || np is null ? ToolResult.Err("'oldPath' and 'newPath' are required.") : AsResult(await _host.RenameEntryAsync(op, np));
            }));

        _registry.Register(new ToolDef(
            "delete_entry",
            "Delete an entry, or a whole folder if the path is a folder prefix. No confirmation (Full mode is authorized). Marks the archive dirty.",
            new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" } },
            IntegrationMode.Full,
            async a => { string? path = Str(a, "path"); return path is null ? ToolResult.Err("'path' is required.") : AsResult(await _host.DeleteEntryAsync(path)); }));

        _registry.Register(new ToolDef(
            "save_archive",
            "Write an archive to disk (the slow, real zstd save). 'archive' picks which open archive by full path or base name; omit for the active one.",
            new { type = "object", properties = new { archive = new { type = "string" } } },
            IntegrationMode.Full,
            async a => AsResult(await _host.SaveAsync(Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "extract_entry",
            "Extract one entry to a file on disk. Images/spritesheets are re-encoded (format inferred from destFile's extension, or 'format' png/webp); other types are written raw.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string" },
                    destFile = new { type = "string", description = "Absolute output file path." },
                    format = new { type = "string", @enum = new[] { "png", "webp" } },
                },
                required = new[] { "path", "destFile" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path"); string? df = Str(a, "destFile");
                return path is null || df is null ? ToolResult.Err("'path' and 'destFile' are required.") : AsResult(await _host.ExtractEntryAsync(path, df, Str(a, "format")));
            }));

        _registry.Register(new ToolDef(
            "extract_all",
            "Extract an entire archive to a folder on disk (images re-encoded in the configured format). 'archive' picks which open archive; omit for the active one.",
            new { type = "object", properties = new { destDir = new { type = "string", description = "Absolute output folder." }, archive = new { type = "string" } }, required = new[] { "destDir" } },
            IntegrationMode.Full,
            async a => { string? dd = Str(a, "destDir"); return dd is null ? ToolResult.Err("'destDir' is required.") : AsResult(await _host.ExtractAllAsync(Str(a, "archive"), dd)); }));

        _registry.Register(new ToolDef(
            "set_setting",
            "Change a workbench setting. Keys: autoSave (true/false), compressionLevel (1-22), extractImageFormat (png/webp), backdrop (Dark/Light/Grey).",
            new { type = "object", properties = new { key = new { type = "string" }, value = new { type = "string" } }, required = new[] { "key", "value" } },
            IntegrationMode.Full,
            async a =>
            {
                string? key = Str(a, "key"); string? value = Str(a, "value");
                return key is null || value is null ? ToolResult.Err("'key' and 'value' are required.") : AsResult(await _host.SetSettingAsync(key, value));
            }));
    }

    private static string? Str(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int? Int(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i : null;

    private static int[] IntArray(JsonElement a, string name)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<int>();
        }
        var list = new List<int>();
        foreach (var el in v.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int i))
            {
                list.Add(i);
            }
        }
        return list.ToArray();
    }

    private static bool? Bool(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : null;

    private static readonly object EmptySchema = new { type = "object", properties = new { } };
}
