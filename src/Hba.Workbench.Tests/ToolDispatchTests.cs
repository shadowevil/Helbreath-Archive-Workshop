using System.Text.Json;
using Xunit;

namespace Hba.Workbench.Tests;

public sealed class ToolDispatchTests
{
    private static ToolDef Tool(Func<JsonElement, Task<ToolResult>> handler) =>
        new("t", "d", new { type = "object" }, IntegrationMode.Observe, handler);

    [Fact]
    public async Task Thrown_handler_exception_returns_ok_false_json_with_isError()
    {
        var r = await McpServer.RunTool(
            Tool(_ => throw new InvalidOperationException("content hash mismatch for 'a/b'")), default);

        Assert.True(r.IsError);
        var text = JsonSerializer.Serialize(r.Content[0]);
        using var outer = JsonDocument.Parse(text);
        using var body = JsonDocument.Parse(outer.RootElement.GetProperty("text").GetString()!);
        Assert.False(body.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("content hash mismatch for 'a/b'", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Normal_result_passes_through()
    {
        var ok = ToolResult.Text("hi");
        var r = await McpServer.RunTool(Tool(_ => Task.FromResult(ok)), default);
        Assert.Same(ok, r);
    }
}
