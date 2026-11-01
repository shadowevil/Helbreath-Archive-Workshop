using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The key checks over Archive.PeekHeader / VerifyKey: every probed entry failing authentication is a
// wrong key; a single failure among readable entries, or a probe that cannot be read at all, is a
// damaged entry, not a wrong key.
public sealed class KeyProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public KeyProbeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static readonly byte[] Key = Enumerable.Range(0, Format.AeadKeySize).Select(i => (byte)i).ToArray();

    private static byte[] WrongKey()
    {
        byte[] wrong = (byte[])Key.Clone();
        wrong[0] ^= 0xFF;
        return wrong;
    }

    // An archive of `count` small text entries; encrypted with Key when `encrypted`.
    private string Make(string name, int count, bool encrypted)
    {
        string file = Path.Combine(_root, name);
        using var a = encrypted ? new Archive { Encryption = EncryptionAlgo.Aes256Gcm } : new Archive();
        for (int i = 0; i < count; i++)
        {
            a.Add(new Entry { Path = $"e{i}.txt", Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes($"payload {i}") });
        }
        if (encrypted)
        {
            a.Save(file, Key);
        }
        else
        {
            a.Save(file);
        }
        return file;
    }

    [Fact]
    public void Probe_with_the_right_key_and_one_damaged_entry_is_not_a_wrong_key()
    {
        // One byte of the first stored blob (the data region starts right after the header) is
        // flipped on disk: that entry fails authentication, the others authenticate, so the key is
        // right and the damaged entry reports itself when it is read.
        string file = Make("damaged.hba", 5, encrypted: true);
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = Format.HeaderSize + 4;
            int b = fs.ReadByte();
            fs.Position = Format.HeaderSize + 4;
            fs.WriteByte((byte)(b ^ 0xFF));
        }

        using var a = Archive.Open(file, Key);
        Assert.Equal(0, KeyProbe.Probe(a));
        int unreadable = a.EntriesUnsorted().Count(e => Record.Exception(() => e.Raw) is InvalidDataException);
        Assert.Equal(1, unreadable);
    }

    [Fact]
    public void Probe_count_is_the_encrypted_entries_capped_at_MaxProbes()
    {
        using var five = Archive.Open(Make("five.hba", 5, encrypted: true), Key);
        using var two = Archive.Open(Make("two.hba", 2, encrypted: true), Key);
        using var plain = Archive.Open(Make("plain.hba", 2, encrypted: false));
        Assert.Equal(KeyProbe.MaxProbes, KeyProbe.ProbeCount(five));
        Assert.Equal(2, KeyProbe.ProbeCount(two));
        Assert.Equal(0, KeyProbe.ProbeCount(plain));
    }

    [Fact]
    public void Probe_with_a_wrong_key_reports_every_probed_entry()
    {
        string file = Make("five.hba", 5, encrypted: true);
        using var a = Archive.Open(file, WrongKey()); // Open checks only the key length
        Assert.Equal(KeyProbe.MaxProbes, KeyProbe.Probe(a));
    }

    [Fact]
    public void Probe_with_a_wrong_key_and_fewer_entries_reports_how_many_it_read()
    {
        string file = Make("two.hba", 2, encrypted: true);
        using var a = Archive.Open(file, WrongKey());
        Assert.Equal(2, KeyProbe.Probe(a));
    }

    [Fact]
    public void Probe_with_the_right_key_passes_and_leaves_entries_unloaded()
    {
        string file = Make("right.hba", 5, encrypted: true);
        using var a = Archive.Open(file, Key);
        Assert.Equal(0, KeyProbe.Probe(a));
        Assert.All(a.EntriesUnsorted(), e => Assert.False(e.IsMaterialized));
        Assert.Equal("payload 4", Encoding.UTF8.GetString(a.Find("e4.txt")!.Raw));
    }

    [Fact]
    public void Probe_does_not_count_non_auth_read_failures_as_a_wrong_key()
    {
        // The right key, but every payload read fails for another reason: the file is cut back to
        // its header after Open, so each probe is a short read ("... ended at N ..."), not an AEAD
        // failure. Only authentication failures are counted, so this is not a wrong key.
        string file = Make("short.hba", 5, encrypted: true);
        using var a = Archive.Open(file, Key);
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.SetLength(Format.HeaderSize);
        }

        Assert.Equal(0, KeyProbe.Probe(a));

        // The reads Probe made did fail, and not with an authentication failure.
        var ex = Assert.IsType<InvalidDataException>(Record.Exception(() => a.EntriesUnsorted().First().Raw));
        Assert.Contains("ended at", ex.Message);
    }

    [Fact]
    public void Probe_of_an_unencrypted_archive_has_nothing_to_probe()
    {
        string file = Make("plain.hba", 3, encrypted: false);
        using var a = Archive.Open(file);
        Assert.Equal(0, KeyProbe.Probe(a));
    }

    [Fact]
    public void Header_names_encryption_only_for_an_encrypted_archive()
    {
        Assert.True(KeyProbe.HeaderSaysEncrypted(Make("enc.hba", 1, encrypted: true)));
        Assert.False(KeyProbe.HeaderSaysEncrypted(Make("plain.hba", 1, encrypted: false)));
    }

    [Fact]
    public void Header_check_of_a_non_archive_short_or_missing_file_is_false()
    {
        string garbage = Path.Combine(_root, "garbage.hba");
        File.WriteAllBytes(garbage, Enumerable.Repeat((byte)0xAB, 4096).ToArray());
        string tiny = Path.Combine(_root, "tiny.hba");
        File.WriteAllBytes(tiny, new byte[] { 1, 2, 3 });

        Assert.False(KeyProbe.HeaderSaysEncrypted(garbage));
        Assert.False(KeyProbe.HeaderSaysEncrypted(tiny));
        Assert.False(KeyProbe.HeaderSaysEncrypted(Path.Combine(_root, "missing.hba")));
    }

    [Fact]
    public void An_entry_read_under_a_wrong_key_is_an_entry_error_not_a_WrongKeyException()
    {
        // Only Open (dictionary) and VerifyKey throw WrongKeyException; an entry read still throws
        // InvalidDataException, which the viewer reports as that entry's read failure.
        string file = Make("read.hba", 1, encrypted: true);
        using var a = Archive.Open(file, WrongKey());
        Assert.IsType<InvalidDataException>(Record.Exception(() => a.EntriesUnsorted().Single().Raw));
    }
}
