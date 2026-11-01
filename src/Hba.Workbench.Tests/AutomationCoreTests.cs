using System.Diagnostics;
using System.Text;
using Hba.Core;
using Xunit;
using Xunit.Abstractions;

namespace Hba.Workbench.Tests;

// The window-free cores behind list_entries paging, the 'archive' argument, get_entry text ranges and
// extract_all (WB-0046..0049).
public sealed class AutomationCoreTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public AutomationCoreTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // --- archive resolution (WB-0049) -----------------------------------------------

    private sealed record Arch(string Path, string BaseName, params string[] Entries);

    private static Resolution<Arch> Resolve(Arch[] open, string path, string? archive) =>
        ArchiveResolver.Resolve(open, a => a.Path, a => a.BaseName, path, archive, a => a.Entries.Contains(path));

    private static readonly Arch A = new("C:\\g\\a.hba", "a.hba", "x/1", "x/2");
    private static readonly Arch B = new("C:\\g\\b.hba", "b.hba", "x/1", "y/1");

    [Fact]
    public void Path_in_exactly_one_archive_resolves_without_archive()
    {
        var r = Resolve(new[] { A, B }, "x/2", null);
        Assert.Same(A, r.Hit);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Path_in_two_archives_is_refused_naming_both()
    {
        var r = Resolve(new[] { A, B }, "x/1", null);
        Assert.Null(r.Hit);
        Assert.Contains("a.hba", r.Error);
        Assert.Contains("b.hba", r.Error);
        Assert.Contains("'archive'", r.Error);
    }

    [Fact]
    public void Named_archive_picks_it_by_base_name_or_full_path()
    {
        Assert.Same(B, Resolve(new[] { A, B }, "x/1", "B.HBA").Hit);
        Assert.Same(A, Resolve(new[] { A, B }, "x/1", "C:\\g\\a.hba").Hit);
    }

    [Fact]
    public void Named_archive_that_is_not_open_is_an_error_and_one_without_the_path_is_not_found()
    {
        Assert.Contains("no open archive matches", Resolve(new[] { A, B }, "x/1", "c.hba").Error);
        var r = Resolve(new[] { A, B }, "y/1", "a.hba");
        Assert.Null(r.Hit);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Missing_path_is_not_found_without_error()
    {
        var r = Resolve(new[] { A, B }, "nope", null);
        Assert.Null(r.Hit);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Same_base_name_in_two_folders_lists_full_paths()
    {
        var c = new Arch("D:\\h\\a.hba", "a.hba", "x/1");
        var r = Resolve(new[] { A, c }, "x/1", null);
        Assert.Contains("C:\\g\\a.hba", r.Error);
        Assert.Contains("D:\\h\\a.hba", r.Error);
    }

    // --- paging and prefix (WB-0048) --------------------------------------------------

    private static readonly string[] Paths = { "a/1", "a/2", "a/3", "ab/1", "b/1", "top" };

    private static (int Total, List<string> Page) Page(string? prefix, int offset, int? limit) =>
        EntryPaging.Apply(Paths, p => p, prefix, offset, limit);

    [Fact]
    public void Defaults_return_everything()
    {
        var (total, page) = Page(null, 0, null);
        Assert.Equal(6, total);
        Assert.Equal(Paths, page);
    }

    [Theory]
    [InlineData("a", 3)]
    [InlineData("a/", 3)]
    [InlineData("ab", 1)]
    [InlineData("top", 1)]
    [InlineData("zzz", 0)]
    public void Prefix_is_a_folder_filter_not_a_string_prefix(string prefix, int expected)
    {
        Assert.Equal(expected, Page(prefix, 0, null).Total);
    }

    [Fact]
    public void Offset_and_limit_page_the_filtered_list_and_total_ignores_paging()
    {
        var (total, page) = Page("a", 1, 1);
        Assert.Equal(3, total);
        Assert.Equal(new[] { "a/2" }, page);
        Assert.Empty(Page(null, 10, 5).Page);
        Assert.Equal(6, Page(null, 10, 5).Total);
        Assert.Equal(Paths, Page(null, -4, null).Page);
        Assert.Empty(Page(null, 0, 0).Page);
    }

    // --- text slices (WB-0047) --------------------------------------------------------

    [Fact]
    public void Slices_reassemble_the_text_exactly()
    {
        string s = new string('x', 450_000) + "tail";
        var sb = new StringBuilder();
        int offset = 0;
        int calls = 0;
        while (true)
        {
            var (text, truncated, total, next, _) = TextWindow.Slice(s, offset, TextWindow.DefaultMaxChars);
            Assert.Equal(s.Length, total);
            sb.Append(text);
            calls++;
            if (!truncated) break;
            offset = next;
        }
        Assert.Equal(3, calls);
        Assert.Equal(s, sb.ToString());
    }

    [Fact]
    public void Small_text_is_whole_and_not_truncated()
    {
        var (text, truncated, total, _, _) = TextWindow.Slice("hello", 0, 200_000);
        Assert.Equal("hello", text);
        Assert.False(truncated);
        Assert.Equal(5, total);
        Assert.Equal("", TextWindow.Slice("hello", 99, 10).Text);
    }

    [Fact]
    public void A_slice_never_splits_a_surrogate_pair()
    {
        string s = "ab\U0001F600cd"; // chars: a b hi lo c d
        var (text, truncated, _, next, _) = TextWindow.Slice(s, 0, 3);
        Assert.Equal("ab", text);
        Assert.True(truncated);
        Assert.Equal("\U0001F600cd", TextWindow.Slice(s, next, 100).Text);
    }

    // --- extract_all core (WB-0046) ---------------------------------------------------

    private static Entry Data(string path, int n) =>
        new() { Path = path, Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes(path + "#" + n) };

    [Fact]
    public void Extract_writes_every_entry_once_and_times_the_core_loop()
    {
        const int N = 3_000;
        var entries = new List<Entry>(N);
        for (int i = 0; i < N; i++)
        {
            entries.Add(Data($"top{i / 300:000}/sub{i / 50 % 50:000}/file{i:00000}.txt", i));
        }
        entries.Add(new Entry { Path = "img/pic", Type = EntryType.Image, Raw = new byte[16], Image = new ImageMeta { Width = 2, Height = 2 } });

        string dest = Path.Combine(_root, "all");
        Directory.CreateDirectory(dest);
        var sw = Stopwatch.StartNew();
        var r = ArchiveExtractor.Run(
            entries, dest, "png",
            e => e.Type == EntryType.Image ? (2, 2) : null,
            (rgba, w, h, fmt) => Encoding.ASCII.GetBytes($"{fmt}:{w}x{h}"),
            Math.Min(Environment.ProcessorCount, 8));
        sw.Stop();

        _out.WriteLine($"extracted {r.Count} entries in {sw.ElapsedMilliseconds} ms = {sw.Elapsed.TotalMilliseconds * 1000.0 / r.Count:F1} us/entry");
        Assert.Null(r.Error);
        Assert.Equal(N + 1, r.Count);
        Assert.Equal(1, r.Images);
        Assert.Equal(N + 1, Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Count());
        Assert.Equal("top000/sub000/file00000.txt#0", File.ReadAllText(Path.Combine(dest, "top000", "sub000", "file00000.txt")));
        Assert.Equal("png:2x2", File.ReadAllText(Path.Combine(dest, "img", "pic.png")));
    }

    [Fact]
    public void Extract_refuses_an_entry_path_that_leaves_the_folder_and_reports_it()
    {
        string dest = Path.Combine(_root, "esc", "out");
        Directory.CreateDirectory(dest);
        var r = ArchiveExtractor.Run(
            new List<Entry> { Data("../evil.txt", 1) }, dest, "png", _ => null, (a, w, h, f) => a, 1);
        Assert.NotNull(r.Error);
        Assert.Contains("leaves the destination folder", r.Error);
        Assert.False(File.Exists(Path.Combine(_root, "esc", "evil.txt")));
    }
}
