using System;
using System.Collections.Generic;
using System.Linq;

namespace Hba.Workbench;

// The outcome of looking an entry path up across the open archives. Hit is the archive that holds it;
// Error is set when the lookup must be refused (the named archive is not open, or the path exists in
// several archives and none was named). Hit and Error both null means "no such entry anywhere".
public sealed record Resolution<T>(T? Hit, string? Error) where T : class;

// Window-free rules for which open archive a path-taking tool means (WB-0049).
public static class ArchiveResolver
{
    // The one matching rule for an 'archive' argument: the full path, the base name, or any spelling
    // that normalises (GetFullPath) to the full path - what open_archive stored. Case-insensitive.
    public static bool Matches(string archivePath, string baseName, string spec)
    {
        if (string.Equals(archivePath, spec, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(baseName, spec, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        try
        {
            return string.Equals(archivePath, System.IO.Path.GetFullPath(spec), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false; // not a usable path - the literal / base-name comparisons already ran
        }
    }

    // The one open archive an 'archive' spec names: an error when none matches, and an error listing
    // the full paths when several do (two archives with the same base name) - never the first of them.
    public static Resolution<T> Find<T>(
        IReadOnlyList<T> open, Func<T, string> pathOf, Func<T, string> baseNameOf, string spec) where T : class
    {
        var matches = open.Where(o => Matches(pathOf(o), baseNameOf(o), spec)).ToList();
        return matches.Count switch
        {
            0 => new Resolution<T>(null, $"no open archive matches '{spec}'."),
            1 => new Resolution<T>(matches[0], null),
            _ => new Resolution<T>(null,
                $"'{spec}' matches {matches.Count} open archives ({string.Join(", ", matches.Select(pathOf))}); pass the full path."),
        };
    }

    // With 'archive' named: that archive (first match, like save_archive), or an error when none matches;
    // the entry may or may not be in it (Hit is null then, with no error). Without it: the one archive
    // that has the entry; an error naming them all when several do (never a guess); null when none does.
    public static Resolution<T> Resolve<T>(
        IReadOnlyList<T> open, Func<T, string> pathOf, Func<T, string> baseNameOf,
        string entryPath, string? archive, Func<T, bool> has) where T : class
    {
        if (!string.IsNullOrEmpty(archive))
        {
            var found = Find(open, pathOf, baseNameOf, archive);
            if (found.Error is not null || found.Hit is null)
            {
                return found;
            }
            return new Resolution<T>(has(found.Hit) ? found.Hit : null, null);
        }

        var hits = open.Where(has).ToList();
        if (hits.Count <= 1)
        {
            return new Resolution<T>(hits.FirstOrDefault(), null);
        }
        // Base names read best; two archives with the same base name fall back to full paths.
        var names = hits.Select(baseNameOf).ToList();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
        {
            names = hits.Select(pathOf).ToList();
        }
        return new Resolution<T>(null,
            $"'{entryPath}' exists in {hits.Count} open archives ({string.Join(", ", names)}); pass 'archive' to choose one.");
    }
}

// Window-free paging and folder-prefix filtering for list_entries (WB-0048).
public static class EntryPaging
{
    // True when 'path' is the prefix itself or lies under it as a folder ("sprites" or "sprites/"
    // both select "sprites/a" and not "sprites2/a"). An empty prefix matches everything.
    public static bool UnderPrefix(string path, string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return true;
        }
        string folder = prefix.EndsWith('/') ? prefix : prefix + "/";
        return path.StartsWith(folder, StringComparison.Ordinal) ||
               string.Equals(path, prefix.TrimEnd('/'), StringComparison.Ordinal);
    }

    // Filters by prefix, counts the matches (Total), then takes [offset, offset+limit). A negative
    // offset is 0; a null limit means "to the end"; a negative limit is 0.
    public static (int Total, List<T> Page) Apply<T>(
        IEnumerable<T> items, Func<T, string> pathOf, string? prefix, int offset, int? limit)
    {
        var matched = items.Where(i => UnderPrefix(pathOf(i), prefix)).ToList();
        int skip = Math.Max(0, offset);
        var page = matched.Skip(skip);
        if (limit is int l)
        {
            page = page.Take(Math.Max(0, l));
        }
        return (matched.Count, page.ToList());
    }
}

// Window-free text slicing for get_entry (WB-0047). Offsets and lengths are UTF-16 chars, the unit
// a JSON/JS client counts in.
public static class TextWindow
{
    public const int DefaultMaxChars = 200_000;

    // Returns the slice [offset, offset+maxChars) of the text, whether text remains after it, and the
    // total length. A slice never ends between the two halves of a surrogate pair (it ends one char
    // early instead), so concatenating consecutive slices reproduces the text exactly.
    public static (string Text, bool Truncated, int Total, int Next, int Start) Slice(string s, int offset, int maxChars)
    {
        int total = s.Length;
        int start = Math.Clamp(offset, 0, total);
        // A start inside a pair widens to include the pair's first half.
        if (start > 0 && start < total && char.IsLowSurrogate(s[start]) && char.IsHighSurrogate(s[start - 1]))
        {
            start--;
        }
        int len = Math.Min(Math.Max(0, maxChars), total - start);
        int end = start + len;
        // An end inside a pair narrows to before the pair - or, when that would leave nothing, widens
        // to take the whole pair - so a slice never holds half of one.
        if (end > start && end < total && char.IsHighSurrogate(s[end - 1]) && char.IsLowSurrogate(s[end]))
        {
            if (end - 1 > start)
            {
                end--;
            }
            else
            {
                end++;
            }
        }
        return (s.Substring(start, end - start), end < total, total, end, start);
    }
}
