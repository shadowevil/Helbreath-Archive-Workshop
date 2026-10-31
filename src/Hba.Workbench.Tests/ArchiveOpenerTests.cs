using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The off-thread half of an open: which key opens an archive, and why an open is refused.
// Not reached by any fixture: the outer catch's Dispose of an archive that DID open. Once
// Archive.Open returns, the open only runs KeyProbe.Probe (which catches its own read failures)
// and ArchiveFingerprint.Compute (which reads the in-memory index, not payloads), so nothing left
// can throw with `archive` set. The catch itself is covered (missing and corrupt files).
public sealed class ArchiveOpenerTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));
    private readonly KeyStore _store = new();

    public ArchiveOpenerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static byte[] Key(byte fill) => Enumerable.Repeat(fill, Format.AeadKeySize).ToArray();

    private static readonly byte[] Right = Key(7);

    // A small archive of `count` text entries, encrypted with Right when `encrypted`. With
    // `dictionary`, a shared zstd dictionary is stored too (encrypted along with the archive).
    private string Make(string name, bool encrypted, int count = 4, bool dictionary = false)
    {
        string file = Path.Combine(_root, name);
        using var a = encrypted ? new Archive { Encryption = EncryptionAlgo.Aes256Gcm } : new Archive();
        for (int i = 0; i < count; i++)
        {
            a.Add(new Entry { Path = $"e{i}.txt", Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes($"payload {i}") });
        }
        if (dictionary)
        {
            a.SetDictionary(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("payload text for the dictionary ", 64))));
        }
        if (encrypted)
        {
            a.Save(file, Right);
        }
        else
        {
            a.Save(file);
        }
        return file;
    }

    // The key list as LoadArchiveCoreAsync builds it from the store.
    private List<(byte[] Bytes, StoredKey? Stored)> Stored(params byte[][] keys) =>
        keys.Select(k => (k, (StoredKey?)_store.Add(k, null, null).Key)).ToList();

    [Fact]
    public void Encrypted_archive_with_no_keys_needs_a_key()
    {
        string file = Make("enc.hba", encrypted: true);
        var r = ArchiveOpener.Open(file, "enc.hba", keyGiven: false, Stored());
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.NeedsKey, r.Failure);
        Assert.Equal("enc.hba is encrypted: a 32-byte keyfile is required to open it.", r.Error);
    }

    [Fact]
    public void Only_wrong_keys_is_a_wrong_key()
    {
        string file = Make("enc.hba", encrypted: true);
        var r = ArchiveOpener.Open(file, "enc.hba", keyGiven: false, Stored(Key(1), Key(2)));
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.WrongKey, r.Failure);
        Assert.Equal("Wrong key for enc.hba: its 3 smallest encrypted entries all failed to decrypt.", r.Error);
    }

    [Fact]
    public void A_given_wrong_key_is_a_wrong_key()
    {
        string file = Make("enc.hba", encrypted: true, count: 2);
        var r = ArchiveOpener.Open(file, "enc.hba", keyGiven: true, new() { (Key(9), null) });
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.WrongKey, r.Failure);
        Assert.Equal("Wrong key for enc.hba: its 2 smallest encrypted entries all failed to decrypt.", r.Error);
    }

    [Fact]
    public void The_first_key_that_fits_opens_it_and_names_its_store_entry()
    {
        string file = Make("enc.hba", encrypted: true);
        var keys = Stored(Key(1), Right, Key(3));
        var r = ArchiveOpener.Open(file, "enc.hba", keyGiven: false, keys);
        using var archive = r.Archive;
        Assert.NotNull(archive);
        Assert.Equal(OpenFailure.Other, r.Failure);
        Assert.Null(r.Error);
        Assert.Equal(Right, r.Key);
        Assert.Same(keys[1].Stored, r.Stored);
        Assert.Equal(ArchiveFingerprint.Compute(archive!), r.CleanHash);
        Assert.Equal("payload 3", Encoding.UTF8.GetString(archive!.Find("e3.txt")!.Raw));
    }

    [Fact]
    public void Unencrypted_archive_opens_without_keys()
    {
        string file = Make("plain.hba", encrypted: false);
        var r = ArchiveOpener.Open(file, "plain.hba", keyGiven: false, Stored());
        using var archive = r.Archive;
        Assert.NotNull(archive);
        Assert.Empty(r.Key);
        Assert.Null(r.Stored);
        Assert.Equal(ArchiveFingerprint.Compute(archive!), r.CleanHash);
    }

    [Fact]
    public void Unencrypted_archive_keeps_no_key_whatever_was_offered()
    {
        string file = Make("plain.hba", encrypted: false);
        var r = ArchiveOpener.Open(file, "plain.hba", keyGiven: true, Stored(Key(4)));
        using var archive = r.Archive;
        Assert.NotNull(archive);
        Assert.Equal(OpenFailure.Other, r.Failure);
        Assert.Empty(r.Key);
        Assert.Null(r.Stored);
    }

    [Fact]
    public void Missing_file_is_reported_not_thrown()
    {
        string file = Path.Combine(_root, "missing.hba");
        var r = ArchiveOpener.Open(file, "missing.hba", keyGiven: false, Stored());
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.Other, r.Failure);
        Assert.StartsWith("Could not open: ", r.Error);
    }

    [Fact]
    public void Wrong_key_failing_the_encrypted_dictionary_is_a_wrong_key()
    {
        // An encrypted dictionary is authenticated inside Archive.Open itself, so a wrong key is
        // refused there (the dictionary branch), before any entry is probed.
        string file = Make("dict.hba", encrypted: true, dictionary: true);
        var open = Assert.Throws<InvalidDataException>(() => Archive.Open(file, Key(1)).Dispose());
        Assert.True(KeyProbe.IsAuthFailure(open)); // the fixture really does take that branch

        var r = ArchiveOpener.Open(file, "dict.hba", keyGiven: false, Stored(Key(1), Key(2)));
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.WrongKey, r.Failure);
        Assert.Equal("Wrong key for dict.hba: its dictionary failed to decrypt.", r.Error);
    }

    [Fact]
    public void A_dictionary_refusal_moves_on_to_the_next_key()
    {
        string file = Make("dict.hba", encrypted: true, dictionary: true);
        var keys = Stored(Key(1), Right);
        var r = ArchiveOpener.Open(file, "dict.hba", keyGiven: false, keys);
        using var archive = r.Archive;
        Assert.NotNull(archive);
        Assert.Equal(OpenFailure.Other, r.Failure);
        Assert.Same(keys[1].Stored, r.Stored);
        Assert.NotEmpty(archive!.Dictionary);
        Assert.Equal("payload 2", Encoding.UTF8.GetString(archive.Find("e2.txt")!.Raw));
    }

    [Fact]
    public void Corrupt_file_is_reported_not_thrown()
    {
        // Not an archive at all: Archive.Open throws a non-auth error, which the outer catch reports.
        string file = Path.Combine(_root, "garbage.hba");
        File.WriteAllBytes(file, Enumerable.Repeat((byte)0xAB, 4096).ToArray());
        var r = ArchiveOpener.Open(file, "garbage.hba", keyGiven: false, Stored());
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.Other, r.Failure);
        Assert.StartsWith("Could not open: ", r.Error);
        Assert.Empty(r.Key);
        Assert.Null(r.Stored);
    }

    [Fact]
    public void Truncated_encrypted_file_is_reported_not_thrown()
    {
        // The header still names encryption, but the footer is gone: Open fails for a non-auth reason.
        string file = Make("cut.hba", encrypted: true);
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Write))
        {
            fs.SetLength(fs.Length / 2);
        }
        Assert.True(KeyProbe.HeaderSaysEncrypted(file));
        var r = ArchiveOpener.Open(file, "cut.hba", keyGiven: false, Stored(Right));
        Assert.Null(r.Archive);
        Assert.Equal(OpenFailure.Other, r.Failure);
        Assert.StartsWith("Could not open: ", r.Error);
    }
}
