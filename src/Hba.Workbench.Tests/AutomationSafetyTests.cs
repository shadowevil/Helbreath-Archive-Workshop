using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Review fixes for the extract_all core, text slicing and archive-name resolution.
public sealed class AutomationSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Entry Data(string path) =>
        new() { Path = path, Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes("x") };

    private ArchiveExtractor.Result Extract(string dest, params string[] paths) =>
        ArchiveExtractor.Run(paths.Select(Data).ToList(), dest, "png", _ => null, (a, w, h, f) => a, 2);

    [Theory]
    [InlineData("C:/x")]
    [InlineData("C:x")]
    [InlineData("/x")]
    [InlineData("\\x")]
    [InlineData("//host/share/x")]
    [InlineData("a/../../x")]
    [InlineData("..\\x")]
    [InlineData("..")]
    public void Escaping_or_rooted_entry_paths_are_refused_and_nothing_lands_outside(string entryPath)
    {
        string dest = Path.Combine(_root, "out");
        Directory.CreateDirectory(dest);
        var r = Extract(dest, entryPath);

        Assert.NotNull(r.Error);
        Assert.Contains("leaves the destination folder", r.Error);
        Assert.Equal(0, r.Count);
        // Nothing was written anywhere under the test root except the (empty) destination.
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_normal_nested_path_still_extracts_and_an_inner_dotdot_that_stays_inside_is_fine()
    {
        string dest = Path.Combine(_root, "ok");
        Directory.CreateDirectory(dest);
        var r = Extract(dest, "a/b/c.txt", "a/../d.txt");

        Assert.Null(r.Error);
        Assert.Equal(2, r.Count);
        Assert.True(File.Exists(Path.Combine(dest, "a", "b", "c.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "d.txt")));
    }

    [Fact]
    public void An_empty_archive_extracts_to_an_empty_result()
    {
        var r = Extract(Path.Combine(_root, "empty"));
        Assert.Null(r.Error);
        Assert.Equal(0, r.Count);
    }

    // --- get_entry slices -----------------------------------------------------------

    [Fact]
    public void A_slice_starting_inside_a_pair_widens_to_the_whole_pair()
    {
        string s = "ab\U0001F600cd"; // a b hi lo c d
        var (text, _, _, _, start) = TextWindow.Slice(s, 3, 10);
        Assert.Equal(2, start);
        Assert.Equal("\U0001F600cd", text);
    }

    [Fact]
    public void A_one_char_slice_on_a_pair_takes_the_whole_pair_so_paging_always_advances()
    {
        string s = "\U0001F600cd";
        var (text, truncated, _, next, _) = TextWindow.Slice(s, 0, 1);
        Assert.Equal("\U0001F600", text);
        Assert.True(truncated);
        Assert.Equal(2, next);
    }

    [Fact]
    public void No_slice_ever_holds_a_lone_surrogate()
    {
        string s = "a\U0001F600b\U0001F601c";
        for (int offset = 0; offset <= s.Length; offset++)
        {
            for (int max = 1; max <= s.Length; max++)
            {
                string text = TextWindow.Slice(s, offset, max).Text;
                for (int i = 0; i < text.Length; i++)
                {
                    if (char.IsHighSurrogate(text[i]))
                    {
                        Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]), $"lone high at offset {offset} max {max}");
                    }
                    else if (char.IsLowSurrogate(text[i]))
                    {
                        Assert.True(i > 0 && char.IsHighSurrogate(text[i - 1]), $"lone low at offset {offset} max {max}");
                    }
                }
            }
        }
    }

    // --- same base name (WB-0049 review) ---------------------------------------------

    private sealed record Arch(string Path, string BaseName);

    [Fact]
    public void Two_archives_with_one_base_name_make_a_base_name_spec_ambiguous_but_a_full_path_works()
    {
        var x1 = new Arch("C:\\one\\x.hba", "x.hba");
        var x2 = new Arch("C:\\two\\x.hba", "x.hba");
        var open = new[] { x1, x2 };

        var ambiguous = ArchiveResolver.Resolve(open, a => a.Path, a => a.BaseName, "e", "x.hba", _ => true);
        Assert.Null(ambiguous.Hit);
        Assert.Contains("C:\\one\\x.hba", ambiguous.Error);
        Assert.Contains("C:\\two\\x.hba", ambiguous.Error);

        var exact = ArchiveResolver.Resolve(open, a => a.Path, a => a.BaseName, "e", "C:\\two\\x.hba", _ => true);
        Assert.Same(x2, exact.Hit);
        Assert.Null(exact.Error);
    }
}
