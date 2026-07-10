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
            "Open the non-blocking animation preview for the spritesheet currently on screen (requires a sheet with frames and pixel data). Optional: backdrop (Dark/Light/Grey), speedMs (frame duration), play (start/pause), guides (show the measurement overlay: a sprite-pixel grid + a crosshair through the pivot anchor - the impact column and ground line - for pixel-perfect alignment checks).",
            new
            {
                type = "object",
                properties = new
                {
                    backdrop = new { type = "string", @enum = new[] { "Dark", "Light", "Grey" } },
                    speedMs = new { type = "integer", description = "Frame duration in milliseconds (5-60000)." },
                    play = new { type = "boolean", description = "Start playing (true) or open paused (false)." },
                    guides = new { type = "boolean", description = "Show the measurement overlay (pixel grid + anchor crosshair)." },
                },
            },
            IntegrationMode.Observe,
            async a => AsResult(await _host.ViewAnimationAsync(Str(a, "backdrop"), Int(a, "speedMs"), Bool(a, "play"), Bool(a, "guides")))));

        _registry.Register(new ToolDef(
            "animation_control",
            "Control the open animation preview window and step through frames manually. action = play, pause, close, next, prev, first, last, goto, guides_on, or guides_off. 'goto' needs a 'frame' index (0-based). Stepping (next/prev/first/last/goto) pauses playback so you can inspect a single frame; the reply reports the current frame. guides_on/guides_off toggle the measurement overlay (pixel grid + anchor crosshair). Optional speedMs updates the frame duration.",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "play", "pause", "close", "next", "prev", "first", "last", "goto", "guides_on", "guides_off" } },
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
            "Add a file from disk into an archive at entryPath (reads sourceFilePath). 'archive' picks which open archive; omit for the active one. Overwrites an existing entry at that path.",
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

    private static bool? Bool(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : null;

    private static readonly object EmptySchema = new { type = "object", properties = new { } };
}
