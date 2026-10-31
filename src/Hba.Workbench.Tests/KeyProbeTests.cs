using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The interim wrong-key check: every probed entry failing authentication is a wrong key; a single
// failure among readable entries is a damaged entry, not a wrong key.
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

    [Theory]
    [InlineData(3, 3, 3)] // every probe failed: a wrong key
    [InlineData(2, 2, 2)] // fewer entries than MaxProbes, all failed: still a wrong key
    [InlineData(3, 1, 0)] // one failed among readable ones: a damaged entry
    [InlineData(3, 2, 0)]
    [InlineData(3, 0, 0)] // all read: the right key
    [InlineData(0, 0, 0)] // nothing to probe
    public void Classify_calls_a_wrong_key_only_when_every_probe_failed(int probed, int failed, int expected)
    {
        Assert.Equal(expected, KeyProbe.Classify(probed, failed));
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
        Assert.False(KeyProbe.IsAuthFailure(ex));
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
    public void Auth_failure_is_recognised_from_a_real_wrong_key_read()
    {
        string file = Make("read.hba", 1, encrypted: true);
        using var a = Archive.Open(file, WrongKey());
        var ex = Record.Exception(() => a.EntriesUnsorted().Single().Raw);
        Assert.NotNull(ex);
        Assert.True(KeyProbe.IsAuthFailure(ex!));
    }

    [Fact]
    public void Auth_failure_is_found_through_wrapping_exceptions()
    {
        var inner = new InvalidDataException("e0.txt: decrypt/authentication failed");
        Assert.True(KeyProbe.IsAuthFailure(inner));
        Assert.True(KeyProbe.IsAuthFailure(new IOException("read failed", new Exception("outer", inner))));
    }

    [Fact]
    public void Other_failures_are_not_auth_failures()
    {
        Assert.False(KeyProbe.IsAuthFailure(new InvalidDataException("hash mismatch")));
        Assert.False(KeyProbe.IsAuthFailure(new IOException("decrypt/authentication failed"))); // not InvalidDataException
    }
}
