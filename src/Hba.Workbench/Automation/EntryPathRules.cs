using System;

namespace Hba.Workbench;

// Window-free rules for entry paths a tool is about to WRITE into an archive (a new name from
// rename_entry or add_file). Refuses rather than normalises, so what the caller asked for is exactly
// what is stored, and every refusal names the argument and what is wrong (WB-0053).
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
            if (char.IsControl(c))
            {
                return $"'{arg}' must not contain control characters.";
            }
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
        }
        return null;
    }

    // A path that must already exist (looked up, not written): only a blank one can be refused up front,
    // since an existing entry may carry any name an older archive gave it.
    public static string? CheckExisting(string? path, string arg) =>
        string.IsNullOrWhiteSpace(path) ? $"'{arg}' must not be blank." : null;
}
