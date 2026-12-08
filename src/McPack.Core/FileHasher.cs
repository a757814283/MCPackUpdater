using System.Security.Cryptography;

namespace McPack.Core;

/// <summary>
/// 文件的 SHA-1 和字节数。
/// </summary>
public readonly record struct FileDigest(string Sha1, long Size);

/// <summary>
/// 按流式计算文件 SHA-1，供 manifest 生成和客户端下载校验共用。
/// </summary>
public static class FileHasher
{
    private const int BufferSize = 128 * 1024;

    public static FileDigest Compute(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.SequentialScan);

        var size = stream.Length;
        var hash = SHA1.HashData(stream);
        return new FileDigest(ToLowerHex(hash), size);
    }

    public static async Task<FileDigest> ComputeAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var size = stream.Length;
        var hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return new FileDigest(ToLowerHex(hash), size);
    }

    private static string ToLowerHex(byte[] hash)
    {
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
