using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The Hba.Core paths the Workbench relies on, with fixtures made here rather than committed binaries.
public sealed class ArchiveRoundTripTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public ArchiveRoundTripTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Entry Text(string path, string body) =>
        new() { Path = path, Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes(body) };

    [Fact]
    public void Save_then_open_returns_the_same_entries()
    {
        string file = Path.Combine(_root, "plain.hba");
        using (var a = new Archive())
        {
            a.Add(Text("docs/readme.txt", "hello"));
            a.Add(Text("docs/deep/note.json", "{\"n\":1}"));
            a.Save(file);
        }

        using var b = Archive.Open(file);
        var entries = b.Entries();
        Assert.Equal(new[] { "docs/deep/note.json", "docs/readme.txt" }, entries.Select(e => e.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal("hello", Encoding.UTF8.GetString(entries.Single(e => e.Path == "docs/readme.txt").Raw));
    }

    [Fact]
    public void Encrypted_archive_opens_with_its_key_and_not_without()
    {
        string file = Path.Combine(_root, "enc.hba");
        byte[] key = Enumerable.Range(0, Format.AeadKeySize).Select(i => (byte)i).ToArray();
        using (var a = new Archive { Encryption = EncryptionAlgo.Aes256Gcm })
        {
            a.Add(Text("secret.txt", "payload"));
            a.Save(file, key);
        }

        using (var ok = Archive.Open(file, key))
        {
            Assert.Equal("payload", Encoding.UTF8.GetString(ok.Entries().Single().Raw));
        }
        var noKey = Assert.Throws<InvalidDataException>(() => Archive.Open(file).Dispose()); // refused at open
        Assert.Contains("key is required", noKey.Message);

        byte[] wrong = (byte[])key.Clone();
        wrong[0] ^= 0xFF;
        using var bad = Archive.Open(file, wrong); // Open checks only the key length
        var entry = bad.Entries().Single();
        Assert.ThrowsAny<Exception>(() => entry.Raw); // the decrypt of the payload fails
    }

    [Fact]
    public void Unloaded_entry_reads_again()
    {
        string file = Path.Combine(_root, "unload.hba");
        using (var a = new Archive())
        {
            a.Add(Text("a.txt", "again"));
            a.Save(file);
        }

        using var b = Archive.Open(file);
        var e = b.Entries().Single();
        Assert.Equal("again", Encoding.UTF8.GetString(e.Raw));
        e.Unload();
        Assert.Equal("again", Encoding.UTF8.GetString(e.Raw));
    }
}
