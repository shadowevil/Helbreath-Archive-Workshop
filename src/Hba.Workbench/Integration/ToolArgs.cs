using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Hba.Workbench;

// A tool argument of the wrong type or out of range. The dispatcher turns it into {ok:false,error}
// with the message as written here, so no raw .NET text reaches a caller (WB-0054).
public sealed class ToolArgException : Exception
{
    public ToolArgException(string message) : base(message) { }
}

// The one place tool arguments are parsed, so every tool refuses a wrong-typed or out-of-range value
// the same way, naming the argument. An absent argument (or JSON null) is "not given" and yields null /
// empty; anything present must have the right type and range or ToolArgException is thrown.
public static class ToolArgs
{
    private static bool TryGet(JsonElement a, string name, out JsonElement v)
    {
        v = default;
        return a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out v) && v.ValueKind != JsonValueKind.Null
               && v.ValueKind != JsonValueKind.Undefined;
    }

    private static string Kind(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => $"the string \"{Clip(v.GetString())}\"",
        JsonValueKind.Number => $"the number {v.GetRawText()}",
        JsonValueKind.True or JsonValueKind.False => $"the boolean {v.GetRawText()}",
        JsonValueKind.Array => "an array",
        JsonValueKind.Object => "an object",
        _ => "an unusable value",
    };

    private static string Clip(string? s) => s is null ? "" : s.Length <= 40 ? s : s[..40] + "...";

    public static string? Str(JsonElement a, string name)
    {
        if (!TryGet(a, name, out var v))
        {
            return null;
        }
        return v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : throw new ToolArgException($"'{name}' must be a string (got {Kind(v)}).");
    }

    public static bool? Bool(JsonElement a, string name)
    {
        if (!TryGet(a, name, out var v))
        {
            return null;
        }
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : throw new ToolArgException($"'{name}' must be true or false (got {Kind(v)}).");
    }

    public static double? Num(JsonElement a, string name)
    {
        if (!TryGet(a, name, out var v))
        {
            return null;
        }
        return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d
            : throw new ToolArgException($"'{name}' must be a number (got {Kind(v)}).");
    }

    // An integer in [min, max]. A number written with a decimal point but integral (80.0) is accepted;
    // a fractional one, a string, an array or anything else is refused.
    public static int? Int(JsonElement a, string name, int min = int.MinValue, int max = int.MaxValue)
    {
        if (!TryGet(a, name, out var v))
        {
            return null;
        }
        return IntOf(v, name, min, max);
    }

    private static int IntOf(JsonElement v, string name, int min, int max)
    {
        long value;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l))
        {
            value = l;
        }
        else if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && d == Math.Floor(d) && Math.Abs(d) < 9e15)
        {
            value = (long)d;
        }
        else
        {
            throw new ToolArgException($"'{name}' must be an integer (got {Kind(v)}).");
        }
        if (value < min || value > max)
        {
            string range = min == int.MinValue && max == int.MaxValue ? "a 32-bit integer"
                : max == int.MaxValue ? $"an integer of at least {min}"
                : min == int.MinValue ? $"an integer of at most {max}"
                : $"an integer between {min} and {max}";
            throw new ToolArgException($"'{name}' must be {range} (got {value}).");
        }
        return (int)value;
    }

    // An array of integers; absent gives an empty array. A non-array or any non-integer item is refused,
    // naming the item's position.
    public static int[] IntArray(JsonElement a, string name)
    {
        if (!TryGet(a, name, out var v))
        {
            return Array.Empty<int>();
        }
        if (v.ValueKind != JsonValueKind.Array)
        {
            throw new ToolArgException($"'{name}' must be an array of integers (got {Kind(v)}).");
        }
        var list = new List<int>();
        int i = 0;
        foreach (var el in v.EnumerateArray())
        {
            list.Add(IntOf(el, $"{name}[{i}]", int.MinValue, int.MaxValue));
            i++;
        }
        return list.ToArray();
    }
}
