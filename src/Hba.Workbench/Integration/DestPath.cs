using System;
using System.IO;

namespace Hba.Workbench;

// Destination-path handling shared by every tool that writes to a caller-named location
// (screenshot, extract_entry, extract_frame, extract_all, export_frames_json). One rule, one
// message shape: the path must be absolute and a valid path, and the missing parent folders are
// created before the write so a caller never has to mkdir first (WB-0031). Each method returns
// null on success or the error text for an {ok:false,error} result.
internal static class DestPath
{
    // A destination FILE: validate it, then create its parent folder(s).
    public static string? PrepareFile(string file, string argName)
    {
        if (Validate(file, argName) is { } bad)
        {
            return bad;
        }
        // A trailing separator names a folder: creating it and then failing the write is the worst of both.
        if (Path.EndsInDirectorySeparator(file))
        {
            return $"'{argName}' must name a file, not a folder (got '{file}').";
        }
        try
        {
            string? dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch (Exception ex)
        {
            return $"could not create the folder for '{argName}' ({file}): {ex.Message}";
        }
        return null;
    }

    // A destination FOLDER: validate it, then create it (and any missing parents).
    public static string? PrepareDir(string dir, string argName)
    {
        if (Validate(dir, argName) is { } bad)
        {
            return bad;
        }
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            return $"could not create the folder '{argName}' ({dir}): {ex.Message}";
        }
        return null;
    }

    private static string? Validate(string path, string argName)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return $"'{argName}' is not a valid path: '{path}'.";
        }
        if (!Path.IsPathFullyQualified(path))
        {
            return $"'{argName}' must be an absolute path (got '{path}').";
        }
        return null;
    }
}
