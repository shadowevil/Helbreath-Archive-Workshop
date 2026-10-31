using Xunit;

namespace Hba.Workbench.Tests;

public sealed class DestPathTests : IDisposable
{
    // A fresh folder per test under the test run's output, never the system temp folder.
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("", "not a valid path")]
    [InlineData("   ", "not a valid path")]
    [InlineData("out\\file.png", "must be an absolute path")]
    [InlineData("file.png", "must be an absolute path")]
    public void Relative_or_blank_file_is_refused(string path, string why)
    {
        Assert.Contains(why, DestPath.PrepareFile(path, "destFile"));
    }

    [Fact]
    public void Invalid_path_characters_are_refused()
    {
        string bad = Path.Combine(_root, "a\0b.png");
        Assert.Contains("not a valid path", DestPath.PrepareFile(bad, "destFile"));
    }

    [Fact]
    public void Trailing_separator_names_a_folder_and_is_refused_without_creating_it()
    {
        string folder = Path.Combine(_root, "made") + Path.DirectorySeparatorChar;
        Assert.Contains("must name a file", DestPath.PrepareFile(folder, "destFile"));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void File_parents_are_created()
    {
        string file = Path.Combine(_root, "a", "b", "c.png");
        Assert.Null(DestPath.PrepareFile(file, "destFile"));
        Assert.True(Directory.Exists(Path.GetDirectoryName(file)));
        Assert.False(File.Exists(file)); // only the folders; the caller writes the file
    }

    [Fact]
    public void Dir_and_its_parents_are_created()
    {
        string dir = Path.Combine(_root, "x", "y");
        Assert.Null(DestPath.PrepareDir(dir, "destDir"));
        Assert.True(Directory.Exists(dir));
        Assert.Null(DestPath.PrepareDir(dir, "destDir")); // already there is fine
    }

    [Fact]
    public void Error_names_the_argument()
    {
        Assert.Contains("'destDir'", DestPath.PrepareDir("rel", "destDir"));
    }
}
