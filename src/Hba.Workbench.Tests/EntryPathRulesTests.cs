using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// EntryPathRules.CheckNewName must refuse everything Hba.Core's EntryPath refuses (spec sect. 6,
// HBA-0065, WB-0056).
public sealed class EntryPathRulesTests
{
    [Theory]
    [InlineData("a/b.", "ending in '.'")]
    [InlineData("a./b", "ending in '.'")]
    [InlineData("name...", "ending in '.'")]
    [InlineData("a/b\u007f", "control characters")]
    [InlineData("CON", "reserved device name")]
    [InlineData("con", "reserved device name")]
    [InlineData("Prn", "reserved device name")]
    [InlineData("AUX", "reserved device name")]
    [InlineData("nul", "reserved device name")]
    [InlineData("a/aux.txt", "reserved device name")]
    [InlineData("com1", "reserved device name")]
    [InlineData("COM9.png", "reserved device name")]
    [InlineData("lpt1", "reserved device name")]
    [InlineData("LPT9.x.y", "reserved device name")]
    [InlineData("com¹", "reserved device name")]
    [InlineData("LPT².txt", "reserved device name")]
    [InlineData("dir/COM³", "reserved device name")]
    public void New_hba_core_refusals_are_refused_naming_the_argument(string path, string expected)
    {
        string? err = EntryPathRules.CheckNewName(path, "entryPath");
        Assert.NotNull(err);
        Assert.Contains("'entryPath'", err);
        Assert.Contains(expected, err);
    }

    // Built at run time: a lone surrogate does not survive xunit's InlineData serialization.
    [Theory]
    [InlineData(0xD800, false)]
    [InlineData(0xDC00, true)]
    public void An_unpaired_surrogate_is_refused(int surrogate, bool atEnd)
    {
        string path = atEnd ? "a" + (char)surrogate : "a" + (char)surrogate + "b";
        string? err = EntryPathRules.CheckNewName(path, "entryPath");
        Assert.NotNull(err);
        Assert.Contains("'entryPath'", err);
        Assert.Contains("unpaired surrogate", err);
    }

    [Theory]
    [InlineData("console")]
    [InlineData("com10")]
    [InlineData("com0")]
    [InlineData("lpt")]
    [InlineData("lpt0")]
    [InlineData("com")]
    [InlineData("a.b")]
    [InlineData("a/.hidden")]
    [InlineData("xcon/aux1")]
    [InlineData("com´")]
    [InlineData("ok😀")] // a valid surrogate pair
    [InlineData("a\u0080b")] // C1 controls are accepted, as Core does
    [InlineData("a\u0085b")] // NEL inside a name is not whitespace padding
    [InlineData("a/\u009f")]
    public void Look_alikes_are_accepted(string path)
    {
        Assert.Null(EntryPathRules.CheckNewName(path, "entryPath"));
    }

    // Plain facts over a list, not theories: lone surrogates do not survive xunit's data serialization.
    private static readonly string[] ParityInputs =
    {
        "a", "a/b", "a b/c d", "", " ", "/a", "a/", "a//b", ".", "..", "a/./b", "a/../b", "a\\b", "a:b",
        "a\tb", "a\u0000b", "a\u001fb", "a\u007fb", "a.", "a/b.", "a ", "a/b ", "CON", "con.txt", "a/Aux",
        "nul.x.y", "COM1", "com9.txt", "lpt1", "LPT9", "com¹", "LPT³.x", "com²", "console",
        "com10", "com0", "lpt", "a.b", "a/.hidden", "\u0080", "a\u0085b", "\u009f", " a", "\uD800", "x\uDC00y", "ok😀",
    };

    private static bool CoreRefuses(string path)
    {
        try
        {
            new Archive().Add(new Entry { Path = path, Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes("x") });
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    // Whatever Hba.Core's public Archive.Add refuses, CheckNewName refuses too. CheckNewName may be
    // stricter (leading whitespace, blank paths), so a path it refuses and Hba.Core accepts is allowed
    // only for those; where it is silent, Hba.Core must accept.
    [Fact]
    public void CheckNewName_refuses_everything_Archive_Add_refuses()
    {
        foreach (string path in ParityInputs)
        {
            string? ours = EntryPathRules.CheckNewName(path, "entryPath");
            if (CoreRefuses(path))
            {
                Assert.True(ours is not null, $"Hba.Core refuses '{path}' but CheckNewName accepts it");
            }
            if (ours is null)
            {
                Assert.False(CoreRefuses(path), $"CheckNewName accepts '{path}' but Hba.Core refuses it");
            }
            else if (!CoreRefuses(path))
            {
                // The explicit allow-list of deliberate extra strictness: blank paths and segments with
                // leading or trailing whitespace.
                bool allowed = string.IsNullOrWhiteSpace(path) || path.Split('/').Any(s => s.Trim().Length != s.Length);
                Assert.True(allowed, $"CheckNewName refuses '{path}' but Hba.Core accepts it");
            }
        }
    }

    [Fact]
    public void Archive_Move_to_an_invalid_path_throws_and_changes_nothing()
    {
        var a = new Archive();
        a.Add(new Entry { Path = "keep.txt", Type = EntryType.Data, Raw = new byte[] { 1 } });
        Assert.Throws<ArgumentException>(() => a.Move("keep.txt", "con"));
        Assert.True(a.Contains("keep.txt"));
        Assert.False(a.Contains("con"));
    }
}
