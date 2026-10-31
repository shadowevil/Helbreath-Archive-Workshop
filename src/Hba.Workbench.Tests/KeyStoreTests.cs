using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

public class KeyStoreTests
{
    private static byte[] Key(byte fill) => Enumerable.Repeat(fill, Format.AeadKeySize).ToArray();

    [Fact]
    public void Ids_are_sequential_and_never_reused()
    {
        var store = new KeyStore();
        var a = store.Add(Key(1), null, null).Key;
        var b = store.Add(Key(2), null, null).Key;
        Assert.Equal("k1", a.Id);
        Assert.Equal("k2", b.Id);

        Assert.True(store.Remove("k2"));
        Assert.Equal("k3", store.Add(Key(3), null, null).Key.Id);
    }

    [Fact]
    public void Same_bytes_return_the_existing_key()
    {
        var store = new KeyStore();
        var first = store.Add(Key(7), "main", null);
        var again = store.Add(Key(7), "other", null);
        Assert.True(first.Added);
        Assert.False(again.Added);
        Assert.Same(first.Key, again.Key);
        Assert.Equal("main", again.Key.Name); // a non-empty name is not overwritten
        Assert.Single(store.All);
    }

    [Fact]
    public void Wrong_length_is_refused()
    {
        var store = new KeyStore();
        Assert.Throws<ArgumentException>(() => store.Add(new byte[16], null, null));
        Assert.Empty(store.All);
    }

    [Fact]
    public void Default_name_is_the_keyfile_name_else_key_n()
    {
        var store = new KeyStore();
        Assert.Equal("game.key", store.Add(Key(1), null, @"C:\keys\game.key").Key.Name);
        Assert.Equal("key 2", store.Add(Key(2), "  ", null).Key.Name);
    }

    [Fact]
    public void Fingerprint_is_16_upper_hex_of_sha256()
    {
        var bytes = Key(9);
        var key = new KeyStore().Add(bytes, null, null).Key;
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];
        Assert.Equal(expected, key.Fingerprint);
        Assert.Matches("^[0-9A-F]{16}$", key.Fingerprint);
    }

    [Fact]
    public void Stored_bytes_are_a_copy()
    {
        var bytes = Key(4);
        var key = new KeyStore().Add(bytes, null, null).Key;
        bytes[0] = 99;
        Assert.Equal(4, key.Bytes[0]);
    }

    [Fact]
    public void Rename_trims_refuses_blank_and_reports_missing()
    {
        var store = new KeyStore();
        store.Add(Key(1), null, null);
        Assert.True(store.Rename("K1", "  live  ")); // ids match case-insensitively
        Assert.Equal("live", store.Find("k1")!.Name);
        Assert.Throws<ArgumentException>(() => store.Rename("k1", " "));
        Assert.False(store.Rename("k9", "x"));
        Assert.False(store.Remove("k9"));
    }

    [Fact]
    public void Recent_use_orders_used_keys_first_then_newest()
    {
        var store = new KeyStore();
        var k1 = store.Add(Key(1), null, null).Key;
        var k2 = store.Add(Key(2), null, null).Key;
        var k3 = store.Add(Key(3), null, null).Key;
        store.MarkUsed(k1);
        Assert.Equal(new[] { k1, k3, k2 }, store.ByRecentUse());
        store.MarkUsed(k2);
        Assert.Equal(new[] { k2, k1, k3 }, store.ByRecentUse());
    }

    [Fact]
    public void Changed_fires_on_add_rename_remove_only()
    {
        var store = new KeyStore();
        int fired = 0;
        store.Changed += () => fired++;
        store.Add(Key(1), "a", null);
        store.Add(Key(1), "b", null); // existing, already named: no change
        store.Rename("k1", "c");
        store.Remove("k1");
        Assert.Equal(3, fired);
    }
}
