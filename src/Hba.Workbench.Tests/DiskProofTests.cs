using System.Security.Cryptography;
using Xunit;

namespace Hba.Workbench.Tests;

// The streamed disk proof gives the same size and SHA-256 as a whole-file read, across buffer edges.
public sealed class DiskProofTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public DiskProofTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Write(string name, int length)
    {
        string file = Path.Combine(_root, name);
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        File.WriteAllBytes(file, bytes);
        return file;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(3 * 4096 + 7)]
    public void Hash_matches_a_whole_file_read_across_buffer_edges(int length)
    {
        string file = Write($"f{length}.bin", length);
        var (bytes, sha) = DiskProof.Hash(file, new byte[4096]);
        byte[] all = File.ReadAllBytes(file);
        Assert.Equal(all.LongLength, bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(all)).ToLowerInvariant(), sha);
    }

    [Fact]
    public void Read_lists_every_file_with_its_full_path_size_and_hash()
    {
        string a = Write("a.hba", 3_000_000); // spans several 1 MiB buffers
        string b = Write("a.hbap1", 10);
        var proof = DiskProof.Read(new[] { a, b });
        Assert.Equal(2, proof.Count);
        Assert.Equal(Path.GetFullPath(a), proof[0].Path);
        Assert.Equal(3_000_000, proof[0].Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a))).ToLowerInvariant(), proof[0].Sha256);
        Assert.Equal(10, proof[1].Bytes);
    }

    [Fact]
    public void Read_of_a_missing_file_throws_for_the_save_to_report()
    {
        Assert.ThrowsAny<IOException>(() => DiskProof.Read(new[] { Path.Combine(_root, "missing.hba") }));
    }
}
