using System.Text.Json;
using Xunit;

namespace Hba.Workbench.Tests;

// Argument validation (WB-0054) and new-entry-name rules (WB-0053).
public sealed class ToolValidationTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Refusal(Action act) => Assert.Throws<ToolArgException>(act).Message;

    // --- ToolArgs ---------------------------------------------------------------------

    [Theory]
    [InlineData("{\"w\":-5}", "'w'")]
    [InlineData("{\"w\":0}", "'w'")]
    [InlineData("{\"w\":70000}", "'w'")]
    [InlineData("{\"w\":\"abc\"}", "'w' must be an integer")]
    [InlineData("{\"w\":[1]}", "'w' must be an integer")]
    [InlineData("{\"w\":1.5}", "'w' must be an integer")]
    [InlineData("{\"w\":true}", "'w' must be an integer")]
    public void Frame_size_outside_1_to_65535_or_not_an_integer_is_refused_naming_the_argument(string json, string expected)
    {
        Assert.Contains(expected, Refusal(() => ToolArgs.Int(Args(json), "w", 1, 65535)));
    }

    [Fact]
    public void Valid_integers_pass_including_an_integral_decimal_and_the_range_ends()
    {
        Assert.Equal(1, ToolArgs.Int(Args("{\"w\":1}"), "w", 1, 65535));
        Assert.Equal(65535, ToolArgs.Int(Args("{\"w\":65535}"), "w", 1, 65535));
        Assert.Equal(80, ToolArgs.Int(Args("{\"w\":80.0}"), "w", 1, 65535));
    }

    [Fact]
    public void Absent_or_null_means_not_given()
    {
        Assert.Null(ToolArgs.Int(Args("{}"), "w", 1, 65535));
        Assert.Null(ToolArgs.Int(Args("{\"w\":null}"), "w", 1, 65535));
        Assert.Null(ToolArgs.Str(Args("{\"s\":null}"), "s"));
        Assert.Empty(ToolArgs.IntArray(Args("{}"), "indices"));
    }

    [Theory]
    [InlineData("{\"limit\":\"x\"}")]
    [InlineData("{\"limit\":-1}")]
    [InlineData("{\"limit\":2.5}")]
    public void Limit_must_be_an_integer_of_at_least_zero(string json)
    {
        Assert.Contains("'limit'", Refusal(() => ToolArgs.Int(Args(json), "limit", 0)));
    }

    [Fact]
    public void A_number_for_a_string_argument_is_refused_without_raw_dotnet_text()
    {
        string msg = Refusal(() => ToolArgs.Str(Args("{\"target\":5}"), "target"));
        Assert.Equal("'target' must be a string (got the number 5).", msg);
        Assert.DoesNotContain("System", msg);
        Assert.DoesNotContain("JsonElement", msg);
    }

    [Fact]
    public void A_bad_boolean_and_a_bad_number_are_refused()
    {
        Assert.Contains("'force' must be true or false", Refusal(() => ToolArgs.Bool(Args("{\"force\":\"yes\"}"), "force")));
        Assert.Contains("'fromY' must be a number", Refusal(() => ToolArgs.Num(Args("{\"fromY\":\"a\"}"), "fromY")));
    }

    [Theory]
    [InlineData("{\"indices\":\"nope\"}", "'indices' must be an array of integers")]
    [InlineData("{\"indices\":[1,\"a\",null]}", "'indices[1]' must be an integer")]
    [InlineData("{\"indices\":[1,2.5]}", "'indices[1]' must be an integer")]
    public void An_indices_array_with_a_bad_item_is_refused_naming_the_position(string json, string expected)
    {
        Assert.Contains(expected, Refusal(() => ToolArgs.IntArray(Args(json), "indices")));
    }

    [Fact]
    public void A_good_indices_array_passes()
    {
        Assert.Equal(new[] { 0, 3, 7 }, ToolArgs.IntArray(Args("{\"indices\":[0,3,7]}"), "indices"));
    }

    [Fact]
    public async Task The_dispatcher_turns_an_argument_error_into_ok_false_json()
    {
        var tool = new ToolDef("t", "d", new { type = "object" }, IntegrationMode.Observe,
            a => { ToolArgs.Int(a, "index"); return Task.FromResult(ToolResult.Text("ran")); });
        var r = await McpServer.RunTool(tool, Args("{\"index\":\"abc\"}"));

        Assert.True(r.IsError);
        using var outer = JsonDocument.Parse(JsonSerializer.Serialize(r.Content[0]));
        using var body = JsonDocument.Parse(outer.RootElement.GetProperty("text").GetString()!);
        Assert.False(body.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("'index' must be an integer", body.RootElement.GetProperty("error").GetString());
    }

    // --- EntryPathRules ----------------------------------------------------------------

    [Theory]
    [InlineData(null, "must not be blank")]
    [InlineData("", "must not be blank")]
    [InlineData("   ", "must not be blank")]
    [InlineData("/x", "must not start with '/'")]
    [InlineData("x/", "must not end with '/'")]
    [InlineData("../x", "'..' segment")]
    [InlineData("a/../b", "'..' segment")]
    [InlineData("./x", "'.' segment")]
    [InlineData("a//b", "empty folder name")]
    [InlineData("a\\b", "backslash")]
    [InlineData("C:x", "':'")]
    [InlineData("a/ b", "leading or trailing whitespace")]
    [InlineData("a/b ", "leading or trailing whitespace")]
    [InlineData("a/\tb", "control characters")]
    public void Bad_new_names_are_refused_naming_the_argument_and_the_problem(string? path, string expected)
    {
        string? err = EntryPathRules.CheckNewName(path, "newPath");
        Assert.NotNull(err);
        Assert.Contains("'newPath'", err);
        Assert.Contains(expected, err);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("sprites/effects/pet_sparkle")]
    [InlineData("data/file.name.json")]
    [InlineData("a b/c d")]
    public void Ordinary_names_are_accepted(string path)
    {
        Assert.Null(EntryPathRules.CheckNewName(path, "newPath"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void A_blank_lookup_path_is_refused_but_an_odd_existing_name_is_not(string? path)
    {
        Assert.Contains("must not be blank", EntryPathRules.CheckExisting(path, "path"));
        Assert.Null(EntryPathRules.CheckExisting("weird name /x", "path"));
    }
}
