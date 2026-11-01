using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Finishing an interrupted spanned save (WB-0015), staged the way hba-lib's xcheck does: the new
// primary already swapped in, the old data parts still in place, the new parts waiting as ".tmp".
public sealed class SaveFinisherTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public SaveFinisherTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private const long Part = 2L << 20; // 2 MiB parts: four or five 700 KB entries span two or more

    private static readonly byte[] Key = Enumerable.Range(0, Format.AeadKeySize).Select(i => (byte)(i * 3)).ToArray();

    // A spanned set of `count` incompressible 700 KB entries (so it spans several parts) at `file`;
    // `seed` varies the content so two sets differ.
    private static List<string> SaveSet(string file, int count, int seed, byte[]? key = null)
    {
        using var a = key is null ? new Archive() : new Archive { Encryption = EncryptionAlgo.Aes256Gcm };
        var rng = new Random(seed);
        for (int i = 0; i < count; i++)
        {
            var bytes = new byte[700_000];
            rng.NextBytes(bytes);
            a.Add(new Entry { Path = $"e{i}.bin", Type = EntryType.Data, Compress = false, Raw = bytes });
        }
        return key is null ? a.SaveSplit(file, Part) : a.SaveSplit(file, Part, key);
    }

    // The mixed set: `target` holds the old set; the new set's primary replaces it and the new set's
    // parts wait as target.hbapK.tmp.
    private string StageInterrupted(byte[]? key = null)
    {
        string target = Path.Combine(_root, "set.hba");
        var old = SaveSet(target, 4, 1, key);
        Assert.True(old.Count > 1, "the old set must span parts");
        string newDir = Path.Combine(_root, "new");
        Directory.CreateDirectory(newDir);
        string newFile = Path.Combine(newDir, "set.hba");
        var fresh = SaveSet(newFile, 5, 2, key);
        Assert.True(fresh.Count > 1, "the new set must span parts");
        File.Copy(newFile, target, overwrite: true);
        for (int k = 1; k < fresh.Count; k++)
        {
            File.Copy(newFile + "p" + k, target + "p" + k + ".tmp", overwrite: true);
        }
        return target;
    }

    [Fact]
    public void An_interrupted_spanned_save_is_found_and_finished_and_then_opens()
    {
        string target = StageInterrupted();
        Assert.NotEmpty(Archive.FindSaveTempFiles(target));

        var r = SaveFinisher.Finish(target, null, Array.Empty<byte[]>(), out _);
        Assert.True(r.Ok, r.Message);
        Assert.True(r.Finished, r.Message);
        Assert.Equal("", r.Reason);
        Assert.NotEmpty(r.Swapped);
        Assert.Empty(Archive.FindSaveTempFiles(target));

        using var a = Archive.Open(target);
        Assert.Equal(5, a.Count);
        Assert.Empty(a.Verify());
    }

    [Fact]
    public void A_set_that_verifies_is_left_untouched()
    {
        string target = Path.Combine(_root, "whole.hba");
        SaveSet(target, 4, 1);
        File.WriteAllBytes(target + "p1.tmp", new byte[] { 1, 2, 3 }); // a leftover from a save stopped before its first swap
        byte[] before = File.ReadAllBytes(target);

        var r = SaveFinisher.Finish(target, null, Array.Empty<byte[]>(), out _);
        Assert.True(r.Ok);
        Assert.False(r.Finished);
        Assert.Equal("CurrentSetVerifies", r.Reason);
        Assert.Equal(before, File.ReadAllBytes(target));
        Assert.True(File.Exists(target + "p1.tmp"));
    }

    [Fact]
    public void Nothing_to_finish_is_NoTmp()
    {
        string target = Path.Combine(_root, "clean.hba");
        SaveSet(target, 4, 1);
        var r = SaveFinisher.Finish(target, null, Array.Empty<byte[]>(), out _);
        Assert.Equal("NoTmp", r.Reason);
        Assert.False(r.Finished);
    }

    [Fact]
    public void A_missing_set_is_refused_before_the_library()
    {
        var r = SaveFinisher.Finish(Path.Combine(_root, "none.hba"), null, Array.Empty<byte[]>(), out _);
        Assert.False(r.Ok);
        Assert.Equal("NotFound", r.Reason);
    }

    [Fact]
    public void An_encrypted_set_with_no_key_is_KeyRequired()
    {
        string target = StageInterrupted(Key);
        var r = SaveFinisher.Finish(target, null, Array.Empty<byte[]>(), out var used);
        Assert.Equal("KeyRequired", r.Reason);
        Assert.False(r.Finished);
        Assert.NotEmpty(Archive.FindSaveTempFiles(target)); // nothing changed
    }

    [Fact]
    public void An_encrypted_set_is_finished_with_the_stored_key_after_a_wrong_one()
    {
        string target = StageInterrupted(Key);
        byte[] wrong = Enumerable.Repeat((byte)9, Format.AeadKeySize).ToArray();

        var r = SaveFinisher.Finish(target, null, new[] { wrong, Key }, out var used);
        Assert.True(r.Finished, r.Message);
        Assert.Equal(Key, used);
        using var a = Archive.Open(target, Key);
        Assert.Empty(a.Verify());
    }

    [Fact]
    public void Only_wrong_stored_keys_change_nothing()
    {
        string target = StageInterrupted(Key);
        byte[] wrong = Enumerable.Repeat((byte)9, Format.AeadKeySize).ToArray();
        var r = SaveFinisher.Finish(target, null, new[] { wrong }, out _);
        Assert.False(r.Finished);
        Assert.Equal("CandidatesInvalid", r.Reason);
        Assert.NotEmpty(Archive.FindSaveTempFiles(target));
    }

    [Theory]
    [InlineData("set.hba", "set.hba")]
    [InlineData("set.hba.tmp", "set.hba")]
    [InlineData("set.hbap2", "set.hba")]
    [InlineData("set.hbap2.tmp", "set.hba")]
    public void A_picked_part_or_tmp_names_its_primary(string picked, string primary)
    {
        File.WriteAllBytes(Path.Combine(_root, "set.hba"), new byte[] { 0 });
        Assert.Equal(Path.Combine(_root, primary), SaveFinisher.PrimaryOf(Path.Combine(_root, picked)));
    }
}
