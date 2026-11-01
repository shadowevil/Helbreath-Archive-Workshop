using System;

namespace Hba.Workbench;

// Window-free rules for entry paths a tool is about to WRITE into an archive (a new name from
// rename_entry or add_file). Refuses rather than normalises, so what the caller asked for is exactly
// what is stored. It refuses everything Hba.Core's EntryPath refuses (spec sect. 6), plus, as a deliberate
// extra strictness, blank paths and leading or trailing whitespace in a segment. Every refusal names the argument and what is wrong (WB-0053).
public static class EntryPathRules
{
    // A new entry name or folder prefix. Returns the problem, or null when the path is acceptable.
    public static string? CheckNewName(string? path, string arg)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return $"'{arg}' must not be blank.";
        }
        if (path.IndexOf('\\') >= 0)
        {
            return $"'{arg}' ('{path}') must not contain a backslash; separate folders with '/'.";
        }
        if (path.IndexOf(':') >= 0)
        {
            return $"'{arg}' ('{path}') must not contain ':'.";
        }
        foreach (char c in path)
        {
            if (c < ' ' || c == '\u007f') // as Core: U+0000-U+001F and U+007F (C1 is accepted)
            {
                return $"'{arg}' must not contain control characters.";
            }
        }
        if (HasUnpairedSurrogate(path))
        {
            return $"'{arg}' must be valid UTF-8 (it holds an unpaired surrogate).";
        }
        if (path[0] == '/')
        {
            return $"'{arg}' ('{path}') must not start with '/'; entry paths are relative.";
        }
        if (path[^1] == '/')
        {
            return $"'{arg}' ('{path}') must not end with '/'.";
        }
        foreach (string segment in path.Split('/'))
        {
            if (segment.Length == 0)
            {
                return $"'{arg}' ('{path}') has an empty folder name (a '//').";
            }
            if (segment is "." or "..")
            {
                return $"'{arg}' ('{path}') must not contain a '{segment}' segment.";
            }
            if (segment.Trim().Length != segment.Length)
            {
                return $"'{arg}' ('{path}') has a folder or file name with leading or trailing whitespace.";
            }
            if (segment[^1] == '.')
            {
                return $"'{arg}' ('{path}') has a folder or file name ending in '.'.";
            }
            if (IsDeviceName(segment))
            {
                return $"'{arg}' ('{path}') has a folder or file name that is a reserved device name (CON, PRN, AUX, NUL, COM1-9, LPT1-9).";
            }
        }
        return null;
    }

    // CON, PRN, AUX, NUL, COM1-9, LPT1-9 and COM/LPT + superscript 1, 2 or 3, any case, alone or before
    // a '.' extension (as Hba.Core's EntryPath, HBA-0065). "console", "com10" and "a.b" are ordinary.
    private static bool IsDeviceName(string segment)
    {
        int dot = segment.IndexOf('.');
        string stem = dot < 0 ? segment : segment[..dot];
        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }
        if (stem.Length != 4)
        {
            return false;
        }
        char last = stem[3];
        bool port = (last >= '1' && last <= '9') || last == '¹' || last == '²' || last == '³';
        return port && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasUnpairedSurrogate(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(s[i]))
            {
                return true;
            }
        }
        return false;
    }

    // A path that must already exist (looked up, not written): only a blank one can be refused up front,
    // since an existing entry may carry any name an older archive gave it.
    public static string? CheckExisting(string? path, string arg) =>
        string.IsNullOrWhiteSpace(path) ? $"'{arg}' must not be blank." : null;
}
