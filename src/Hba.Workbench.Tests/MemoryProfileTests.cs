using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Hba.Core;
using Xunit;
using Xunit.Abstractions;

namespace Hba.Workbench.Tests;

// WB-0048: where the memory and time of a save of a large archive go, step by step, window-free.
// A measurement harness, not a check: it runs only when HBA_WB48 names the entry counts to profile
// (for example "25000,250000"), and otherwise passes at once. Archives are generated like the WB-0044
// generator (nested folders, 40-byte payloads, an 8x8 image every 100th entry).
public sealed class MemoryProfileTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public MemoryProfileTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string Generate(string file, int count)
    {
        using var a = new Archive();
        var rnd = new Random(1);
        int files = 1000, subs = 50;
        for (int n = 1; n <= count; n++)
        {
            int f = (n - 1) % files, s = (n - 1) / files % subs, t = (n - 1) / files / subs;
            var e = new Entry();
            if (n % 100 == 0)
            {
                e.Path = $"top{t:D3}/sub{s:D3}/img{f:D5}.png";
                e.Type = EntryType.Image;
                e.Image = new ImageMeta { Width = 8, Height = 8, LogicalW = 8, LogicalH = 8 };
                var px = new byte[8 * 8 * 4];
                rnd.NextBytes(px);
                e.Raw = px;
            }
            else
            {
                bool json = n % 2 == 0;
                e.Path = $"top{t:D3}/sub{s:D3}/file{f:D5}" + (json ? ".json" : ".txt");
                e.Raw = Encoding.UTF8.GetBytes(json ? $"{{\"id\":{n},\"name\":\"item{n}\"}}" : $"entry {n} text");
            }
            a.Add(e);
        }
        a.Save(file, compressionLevel: 3);
        return file;
    }

    private static long Managed() => GC.GetTotalMemory(forceFullCollection: true);

    private static long WorkingSet()
    {
        using var p = Process.GetCurrentProcess();
        return p.WorkingSet64;
    }

    private void Row(string step, int count, long managedBefore, long managedAfter, long allocated, double ms)
    {
        _out.WriteLine($"{count,8} {step,-34} retained {(managedAfter - managedBefore) / (double)count,8:0} B/entry  " +
                       $"allocated {allocated / (double)count,8:0} B/entry  {ms,8:0} ms  heap {managedAfter / 1048576.0,7:0} MB  ws {WorkingSet() / 1048576.0,7:0} MB");
    }

    // Runs `step`, then reports what it retained (full GC before and after), what it allocated in
    // total (garbage included), and how long it took.
    private T Measure<T>(string name, int count, Func<T> step)
    {
        long before = Managed();
        long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        T result = step();
        sw.Stop();
        long alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
        Row(name, count, before, Managed(), alloc, sw.Elapsed.TotalMilliseconds);
        return result;
    }

    [Fact]
    public void Profile_save_of_a_large_archive()
    {
        string? spec = Environment.GetEnvironmentVariable("HBA_WB48");
        if (string.IsNullOrWhiteSpace(spec))
        {
            return; // a measurement harness: opt-in only
        }
        foreach (int count in spec.Split(',').Select(int.Parse))
        {
            string file = Path.Combine(_root, $"gen{count}.hba");
            Generate(file, count);
            GC.Collect();
            long start = Managed();
            _out.WriteLine($"{count,8} generated {new FileInfo(file).Length / 1048576.0:0.0} MB on disk; heap {start / 1048576.0:0} MB ws {WorkingSet() / 1048576.0:0} MB");

            // In its own method, so nothing on this frame can keep the archive alive after "close".
            var alive = ProfileOne(file, count);
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            long after = Managed();
            var info = GC.GetGCMemoryInfo();
            _out.WriteLine($"{count,8} close: heap {start / 1048576.0:0} MB at start -> {after / 1048576.0:0} MB after close, archive still alive: {alive.IsAlive}, " +
                           $"committed {info.TotalCommittedBytes / 1048576.0:0} MB, ws {WorkingSet() / 1048576.0:0} MB, gen2 GCs so far {GC.CollectionCount(2)}");
            File.Delete(file);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private WeakReference ProfileOne(string file, int count)
    {
        {
            var archive = Measure("open", count, () => Archive.Open(file));
            var clean = Measure("fingerprint (dirty check)", count, () => ArchiveFingerprint.Compute(archive));
            var owner = new OpenArchive(file, archive, Array.Empty<byte>()) { CleanHash = clean };
            owner.Root = new TreeNode { Name = "root", FullPath = file, Owner = owner, IsArchiveRoot = true };
            var icons = new TreeIcons(null, null, null, null);
            Measure("tree build", count, () => { ArchiveTree.BuildInto(owner.Root.Children, owner, icons); return 0; });

            var edited = archive.Find("top000/sub000/file00000.txt")!;
            edited.Raw = Encoding.UTF8.GetBytes("edited");
            edited.ContentHash = Hashing.HashContent(edited.Raw);

            var written = Measure("Hba.Core SaveSplit (1 edit)", count, () => archive.SaveSplit(file, long.MaxValue, default, 3));
            Measure("disk proof", count, () => DiskProof.Read(written));
            Measure("UnloadAll", count, () => { archive.UnloadAll(); return 0; });
            Measure("fingerprint (clean hash)", count, () => ArchiveFingerprint.Compute(archive));
            Measure("tree rebuild (structural edit)", count, () => { ArchiveTree.Rebuild(owner, icons); return 0; });

            var alive = new WeakReference(archive);
            owner.Root.Children.Clear();
            archive.Dispose();
            return alive;
        }
    }
}
