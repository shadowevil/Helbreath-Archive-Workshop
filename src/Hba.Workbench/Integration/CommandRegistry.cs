using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Hba.Workbench;

// Permission level of the integration. Off = server stopped. Observe = read + navigate + screenshots.
// Full = content mutation / save / delete. Ordered so a tool's MinMode gates it.
public enum IntegrationMode
{
    Off = 0,
    Observe = 1,
    Full = 2,
}

// The result of a tool call: an MCP content array (text and/or image blocks) plus an error flag.
public sealed record ToolResult(IReadOnlyList<object> Content, bool IsError = false)
{
    public static ToolResult Text(string text) => new(new object[] { new { type = "text", text } });

    public static ToolResult Json(object data) =>
        new(new object[] { new { type = "text", text = JsonSerializer.Serialize(data, JsonOpts.Pretty) } });

    // An error result: isError=true so Claude sees the failure and can adjust. The body is JSON like
    // every other reply - a caller that parses tool output should never have to special-case errors
    // as bare prose (a script written against the success shape used to crash on the error shape).
    public static ToolResult Err(string message) =>
        new(new object[] { new { type = "text", text = JsonSerializer.Serialize(new { ok = false, error = message }, JsonOpts.Pretty) } }, true);

    // An error with extra named fields beside ok/error (e.g. open_archive's pendingSaveFiles).
    public static ToolResult ErrWith(string message, string extraName, object extraValue) =>
        new(new object[] { new { type = "text", text = JsonSerializer.Serialize(
            new Dictionary<string, object> { ["ok"] = false, ["error"] = message, [extraName] = extraValue }, JsonOpts.Pretty) } }, true);

    // A refused save: still {ok:false, error} with isError, plus the entries the library named as
    // corrupt as structured data, so a caller never has to parse them out of the prose.
    public static ToolResult ErrCorruptEntries(string message, IReadOnlyList<CorruptEntry> corruptEntries) =>
        new(new object[] { new { type = "text", text = JsonSerializer.Serialize(new { ok = false, error = message, corruptEntries }, JsonOpts.Pretty) } }, true);
}

// One registered tool: its MCP name/description/JSON-Schema, the minimum mode that unlocks it, and
// the handler (given the raw `arguments` element).
public sealed record ToolDef(
    string Name,
    string Description,
    object InputSchema,
    IntegrationMode MinMode,
    Func<JsonElement, Task<ToolResult>> Handler);

// The single source of truth for the tool surface: it both generates tools/list (mode-filtered) and
// dispatches tools/call. Adding a tool is one Register() call.
public sealed class CommandRegistry
{
    private readonly Dictionary<string, ToolDef> _tools = new(StringComparer.Ordinal);

    public void Register(ToolDef def) => _tools[def.Name] = def;

    public IReadOnlyList<ToolDef> ToolsFor(IntegrationMode mode) =>
        _tools.Values.Where(t => mode >= t.MinMode).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

    public ToolDef? Get(string name) => _tools.TryGetValue(name, out var d) ? d : null;
}
