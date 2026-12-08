using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hba.Core;

namespace Hba.Workbench;

// The extract_all core (WB-0046). Touches no UI object, so the host runs it on the thread pool after
// snapshotting the entry list on the UI thread. Each destination folder is created once, and the
// decode + write work is spread over a few workers (Raw reads are concurrent-safe in Hba.Core).
public static class ArchiveExtractor
{
    // SkippedWhiteouts: whiteout entries have no content, so no file is written for them (WB-0063).
    // Sidecars: frame-data files written beside framed images (0 unless writeFramesSidecar was given).
    public sealed record Result(int Count, int Images, string? Error, int SkippedWhiteouts = 0, int Sidecars = 0, int SkippedSidecars = 0);

    // imageDims returns the pixel size when the entry is re-encoded as an image, null when its raw
    // bytes are written as they are. encode turns RGBA into the named image format.
    // writeFramesSidecar (optional, WB-0065): called with (entry, the image file just written) for every
    // re-encoded entry that holds frames; it writes the frame-data JSON beside the image. A failure
    // (Ok false) stops the run like a failed image write.
    public static Result Run(
        IReadOnlyList<Entry> entries, string destDir, string imageFormat,
        Func<Entry, (int W, int H)?> imageDims,
        Func<byte[], int, int, string, byte[]> encode,
        int maxParallel,
        Func<Entry, string, (bool Ok, string Msg)>? writeFramesSidecar = null)
    {
        if (entries.Count == 0)
        {
            return new Result(0, 0, null);
        }
        int count = 0, images = 0, whiteouts = 0, sidecars = 0, skippedSidecars = 0;
        string? error = null;
        var madeDirs = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        string rootFull = Path.GetFullPath(destDir);
        string rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;

        // Output files of every entry, so a sidecar that would overwrite one of them can be skipped (WB-0065).
        HashSet<string>? outputs = null;
        if (writeFramesSidecar is not null)
        {
            outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                if (e.Type != EntryType.Whiteout)
                {
                    outputs.Add((e.Path + (imageDims(e) is not null ? "." + imageFormat : "")).Replace('\\', '/'));
                }
            }
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallel) };
        Parallel.ForEach(
            Partitioner.Create(0, entries.Count, Math.Max(1, Math.Min(512, entries.Count / (options.MaxDegreeOfParallelism * 4) + 1))),
            options,
            (range, state) =>
            {
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    if (error is not null)
                    {
                        state.Stop();
                        return;
                    }
                    var e = entries[i];
                    if (e.Type == EntryType.Whiteout)
                    {
                        // Reading Raw on a whiteout throws; it hides a path in lower layers and holds nothing to write.
                        Interlocked.Increment(ref whiteouts);
                        continue;
                    }
                    try
                    {
                        byte[] bytes;
                        string rel = e.Path;
                        bool image = false;
                        if (imageDims(e) is { } dims)
                        {
                            rel += "." + imageFormat;
                            bytes = encode(e.Raw, dims.W, dims.H, imageFormat);
                            image = true;
                        }
                        else
                        {
                            bytes = e.Raw;
                        }
                        string dest = SafeDestination(destDir, rootWithSep, e.Path, rel);
                        string dir = Path.GetDirectoryName(dest)!;
                        // Only a folder already known to exist is skipped: two workers may both create
                        // a new one, which is harmless, whereas skipping before it exists would not be.
                        if (!madeDirs.ContainsKey(dir))
                        {
                            Directory.CreateDirectory(dir);
                            madeDirs[dir] = 0;
                        }
                        File.WriteAllBytes(dest, bytes);
                        if (image && writeFramesSidecar is not null && e.Sheet is { Frames.Count: > 0 })
                        {
                            if (outputs!.Contains(FrameData.SidecarPath(rel).Replace('\\', '/')))
                            {
                                Interlocked.Increment(ref skippedSidecars); // would overwrite an extracted entry
                            }
                            else
                            {
                                var (sideOk, sideMsg) = writeFramesSidecar(e, dest);
                                if (!sideOk)
                                {
                                    throw new InvalidOperationException(sideMsg);
                                }
                                Interlocked.Increment(ref sidecars);
                            }
                        }
                        e.Unload();
                        Interlocked.Increment(ref count);
                        if (image)
                        {
                            Interlocked.Increment(ref images);
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref error, $"{e.Path}: {ex.Message}", null);
                        state.Stop();
                        return;
                    }
                }
            });

        return new Result(count, images, error, whiteouts, sidecars, skippedSidecars);
    }

    // Maps an entry path to its file under the destination folder, or throws when it would land outside
    // it. Rooted, drive-qualified ("C:x"), UNC and leading-separator paths are refused outright, and the
    // combined path is normalised and checked to lie under the folder for EVERY entry.
    internal static string SafeDestination(string destDir, string rootWithSep, string entryPath, string rel)
    {
        bool rooted = rel.Length == 0 || rel[0] == '/' || rel[0] == '\\' || Path.IsPathRooted(rel) ||
                      rel.IndexOf(':') >= 0;
        string dest = rooted ? "" : Path.Combine(destDir, rel.Replace('/', Path.DirectorySeparatorChar));
        if (rooted || !Path.GetFullPath(dest).StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"entry path '{entryPath}' leaves the destination folder.");
        }
        return dest;
    }
}
