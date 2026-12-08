using System.Security.Cryptography;

namespace McPack.Core.Tests;

public sealed class FileHasherTests
{
    [Fact]
    public void Compute_matches_known_sha1_and_size()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("abc.txt", "abc");

        var digest = FileHasher.Compute(path);

        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", digest.Sha1);
        Assert.Equal(3, digest.Size);
    }

    [Fact]
    public async Task ComputeAsync_matches_known_sha1_and_size()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("abc.txt", "abc");

        var digest = await FileHasher.ComputeAsync(path);

        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", digest.Sha1);
        Assert.Equal(3, digest.Size);
    }

    [Fact]
    public void Compute_hashes_empty_file()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("empty.bin", Array.Empty<byte>());

        var digest = FileHasher.Compute(path);

        Assert.Equal("da39a3ee5e6b4b0d3255bfef95601890afd80709", digest.Sha1);
        Assert.Equal(0, digest.Size);
    }

    [Fact]
    public async Task ComputeAsync_hashes_content_larger_than_internal_buffer()
    {
        using var temp = new TempDirectory();
        var content = new byte[300_000];
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(i * 31 % 251);
        }

        var expected = Convert.ToHexString(SHA1.HashData(content)).ToLowerInvariant();
        var path = temp.WriteFile("large.bin", content);

        var digest = await FileHasher.ComputeAsync(path);

        Assert.Equal(expected, digest.Sha1);
        Assert.Equal(content.LongLength, digest.Size);
    }
}
