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
            "Health check: confirms the Hba.Workbench integration is reachable and reports its version and current permission mode. If the Workbench is not running nothing is listening, so the CLIENT reports a refused connection (ECONNREFUSED) or 'MCP server hba-workbench is not connected' before any Workbench code runs: that means 'not running', not a fault. Start it with helbreath_archive_workbench.exe --mcp (single-instance: a second launch forwards to the running one).",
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
            "Capture a PNG of one or more application windows. 'target' picks what to capture: 'main' (default), 'animation', 'all', or a case-insensitive window-title substring. Spawned windows (e.g. the animation preview) are captured individually, even when occluded. By default the PNGs come back as inline image blocks; pass 'destFile' to WRITE them to disk instead and get back {ok, files:[{path,width,height}]} - far cheaper when you only want to save or post-process the capture. With multiple windows and a destFile, later files get a _2, _3 ... suffix.",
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
                    destFile = new
                    {
                        type = "string",
                        description = "Absolute .png path to write to (Full mode); missing parent folders are created. Omit to receive inline image blocks instead.",
                    },
                },
            },
            IntegrationMode.Observe,
            async args =>
            {
                string? target = Str(args, "target");
                string? destFile = Str(args, "destFile");
                // Every mode and argument check runs BEFORE the capture, so a refused call does no
                // capture work (WB-0033).
                if (destFile is not null)
                {
                    // Writing to a caller-named path is a disk write, and Observe promises none:
                    // an unvalidated path here would let a read-only session truncate any file on
                    // the machine (including an open .hba) with PNG bytes. Same gate the force
                    // options on reload_archive / quit use.
                    if (Mode != IntegrationMode.Full)
                    {
                        return ToolResult.Err("destFile writes to disk, which requires Full mode; omit it to receive the PNG inline in Observe.");
                    }
                    // Refuse anything that is not a .png: the overwhelmingly likely cause of a
                    // non-image extension here is a mistyped path, and this call truncates.
                    if (!destFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        return ToolResult.Err($"destFile must end in .png (got '{destFile}') - refusing to overwrite it.");
                    }
                    // Absolute, valid path required; missing parent folders are created (WB-0031).
                    if (DestPath.PrepareFile(destFile, "destFile") is { } badDest)
                    {
                        return ToolResult.Err(badDest);
                    }
                }
                var shot = await _host.ScreenshotAsync(target);
                if (destFile is not null)
                {
                    if (shot.Images.Count == 0)
                    {
                        return ToolResult.Err($"No window matched '{target}'.");
                    }
                    var written = new List<object>();
                    try
                    {
                        for (int i = 0; i < shot.Images.Count; i++)
                        {
                            var img = shot.Images[i];
                            string path = i == 0
                                ? destFile
                                : System.IO.Path.Combine(
                                    System.IO.Path.GetDirectoryName(destFile) ?? ".",
                                    System.IO.Path.GetFileNameWithoutExtension(destFile) + "_" + (i + 1) + System.IO.Path.GetExtension(destFile));
                            System.IO.File.WriteAllBytes(path, Convert.FromBase64String(img.Base64Png));
                            written.Add(new { path = System.IO.Path.GetFullPath(path), width = img.Width, height = img.Height, title = img.Title });
                        }
                    }
                    catch (Exception ex) { return ToolResult.Err($"could not write screenshot: {ex.Message}"); }
                    return ToolResult.Json(new { ok = true, files = written });
                }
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

        // Serializes an ActionResult as the tool result. ONE failure shape across the whole surface:
        // success is {ok:true, message}, failure is {ok:false, error} with isError set - so a caller
        // reads .error on every failure path rather than guessing which field holds the reason.
        static ToolResult AsResult(ActionResult r) =>
            r.Ok
                ? ToolResult.Json(new { ok = true, message = r.Message })
                : ToolResult.Err(r.Message);

        _registry.Register(new ToolDef(
            "list_entries",
            "List entries: path, type, sizes, on-disk flags, and image/sheet dimensions (no payload is decoded). 'archive' picks ONE open archive by full path or base name; OMIT it to list EVERY open archive, each entry then carrying an 'archive' field (that archive's full path, the value to pass back as 'archive' to other tools). 'prefix' keeps only a folder (e.g. 'sprites' or 'sprites/'); 'offset' and 'limit' page the result. With none of prefix/offset/limit the reply is the bare entry array; with any of them it is {total, offset, count, entries} where total is the match count after the prefix filter, so a client pages until offset+count >= total. Set includeFrames=true to also return every spritesheet's FULL frame table (index/x/y/w/h/pivotX/pivotY) in the same call - that audits a whole archive's pivots in one request instead of a get_frames per sheet. Frame tables live in the directory, so this still decodes no pixels.",
            new
            {
                type = "object",
                properties = new
                {
                    archive = new { type = "string", description = "Full path or base name of ONE open archive; omit to list every open archive (entries are then tagged with their archive)." },
                    includeFrames = new { type = "boolean", description = "Include each spritesheet's full frame table (default false)." },
                    prefix = new { type = "string", description = "Folder prefix filter, e.g. 'sprites' or 'sprites/'; only entries under it are listed." },
                    offset = new { type = "integer", description = "Entries to skip after filtering (default 0); switches the reply to the {total, offset, count, entries} form." },
                    limit = new { type = "integer", description = "Maximum entries to return (default: all); switches the reply to the {total, offset, count, entries} form." },
                },
            },
            IntegrationMode.Observe,
            async a =>
            {
                int? offset = Int(a, "offset", 0);
                int? limit = Int(a, "limit", 0);
                string? prefix = Str(a, "prefix");
                if (offset is < 0 || limit is < 0)
                {
                    return ToolResult.Err("'offset' and 'limit' must not be negative.");
                }
                var r = await _host.ListEntriesAsync(Str(a, "archive"), Bool(a, "includeFrames") ?? false, offset ?? 0, limit, prefix);
                if (!r.Ok)
                {
                    return ToolResult.Err(r.Error ?? "list_entries failed.");
                }
                bool paged = offset is not null || limit is not null || !string.IsNullOrEmpty(prefix);
                return paged
                    ? ToolResult.Json(new { total = r.Total, offset = offset ?? 0, count = r.Entries.Count, entries = r.Entries })
                    : ToolResult.Json(r.Entries);
            }));

        _registry.Register(new ToolDef(
            "get_entry",
            "Get one entry's details by full archive path. A whiteout entry (type Whiteout) answers ok with a 'note' and no text, frames or audio: it hides that path in lower layers and has no content. 'archive' (full path or base name) picks the archive; without it the path must exist in exactly one open archive, else the call is refused naming them. Set includeText=true to also return decoded text for data/json entries: at most 'maxChars' (default 200000) UTF-16 characters starting at 'offset' (default 0), with 'truncated' (text remains after this slice), 'totalChars', 'textOffset' and, when truncated, 'nextOffset' to resume from. Read a long text by repeating with offset=nextOffset. The text carries no in-band marker. Spritesheet entries include their frame table.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "The entry path inside the archive (e.g. 'sprites/hero.spr')." }, archive = ArchiveProp,
                    includeText = new { type = "boolean", description = "Include decoded text for data/json entries." },
                    offset = new { type = "integer", description = "First character of the text to return (default 0); needs includeText." },
                    maxChars = new { type = "integer", description = "Maximum characters to return (default 200000); needs includeText." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                if (path is null) return ToolResult.Err("'path' is required.");
                int offset = Int(a, "offset", 0) ?? 0;
                int maxChars = Int(a, "maxChars", 1) ?? TextWindow.DefaultMaxChars;
                if (offset < 0 || maxChars < 1)
                {
                    return ToolResult.Err("'offset' must not be negative and 'maxChars' must be at least 1.");
                }
                var r = await _host.GetEntryAsync(path, Bool(a, "includeText") ?? false, Str(a, "archive"), offset, maxChars);
                return r.Detail is null ? ToolResult.Err(r.Error ?? $"no entry found at '{path}'.") : ToolResult.Json(r.Detail);
            }));

        _registry.Register(new ToolDef(
            "get_frames",
            "Return the frame table (index, x, y, w, h, pivotX, pivotY) of a spritesheet. 'path' selects the sheet; omit to use the entry currently on screen. PIVOT CONVENTION: a pivot is the signed offset from the draw anchor to the frame's TOP-LEFT, screen-Y down - the consumer blits at dest = anchor + pivot, so 'above the anchor' is negative. A missing entry or a non-spritesheet returns {ok:false, error} with the isError flag, never a bare null. To read every sheet at once, use list_entries includeFrames:true.",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp } },
            IntegrationMode.Observe,
            async a =>
            {
                var r = await _host.GetFramesAsync(Str(a, "path"), Str(a, "archive"));
                return r.Ok
                    ? ToolResult.Json(r.Frames ?? (object)Array.Empty<FrameInfo>())
                    : ToolResult.Err(r.Error ?? "no frames.");
            }));

        _registry.Register(new ToolDef(
            "open_archive",
            "Open a .hba archive from disk and add it to the workbench - this is how Claude opens files instead of the user. 'path' is an absolute path; Without 'keyPath' an encrypted archive is opened with the first key in this instance's key store (list_keys; in memory, empty at start) that fits it. 'keyPath' (a 32-byte keyfile) tries only that key, and it joins the store only if it opens the archive. Never prompts: an encrypted archive with no stored key, or with no fitting key, is refused ({ok:false,error}) and nothing is added to the workbench or the store.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Absolute path to the .hba file." },
                    keyPath = new { type = "string", description = "Path to a 32-byte keyfile. Omit it for a plain archive, or to try the stored keys. With it only this key is tried: a wrong key is refused (ok:false), not opened, and a key that opens the archive is added to the key store." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                if (path is null)
                {
                    return ToolResult.Err("'path' is required.");
                }
                var r = await _host.OpenArchiveAsync(path, Str(a, "keyPath"));
                if (r.Ok)
                {
                    return ToolResult.Json(new { ok = true, message = r.Message });
                }
                return r.PendingSaveFiles is { Count: > 0 } pending
                    ? ToolResult.ErrWith(r.Message, "pendingSaveFiles", pending)
                    : ToolResult.Err(r.Message);
            }));

        _registry.Register(new ToolDef(
            "close_archive",
            "Close an open archive by full path or base name. Refuses (no data loss) if the archive has unsaved changes, unless force:true (Full mode only) discards them.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Full path or base name of the open archive." },
                    force = new { type = "boolean", description = "Discard unsaved changes and close anyway (requires Full mode)." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                if (path is null)
                {
                    return ToolResult.Err("'path' is required.");
                }
                bool force = Bool(a, "force") ?? false;
                if (force && Mode != IntegrationMode.Full)
                {
                    return ToolResult.Err("force:true requires Full mode (it discards unsaved changes).");
                }
                return AsResult(await _host.CloseArchiveAsync(path, force));
            }));

        // --- key store: in memory for this Workbench instance, starts empty, never persisted. The
        // key bytes never appear in any result; the fingerprint stands in for them.
        _registry.Register(new ToolDef(
            "list_keys",
            "List the keys in this Workbench instance's key store: id (k1, k2, ...), name, fingerprint (first 16 hex chars of SHA-256 of the key, upper case), source (the keyfile path it was loaded from, or null) and usedBy (paths of the open archives it opened). The store is in memory only and starts empty in every instance. Key bytes are never returned.",
            EmptySchema,
            IntegrationMode.Observe,
            async _ => ToolResult.Json(new { keys = await _host.ListKeysAsync() })));

        _registry.Register(new ToolDef(
            "add_key",
            "Add a 32-byte keyfile to the key store without opening anything. open_archive without 'keyPath' then tries every stored key. Adding a key that is already stored returns the existing entry (added:false). Fails with {ok:false,error} if the file cannot be read or is not 32 bytes. The name defaults to the keyfile's file name.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Absolute path to a 32-byte keyfile." },
                    name = new { type = "string", description = "Optional label for the key (default: the keyfile's file name)." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                if (path is null)
                {
                    return ToolResult.Err("'path' is required.");
                }
                var r = await _host.AddKeyAsync(path, Str(a, "name"));
                return r.Ok
                    ? ToolResult.Json(new { ok = true, added = r.Added, message = r.Message, key = r.Key })
                    : ToolResult.Err(r.Message);
            }));

        _registry.Register(new ToolDef(
            "rename_key",
            "Rename a key in the key store (a label only; the key itself is unchanged). Fails if the id is unknown or the name is blank.",
            new
            {
                type = "object",
                properties = new
                {
                    id = new { type = "string", description = "Key id from list_keys, e.g. k1." },
                    name = new { type = "string", description = "The new name (not blank)." },
                },
                required = new[] { "id", "name" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? id = Str(a, "id");
                string? name = Str(a, "name");
                return id is null || name is null
                    ? ToolResult.Err("'id' and 'name' are required.")
                    : AsResult(await _host.RenameKeyAsync(id, name));
            }));

        _registry.Register(new ToolDef(
            "remove_key",
            "Remove a key from the key store. An open archive that the key opened keeps its own copy for saving, so removing a key never breaks an open archive; the key must be added again (add_key, or open_archive with keyPath) to open another archive with it.",
            new
            {
                type = "object",
                properties = new { id = new { type = "string", description = "Key id from list_keys, e.g. k1." } },
                required = new[] { "id" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? id = Str(a, "id");
                return id is null ? ToolResult.Err("'id' is required.") : AsResult(await _host.RemoveKeyAsync(id));
            }));

        _registry.Register(new ToolDef(
            "reload_archive",
            "Re-open an archive from disk, replacing the in-memory copy - the direct way to verify what a save actually wrote (the trailer is validated at open, and each entry's content hash as it decodes). Refuses if the archive has unsaved changes, unless force:true (Full mode only) discards them. 'archive' is a full path or base name; omit for the active one.",
            new
            {
                type = "object",
                properties = new
                {
                    archive = new { type = "string", description = "Full path or base name of the open archive; omit for the active one." },
                    force = new { type = "boolean", description = "Discard unsaved in-memory changes and reload anyway (requires Full mode)." },
                },
            },
            IntegrationMode.Observe,
            async a =>
            {
                bool force = Bool(a, "force") ?? false;
                if (force && Mode != IntegrationMode.Full)
                {
                    return ToolResult.Err("force:true requires Full mode (it discards unsaved changes).");
                }
                return AsResult(await _host.ReloadArchiveAsync(Str(a, "archive"), force));
            }));

        _registry.Register(new ToolDef(
            "finish_save",
            "Finish an interrupted save from the '.tmp' files it left behind (the refusal of open_archive lists them as pendingSaveFiles). 'path' is the archive's primary file or any file of the set (a part or a .tmp). Refused (ok:false) while that archive is open in the workbench: close it first. An encrypted set is tried against the stored keys; 'keyPath' (a 32-byte keyfile) tries that key. Reply: {ok, message, finished, reason, swapped, removed, detail}. ok:true with finished:false is a library refusal (reason e.g. CurrentSetVerifies or NoTmp: nothing needed finishing or the current files already verify); ok:false (isError) means it could not run (archive open, path not found, key unreadable) or errored (reason 'Error'). 'reason' is an EMPTY STRING when the save was finished (finished:true), so do not treat an empty reason as missing.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "The archive's primary .hba, or any file of the interrupted set (a part or a .tmp)." },
                    keyPath = new { type = "string", description = "Optional path to a 32-byte keyfile for an encrypted set; omit to try the stored keys." },
                },
                required = new[] { "path" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path");
                if (path is null)
                {
                    return ToolResult.Err("'path' is required.");
                }
                var r = await _host.FinishInterruptedSaveAsync(path, Str(a, "keyPath"));
                return r.Ok
                    ? ToolResult.Json(new { ok = true, message = r.Message, finished = r.Finished, reason = r.Reason, swapped = r.Swapped, removed = r.Removed, detail = r.Detail })
                    : ToolResult.ErrWith(r.Message, "reason", r.Reason);
            }));

        _registry.Register(new ToolDef(
            "quit",
            "Gracefully exit the app (the ONLY sanctioned way for automation to close it - never taskkill; a kill during a save can tear the file). Refuses while a save is writing to disk, and refuses on unsaved changes unless force:true (Full mode only) discards them. The reply is sent first; the window closes ~0.4s later and the MCP server goes down with it.",
            new
            {
                type = "object",
                properties = new
                {
                    force = new { type = "boolean", description = "Discard unsaved changes and quit anyway (requires Full mode)." },
                },
            },
            IntegrationMode.Observe,
            async a =>
            {
                bool force = Bool(a, "force") ?? false;
                if (force && Mode != IntegrationMode.Full)
                {
                    return ToolResult.Err("force:true requires Full mode (it discards unsaved changes).");
                }
                return AsResult(await _host.QuitAsync(force));
            }));

        _registry.Register(new ToolDef(
            "select_entry",
            "Select an entry in the explorer tree by full archive path, showing it in the viewer (image/sheet/text/audio/font) - exactly as if the user clicked it. If several open archives hold the path, pass 'archive' (full path or base name) or the call is refused naming them.",
            new { type = "object", properties = new { path = new { type = "string", description = "The entry path inside the archive." }, archive = ArchiveProp }, required = new[] { "path" } },
            IntegrationMode.Observe,
            async a =>
            {
                string? path = Str(a, "path");
                return path is null ? ToolResult.Err("'path' is required.") : AsResult(await _host.SelectEntryAsync(path, Str(a, "archive")));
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
            "Open the non-blocking animation preview for the spritesheet currently on screen (requires a sheet with frames and pixel data). Optional: backdrop (Dark/Light/Grey), speedMs (frame duration), play (start/pause), guides (measurement overlay: sprite-pixel grid + a crosshair through the pivot anchor - the impact column and ground line), onion (ghost the PREVIOUS frame under the current one - shows frame-to-frame change), trail (composite EVERY frame at its pivot at once - shows the whole motion path in one image, so a stutter or drift in the pivot sequence is obvious), referenceHeight (draw a character-scale reference: a ground line through the anchor plus a head line that many sprite-pixels above it, with the body band between - answers 'does the last frame clear the head'; 0 turns it off; the view expands to keep the figure visible).",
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
                    trail = new { type = "boolean", description = "Composite every frame at its pivot simultaneously (the whole motion path)." },
                    referenceHeight = new { type = "integer", description = "Character-scale reference height in sprite pixels above the anchor (e.g. 80 for a nominal body); 0 = off." },
                },
            },
            IntegrationMode.Observe,
            async a => AsResult(await _host.ViewAnimationAsync(Str(a, "backdrop"), Int(a, "speedMs", 5, 60000), Bool(a, "play"),
                Bool(a, "guides"), Bool(a, "onion"), Bool(a, "trail"), Int(a, "referenceHeight", 0, 4096)))));

        _registry.Register(new ToolDef(
            "animation_control",
            "Control the open animation preview window and step through frames manually. action = play, pause, close, next, prev, first, last, goto, guides_on, guides_off, onion_on, onion_off, trail_on, or trail_off. 'goto' needs a 'frame' index (0-based). Stepping (next/prev/first/last/goto) pauses playback so you can inspect a single frame; the reply reports the current frame. guides_on/guides_off toggle the measurement overlay (pixel grid + anchor crosshair); onion_on/onion_off toggle the previous-frame ghost; trail_on/trail_off toggle the all-frames composite that shows the entire motion path at once. Optional speedMs updates the frame duration. (referenceHeight is set via view_animation.)",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "play", "pause", "close", "next", "prev", "first", "last", "goto", "guides_on", "guides_off", "onion_on", "onion_off", "trail_on", "trail_off" } },
                    frame = new { type = "integer", description = "Target frame index for 'goto' (0-based)." },
                    speedMs = new { type = "integer", description = "Frame duration in milliseconds (5-60000)." },
                },
                required = new[] { "action" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                string? act = Str(a, "action");
                return act is null ? ToolResult.Err("'action' is required.") : AsResult(await _host.AnimationControlAsync(act, Int(a, "speedMs", 5, 60000), Int(a, "frame")));
            }));

        _registry.Register(new ToolDef(
            "audio_control",
            "Control the audio player of the CURRENT entry (the one select_entry or a tree click shows). action = play, pause, stop, seek, or state. 'seek' needs 'positionSec' (seconds, >= 0 and within the duration). 'state' only reports. Supports every format the player decodes (wav, mp3, ogg, flac, mp4/aac, wma and more). Reply: {ok, message, audio?: {path, format, sampleRate, channels, durationSec, positionSec, state: opening|playing|paused|stopped, error}}. While the decoder is still opening, 'state' answers ok with state 'opening'; play/pause/stop/seek refuse with: <path> is still opening; try again (the host waits up to 250 ms first, so small files answer at once). An Audio entry with an unknown codec id is named 'codec <n>' ('unknown audio' with no meta) and refuses with: cannot play codec <n>: the format is not recognised. 'state' is a query: on an entry that cannot be decoded it still answers ok:true and puts the reason in audio.error. 'seek' on a stopped or finished player leaves the state 'paused' at the new position. For play/pause/stop/seek every failure is {ok:false, error}: no entry selected, the entry is not audio, the format cannot be decoded (the error says why), an unknown action, or a missing or out-of-range positionSec.",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", @enum = AudioArgs.Actions },
                    positionSec = new { type = "number", minimum = 0, description = "Target position in seconds for 'seek' (>= 0, at most the duration)." },
                },
                required = new[] { "action" },
            },
            IntegrationMode.Observe,
            async a =>
            {
                var (act, err) = AudioArgs.Validate(Str(a, "action"), ToolArgs.Num(a, "positionSec"));
                if (act is null) return ToolResult.Err(err!);
                var r = await _host.AudioControlAsync(act, ToolArgs.Num(a, "positionSec"));
                if (!r.Ok) return ToolResult.Err(r.Message);
                return ToolResult.Json(new { ok = true, message = r.Message, audio = r.Status });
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
                int? x = Int(a, "x", 0, 65535); int? y = Int(a, "y", 0, 65535); int? w = Int(a, "w", 1, 65535); int? h = Int(a, "h", 1, 65535);
                if (x is null || y is null || w is null || h is null) return ToolResult.Err("x, y, w, h are required.");
                return AsResult(await _host.AddFrameAsync(x.Value, y.Value, w.Value, h.Value, Int(a, "pivotX", -32768, 32767), Int(a, "pivotY", -32768, 32767)));
            }));

        _registry.Register(new ToolDef(
            "update_frame",
            "Update fields of a frame (by index) on the current spritesheet. Any of x/y/w/h/pivotX/pivotY may be given; omitted fields are unchanged. PIVOT CONVENTION: a pivot is the signed offset from the draw anchor to the frame's TOP-LEFT, screen-Y down - the consumer blits at dest = anchor + pivot, so 'above the anchor' is negative. To set a whole animation's pivots as a motion path, use distribute_pivots instead of a call per frame.",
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
                    : AsResult(await _host.UpdateFrameAsync(i.Value, Int(a, "x", 0, 65535), Int(a, "y", 0, 65535), Int(a, "w", 0, 65535), Int(a, "h", 0, 65535), Int(a, "pivotX", -32768, 32767), Int(a, "pivotY", -32768, 32767)));
            }));

        _registry.Register(new ToolDef(
            "remove_frame",
            "Remove a frame (by index) from the current spritesheet.",
            new { type = "object", properties = new { index = new { type = "integer" } }, required = new[] { "index" } },
            IntegrationMode.Full,
            async a => { int? i = Int(a, "index"); return i is null ? ToolResult.Err("'index' is required.") : AsResult(await _host.RemoveFrameAsync(i.Value)); }));

        _registry.Register(new ToolDef(
            "center_pivot",
            "Snap a frame's pivot to its centre, i.e. (-W/2, -H/2). 'index' selects the frame; omit to use the selected one. PIVOT CONVENTION: the signed offset from the draw anchor to the frame's TOP-LEFT, screen-Y down (the consumer blits at dest = anchor + pivot). Half-pixels round to even, so an odd width like 23 gives -12.",
            new { type = "object", properties = new { index = new { type = "integer" } } },
            IntegrationMode.Full,
            async a => AsResult(await _host.CenterPivotAsync(Int(a, "index")))));

        _registry.Register(new ToolDef(
            "center_all_pivots",
            "Snap EVERY frame's pivot to its frame centre on a spritesheet (a batch of center_pivot, same (-W/2,-H/2) convention and the same half-to-even rounding). 'path' selects the sheet by full archive path; omit to use the entry on screen. PIVOT CONVENTION: the signed offset from the draw anchor to the frame's TOP-LEFT, screen-Y down (dest = anchor + pivot). For an animation that should TRAVEL rather than sit centred, use distribute_pivots. Marks the archive dirty (call save_archive to persist).",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp } },
            IntegrationMode.Full,
            async a => AsResult(await _host.CenterAllPivotsAsync(Str(a, "path"), Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "distribute_pivots",
            "Author a multi-frame animation's motion path in one call: spread the frames' pivots along a straight line so the effect travels smoothly. The line is walked by a REFERENCE POINT on each frame - its 'centre', 'bottom' or 'top' edge, chosen with 'anchor' - NOT by the raw pivot. That matters because the pivot is the frame's TOP-LEFT offset and these sheets are tight crops of varying size, so lerping the pivot directly makes a taller frame sit higher at the same intended position (the exact jitter this removes). "
            + "PER FRAME i of n: t = i/(n-1) (n=1 -> t=0); refY = fromY + (toY-fromY)*t; pivotY = round(refY - h*k) with k = 0.5 centre | 1.0 bottom | 0.0 top. "
            + "HORIZONTAL: 'centre' -> pivotX = -(w/2) per frame; 'constant' -> pivotX = constantX everywhere (needs constantX); 'keep' -> pivotX untouched. If fromX/toX are given they drive pivotX the same way (referenced to the frame's centre column) and 'horizontal' is ignored. "
            + "PIVOT CONVENTION: the signed offset from the draw anchor to the frame's TOP-LEFT, screen-Y down (dest = anchor + pivot), so ABOVE the anchor is NEGATIVE. ROUNDING: Math.Round half-to-even, identical to center_pivot (w=23 -> -12, w=45 -> -22). "
            + "EXAMPLES: a vortex rising from the caster's feet to above their head -> {anchor:'centre', fromY:2, toY:-65, horizontal:'centre'}; a plume growing upward from a fixed base -> {anchor:'bottom', fromY:0, toY:0, horizontal:'centre'} (every frame's BOTTOM edge pinned to the anchor regardless of height). "
            + "One undo step; returns the resulting frame table. Marks the archive dirty (call save_archive to persist).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Spritesheet entry path; omit for the entry on screen." }, archive = ArchiveProp,
                    anchor = new { type = "string", @enum = new[] { "centre", "bottom", "top" }, description = "Which point on each frame rides the line." },
                    fromY = new { type = "number", description = "That point's offset from the draw anchor on the FIRST frame (negative = above)." },
                    toY = new { type = "number", description = "Same for the LAST frame." },
                    horizontal = new { type = "string", @enum = new[] { "centre", "constant", "keep" }, description = "How pivotX is set (ignored when fromX/toX are given). Default centre." },
                    constantX = new { type = "integer", description = "Required when horizontal = 'constant'." },
                    fromX = new { type = "number", description = "Optional: also travel horizontally - the frame centre's offset on the first frame." },
                    toX = new { type = "number", description = "Optional: same for the last frame." },
                    easing = new { type = "string", @enum = new[] { "linear" }, description = "Interpolation (default linear)." },
                },
                required = new[] { "anchor", "fromY", "toY" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? anchor = Str(a, "anchor");
                if (anchor is null) return ToolResult.Err("'anchor' is required (centre, bottom, or top).");
                if (Num(a, "fromY") is not double fromY || Num(a, "toY") is not double toY)
                {
                    return ToolResult.Err("'fromY' and 'toY' are required (numbers).");
                }
                var r = await _host.DistributePivotsAsync(
                    Str(a, "path"), anchor, fromY, toY,
                    Str(a, "horizontal") ?? "centre", Int(a, "constantX", -32768, 32767),
                    Num(a, "fromX"), Num(a, "toX"), Str(a, "easing") ?? "linear", Str(a, "archive"));
                return r.Ok
                    ? ToolResult.Json(new { ok = true, message = r.Message, frames = r.Frames })
                    : ToolResult.Err(r.Error ?? "distribute_pivots failed.");
            }));

        _registry.Register(new ToolDef(
            "auto_rectangle",
            "Auto-detect frame rectangles from an image's pixels: every group of touching (8-connected) non-transparent pixels (alpha > 0) becomes a tight rectangle, then any rectangles whose areas overlap are merged into one enclosing rectangle. Frames are returned in reading order (top-to-bottom, then left-to-right) with pivot (0,0). 'path' selects the entry by full archive path; omit for the one on screen. A plain image entry is promoted to a spritesheet so the detected frames have a home (its pixels are unchanged); on an existing spritesheet detection is ADDITIVE: pixels already inside a frame are skipped and only newly found rectangles are appended. Marks the archive dirty (call save_archive to persist).",
            new { type = "object", properties = new { path = new { type = "string", description = "Image or spritesheet entry path; omit for the current entry." }, archive = ArchiveProp } },
            IntegrationMode.Full,
            async a => AsResult(await _host.AutoRectangleAsync(Str(a, "path"), Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "combine_frames",
            "Combine two or more frames of a spritesheet into one frame = their bounding-box union (the merged frame's pivot resets to 0,0). 'indices' lists the frames to merge; omit it to combine the canvas' current multi-selection (from select_frames / Ctrl+click). 'path' selects the sheet (omit for the entry on screen). Marks the archive dirty.",
            new
            {
                type = "object",
                properties = new
                {
                    indices = new { type = "array", items = new { type = "integer" }, description = "Frame indices to combine (2+); omit to use the current selection." },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
            },
            IntegrationMode.Full,
            async a => AsResult(await _host.CombineFramesAsync(IntArray(a, "indices"), Str(a, "path"), Str(a, "archive")))));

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
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
                required = new[] { "index", "to" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index"); int? t = Int(a, "to");
                return i is null || t is null ? ToolResult.Err("'index' and 'to' are required.") : AsResult(await _host.MoveFrameAsync(i.Value, t.Value, Str(a, "path"), Str(a, "archive")));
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
                    destFile = new { type = "string", description = "Required. Absolute output file path; missing parent folders are created." },
                    format = new { type = "string", @enum = new[] { "png", "webp" } },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
                required = new[] { "index", "destFile" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index"); string? df = Str(a, "destFile");
                return i is null || df is null ? ToolResult.Err("'index' and 'destFile' are required.") : AsResult(await _host.ExtractFrameAsync(i.Value, df, Str(a, "format"), Str(a, "path"), Str(a, "archive")));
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
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
                required = new[] { "index", "sourceFilePath" },
            },
            IntegrationMode.Full,
            async a =>
            {
                int? i = Int(a, "index"); string? sp = Str(a, "sourceFilePath");
                return i is null || sp is null ? ToolResult.Err("'index' and 'sourceFilePath' are required.") : AsResult(await _host.ReplaceFrameAsync(i.Value, sp, Str(a, "path"), Str(a, "archive")));
            }));

        _registry.Register(new ToolDef(
            "export_frames_json",
            "Write a spritesheet's frame table to a JSON file on disk: {sheetW, sheetH, frames:[{index,x,y,w,h,pivotX,pivotY}]}. Each frame carries the same 'index' field get_frames returns, so the two shapes are interchangeable and import_frames_json accepts either. 'path' selects the sheet; omit for the entry on screen. (To read the frames inline instead, use get_frames, or list_entries includeFrames:true for a whole archive.)",
            new { type = "object", properties = new { destFile = new { type = "string", description = "Required. Absolute output .json path; missing parent folders are created." }, path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp }, required = new[] { "destFile" } },
            IntegrationMode.Full,
            async a => { string? df = Str(a, "destFile"); return df is null ? ToolResult.Err("'destFile' is required.") : AsResult(await _host.ExportFramesJsonAsync(df, Str(a, "path"), Str(a, "archive"))); }));

        _registry.Register(new ToolDef(
            "import_frames_json",
            "Replace an entry's entire frame table, either from a JSON file ('sourceFilePath') or from an inline 'frames' array - pass one of the two; inline skips the temp-file round trip. Accepts {\"frames\":[...]} or a bare array of {x,y,w,h,pivotX,pivotY}; an 'index' field (as emitted by get_frames and export_frames_json) is ignored, so those shapes can be fed straight back in. Works on any image or spritesheet with viewable pixels; a plain image is promoted to a spritesheet so the imported frames have a home (undoable). 'path' selects the entry; omit for the one on screen. Marks the archive dirty.",
            new
            {
                type = "object",
                properties = new
                {
                    sourceFilePath = new { type = "string", description = "Absolute path of the frame-data .json (omit if passing 'frames')." },
                    frames = new
                    {
                        type = "array",
                        description = "Inline frame table; an alternative to sourceFilePath.",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                x = new { type = "integer" }, y = new { type = "integer" },
                                w = new { type = "integer" }, h = new { type = "integer" },
                                pivotX = new { type = "integer" }, pivotY = new { type = "integer" },
                            },
                        },
                    },
                    path = new { type = "string", description = "Image or spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? sp = Str(a, "sourceFilePath");
                if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("frames", out var framesArg) &&
                    framesArg.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                {
                    return ToolResult.Err($"'frames' must be an array of frame objects (got {framesArg.ValueKind.ToString().ToLowerInvariant()}).");
                }
                string? inline = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("frames", out var fr) && fr.ValueKind == JsonValueKind.Array
                    ? fr.GetRawText() : null;
                return sp is null && inline is null
                    ? ToolResult.Err("pass either 'frames' (inline array) or 'sourceFilePath'.")
                    : AsResult(await _host.ImportFramesJsonAsync(sp, inline, Str(a, "path"), Str(a, "archive")));
            }));

        _registry.Register(new ToolDef(
            "delete_all_frames",
            "Remove every frame rectangle from a spritesheet (the pixels are kept). 'path' selects the sheet; omit for the entry on screen. Marks the archive dirty.",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp } },
            IntegrationMode.Full,
            async a => AsResult(await _host.DeleteAllFramesAsync(Str(a, "path"), Str(a, "archive")))));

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
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
            },
            IntegrationMode.Full,
            async a => AsResult(await _host.ArrangeFramesAsync(
                Bool(a, "tight") ?? true, Int(a, "columns", 1), Int(a, "spacing", 0), Int(a, "margin", 0), Int(a, "maxWidth", 1), Int(a, "maxHeight", 1), Str(a, "path"), Str(a, "archive")))));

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
            "Replace the text content of a data/json entry (by full path). Marks the archive dirty. If several open archives hold the path, pass 'archive' (full path or base name) or the call is refused naming them.",
            new { type = "object", properties = new { path = new { type = "string" }, text = new { type = "string" }, archive = ArchiveProp }, required = new[] { "path", "text" } },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path"); string? text = Str(a, "text");
                return path is null || text is null ? ToolResult.Err("'path' and 'text' are required.") : AsResult(await _host.SetEntryTextAsync(path, text, Str(a, "archive")));
            }));

        _registry.Register(new ToolDef(
            "add_file",
            "Add a file from disk into an archive at entryPath (reads sourceFilePath). Known image files (png/webp/bmp/jpg/gif) are decoded to a straight-alpha RGBA Image entry so they render and can be sliced with auto_rectangle; other files are stored as raw Data. Optional 'framesJsonFile' (explicit; off by default) also gives the new image a frame table from a frame-data JSON, promoting it to a spritesheet; the JSON is parsed first and a bad file, or a non-image source, refuses the add with nothing changed. 'archive' picks which open archive; omit for the active one. Overwrites an existing entry at that path.",
            new
            {
                type = "object",
                properties = new
                {
                    entryPath = new { type = "string", description = "Destination path inside the archive." },
                    sourceFilePath = new { type = "string", description = "Absolute path of the file on disk to read." },
                    archive = new { type = "string", description = "Full path or base name of the target archive; omit for active." },
                    framesJsonFile = FramesJsonFileProp,
                },
                required = new[] { "entryPath", "sourceFilePath" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? ep = Str(a, "entryPath"); string? sp = Str(a, "sourceFilePath");
                return ep is null || sp is null ? ToolResult.Err("'entryPath' and 'sourceFilePath' are required.") : AsResult(await _host.AddFileAsync(ep, sp, Str(a, "archive"), Str(a, "framesJsonFile")));
            }));

        _registry.Register(new ToolDef(
            "replace_entry",
            "Replace an existing entry's content in place from a file on disk (images/spritesheets decode the file to RGBA and update dimensions; other types take the raw bytes). Undoable (one step). Optional 'framesJsonFile' also sets the frame table from a frame-data JSON (explicit; off by default, image/spritesheet entries only). If several open archives hold the path, pass 'archive' (full path or base name) or the call is refused naming them.",
            new { type = "object", properties = new { path = new { type = "string" }, sourceFilePath = new { type = "string" }, framesJsonFile = FramesJsonFileProp, archive = ArchiveProp }, required = new[] { "path", "sourceFilePath" } },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path"); string? sp = Str(a, "sourceFilePath");
                return path is null || sp is null ? ToolResult.Err("'path' and 'sourceFilePath' are required.") : AsResult(await _host.ReplaceEntryAsync(path, sp, Str(a, "archive"), Str(a, "framesJsonFile")));
            }));

        _registry.Register(new ToolDef(
            "rename_entry",
            "Rename/move an entry or a whole folder prefix (oldPath -> newPath). Marks the archive dirty. If several open archives hold the path, pass 'archive' (full path or base name) or the call is refused naming them.",
            new { type = "object", properties = new { oldPath = new { type = "string" }, newPath = new { type = "string" }, archive = ArchiveProp }, required = new[] { "oldPath", "newPath" } },
            IntegrationMode.Full,
            async a =>
            {
                string? op = Str(a, "oldPath"); string? np = Str(a, "newPath");
                return op is null || np is null ? ToolResult.Err("'oldPath' and 'newPath' are required.") : AsResult(await _host.RenameEntryAsync(op, np, Str(a, "archive")));
            }));

        _registry.Register(new ToolDef(
            "delete_entry",
            "Delete an entry, or a whole folder if the path is a folder prefix. No confirmation (Full mode is authorized). Marks the archive dirty. If several open archives hold the path, pass 'archive' (full path or base name) or the call is refused naming them.",
            new { type = "object", properties = new { path = new { type = "string" }, archive = ArchiveProp }, required = new[] { "path" } },
            IntegrationMode.Full,
            async a => { string? path = Str(a, "path"); return path is null ? ToolResult.Err("'path' is required.") : AsResult(await _host.DeleteEntryAsync(path, Str(a, "archive"))); }));

        _registry.Register(new ToolDef(
            "save_archive",
            "Durably write an archive to disk (the slow, real zstd save). Does not return until the bytes are flushed and atomically swapped over the old file - a kill at any point leaves the complete old or complete new file at that path, never a torn one. (Per file, and against process death, not power loss; a spanned archive commits one part at a time, but a mixed set is detected on read via per-entry content hashes, never silently served.) The result includes the number of entries written plus each written file's path, byte size, and sha256 RE-READ from disk as proof - assert on 'entries' to confirm an add/delete actually made it in, rather than trusting ok:true. Dirty clears only on success. 'archive' picks which open archive by full path or base name; omit for the active one. "
            + "By default a save COPIES unchanged entries as they are stored and compresses only new/changed ones (fast on a big archive). A save ALSO recompresses every entry when the compressionLevel setting differs from the level the archive was opened or last saved with (get_state archives[].baselineLevel vs settings.compressionLevel); recompress:true forces it. The result reports 'level' (the level used) and 'recompressed' (whether every entry was rewritten). "
            + "A save Hba.Core refuses because entries it must carry over are corrupt fails with ok:false and 'corruptEntries':[{path,error}] (sorted by path); the file on disk is unchanged and no .tmp remains. Remove or replace every listed entry, then save once.",
            new
            {
                type = "object",
                properties = new
                {
                    archive = new { type = "string" },
                    recompress = new { type = "boolean", description = "Rewrite every entry at the current compression level, even when nothing changed. Default false: unchanged entries are copied (but a changed compressionLevel setting recompresses anyway)." },
                },
            },
            IntegrationMode.Full,
            async a =>
            {
                var r = await _host.SaveAsync(Str(a, "archive"), Bool(a, "recompress") ?? false);
                if (r.Ok)
                {
                    return ToolResult.Json(new { ok = true, message = r.Message, entries = r.Entries, level = r.Level, recompressed = r.Recompressed, files = r.Files });
                }
                return r.CorruptEntries is { Count: > 0 } corrupt
                    ? ToolResult.ErrCorruptEntries(r.Message, corrupt)
                    : ToolResult.Err(r.Message);
            }));

        _registry.Register(new ToolDef(
            "extract_entry",
            "Extract one entry to a file on disk (pass 'archive' when several open archives hold the path). BOTH 'path' (the entry) and 'destFile' (the output) are required. Missing parent folders of destFile are created. Images/spritesheets are re-encoded (format inferred from destFile's extension, or 'format' png/webp); other types are written raw. Optional 'framesJson':true also writes the frame table beside the image as '<destFile minus extension>.frames.json' (the export_frames_json shape); the message says whether it was written, and a call for an entry with no frames is not an error.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Required. The entry path inside the archive (e.g. 'sprites/hero.spr')." }, archive = ArchiveProp,
                    destFile = new { type = "string", description = "Required. Absolute output file path; missing parent folders are created." },
                    format = new { type = "string", @enum = new[] { "png", "webp" } },
                    framesJson = FramesJsonFlagProp,
                },
                required = new[] { "path", "destFile" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? path = Str(a, "path"); string? df = Str(a, "destFile");
                return path is null || df is null ? ToolResult.Err("'path' and 'destFile' are required.") : AsResult(await _host.ExtractEntryAsync(path, df, Str(a, "format"), Str(a, "archive"), Bool(a, "framesJson") ?? false));
            }));

        _registry.Register(new ToolDef(
            "extract_all",
            "Extract an entire archive to a folder on disk (images re-encoded in the configured format). Whiteout entries have no content and are skipped (the message says how many). 'archive' picks which open archive; omit for the active one. The work runs off the UI thread so the app stays responsive, but the reply is still sent only when it finishes: a very large archive can outlast your client's tool timeout (the extract keeps going). Refused while a save of that archive is writing.",
            new { type = "object", properties = new { destDir = new { type = "string", description = "Required. Absolute output folder; created (with any missing parents) if absent." }, archive = new { type = "string" }, framesJson = FramesJsonFlagProp }, required = new[] { "destDir" } },
            IntegrationMode.Full,
            async a => { string? dd = Str(a, "destDir"); return dd is null ? ToolResult.Err("'destDir' is required.") : AsResult(await _host.ExtractAllAsync(Str(a, "archive"), dd, Bool(a, "framesJson") ?? false)); }));

        // --- clipboard (WB-0065) -------------------------------------------------------------
        // Full mode: these write (and get_clipboard reads) the user's system clipboard, outside the app.
        _registry.Register(new ToolDef(
            "copy_entry",
            "Copy an entry to the system clipboard: an image or spritesheet as a bitmap (the whole sheet; no frame data), a text/data entry as text. Anything else is refused. 'path' selects the entry; omit for the one on screen. Overwrites the clipboard; the archive is untouched. Check the result with get_clipboard.",
            new { type = "object", properties = new { path = new { type = "string", description = "Entry path; omit for the current entry." }, archive = ArchiveProp } },
            IntegrationMode.Full,
            async a => AsResult(await _host.CopyEntryAsync(Str(a, "path"), Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "copy_frame",
            "Copy one spritesheet frame, cropped, to the system clipboard as a bitmap. 'index' is the frame; omit it to copy the frame selected on screen (refused when none is selected). 'path' selects the sheet; omit for the one on screen. Overwrites the clipboard; the archive is untouched. The bitmap's pixels match extract_frame's (compare via get_clipboard imageRgbaSha256).",
            new
            {
                type = "object",
                properties = new
                {
                    index = new { type = "integer", description = "Zero-based frame index; omit for the selected frame." },
                    path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp,
                },
            },
            IntegrationMode.Full,
            async a => AsResult(await _host.CopyFrameAsync(Int(a, "index", 0), Str(a, "path"), Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "copy_frames_json",
            "Copy a spritesheet's frame table to the system clipboard as JSON text (the export_frames_json shape). Refused when the entry has no frames. 'path' selects the sheet; omit for the one on screen. Overwrites the clipboard; the archive is untouched.",
            new { type = "object", properties = new { path = new { type = "string", description = "Spritesheet entry path; omit for the current entry." }, archive = ArchiveProp } },
            IntegrationMode.Full,
            async a => AsResult(await _host.CopyFramesJsonAsync(Str(a, "path"), Str(a, "archive")))));

        _registry.Register(new ToolDef(
            "get_clipboard",
            "Read back the system clipboard, to verify a copy_* call: {ok, formats:[clipboard format names], text, textTruncated, textWithheld, textLength, textSha256, imageWidth, imageHeight, imageRgbaSha256}. text is returned ONLY when the Workbench made the current clipboard content; if another app wrote it, text is absent (null fields are omitted from replies) and textWithheld is true (it may be a secret). textLength and textSha256 (lowercase hex SHA-256 of the UTF-8 text) are returned only for such Workbench-made text; for withheld text they are absent too, since a hash or length of a short password gives it away. Returned text is cut at 64 KiB (textTruncated:true). imageRgbaSha256 is the lowercase hex SHA-256 of the decoded straight-alpha RGBA bytes (row-major, no padding). Full mode because it reads the system clipboard (its text is withheld unless the Workbench copied it).",
            EmptySchema,
            IntegrationMode.Full,
            async _ =>
            {
                var c = await _host.GetClipboardAsync();
                return c.Ok ? ToolResult.Json(c) : ToolResult.Err(c.Error ?? "could not read the clipboard.");
            }));

        _registry.Register(new ToolDef(
            "set_split",
            "Set an open archive's split policy: 'partSizeMB' > 0 caps each saved file at that many MB (spilling into .hbap1 / .hbap2 ... parts); 0 writes a single file. The policy is pending (the archive is marked dirty) until save_archive writes it. Refused ({ok:false,error}) for a negative size, a size under 1 MB, or one below the smallest workable part size for the archive as it stands (the error names that minimum); a save checks again, since later edits can grow the directory. The global default is not changed. This is the action the 'too small' save refusal tells you to take with a larger size.",
            new
            {
                type = "object",
                properties = new
                {
                    archive = new { type = "string", description = "Full path or base name of the open archive." },
                    partSizeMB = new { type = "integer", description = "Part size in MB; 0 = a single file." },
                },
                required = new[] { "archive", "partSizeMB" },
            },
            IntegrationMode.Full,
            async a =>
            {
                string? archive = Str(a, "archive");
                int? mb = Int(a, "partSizeMB", 0, 1_000_000);
                return archive is null || mb is null
                    ? ToolResult.Err("'archive' and 'partSizeMB' are required.")
                    : AsResult(await _host.SetSplitAsync(archive, mb.Value));
            }));

        _registry.Register(new ToolDef(
            "set_setting",
            "Change a workbench setting. Keys: autoSave (true/false), compressionLevel (1-22: the zstd level for NEW and CHANGED entries on save; unchanged entries are copied as stored, so changing it makes the next save of each open archive recompress the whole archive - see get_state archives[].baselineLevel), extractImageFormat (png/webp), backdrop (Dark/Light/Grey).",
            new { type = "object", properties = new { key = new { type = "string" }, value = new { type = "string" } }, required = new[] { "key", "value" } },
            IntegrationMode.Full,
            async a =>
            {
                string? key = Str(a, "key"); string? value = Str(a, "value");
                return key is null || value is null ? ToolResult.Err("'key' and 'value' are required.") : AsResult(await _host.SetSettingAsync(key, value));
            }));
    }

    // Argument parsing lives in ToolArgs: a wrong-typed or out-of-range value throws ToolArgException,
    // which the dispatcher reports as {ok:false,error} naming the argument (WB-0054).
    private static string? Str(JsonElement a, string name) => ToolArgs.Str(a, name);

    private static double? Num(JsonElement a, string name) => ToolArgs.Num(a, name);

    private static int? Int(JsonElement a, string name, int min = int.MinValue, int max = int.MaxValue) =>
        ToolArgs.Int(a, name, min, max);

    private static int[] IntArray(JsonElement a, string name) => ToolArgs.IntArray(a, name);

    private static bool? Bool(JsonElement a, string name) => ToolArgs.Bool(a, name);

    private static readonly object EmptySchema = new { type = "object", properties = new { } };

    // Explicit frame-data options (WB-0065); both default off.
    private static readonly object FramesJsonFlagProp = new { type = "boolean", description = "Also write each framed image's frame table beside it as '<name>.frames.json' (default false)." };
    private static readonly object FramesJsonFileProp = new { type = "string", description = "Absolute path of a frame-data .json (export_frames_json shape, or a bare frames array); explicit and off by default. Parsed before anything changes." };

    // The optional 'archive' argument of every path-taking tool (WB-0049).
    private static readonly object ArchiveProp = new
    {
        type = "string",
        description = "Full path or base name of the open archive holding 'path'. Omit it when only one open archive has the path; if several do, the call is refused naming them.",
    };
}
