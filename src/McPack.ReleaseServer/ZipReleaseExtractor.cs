using System.Buffers;
using System.IO.Compression;
using McPack.Core;

namespace McPack.ReleaseServer;

internal sealed record ZipExtractionResult(int FileCount, long TotalBytes);

internal static class ZipReleaseExtractor
{
    public static async Task<ZipExtractionResult> ExtractAsync(
        string zipPath,
        string stagingRoot,
        long maxBytes,
        int maxFiles,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagingRoot);

        await using var source = new FileStream(
            zipPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileCount = 0;
        var totalBytes = 0L;
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);

        try
        {
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var rawName = entry.FullName.Replace('\\', '/');
                var isDirectory = rawName.EndsWith('/')
                    ? true
                    : string.IsNullOrEmpty(entry.Name);
                var relativePath = rawName.TrimEnd('/');
                if (relativePath.Length == 0)
                {
                    continue;
                }

                if (!ManifestPath.TryValidate(relativePath, out var reason))
                {
                    throw new ReleaseValidationException(
                        $"压缩包内路径不合法：{entry.FullName}（{reason}）");
                }

                if (!seen.Add(relativePath))
                {
                    throw new ReleaseValidationException(
                        $"压缩包内存在重复路径：{relativePath}");
                }

                var targetPath = ManifestPath.ResolveUnderRoot(stagingRoot, relativePath);
                if (isDirectory)
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                if (++fileCount > maxFiles)
                {
                    throw new ReleaseValidationException($"压缩包文件数量超过上限 {maxFiles}。");
                }

                var parent = Path.GetDirectoryName(targetPath);
                if (string.IsNullOrEmpty(parent))
                {
                    throw new ReleaseValidationException($"无法创建目标路径：{relativePath}");
                }

                Directory.CreateDirectory(parent);

                Stream entryStream;
                try
                {
                    entryStream = entry.Open();
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException)
                {
                    throw new ReleaseValidationException(
                        $"无法读取压缩包条目 {relativePath}：{exception.Message}");
                }

                await using (entryStream)
                await using (var target = new FileStream(
                                 targetPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 128 * 1024,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = await entryStream
                               .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                               .ConfigureAwait(false)) > 0)
                    {
                        totalBytes += read;
                        if (totalBytes > maxBytes)
                        {
                            throw new ReleaseValidationException(
                                $"解压后总大小超过上限 {maxBytes} 字节。");
                        }

                        await target
                            .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (InvalidDataException exception)
        {
            throw new ReleaseValidationException($"压缩包损坏或格式不受支持：{exception.Message}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (fileCount == 0)
        {
            throw new ReleaseValidationException("压缩包内没有可发布的文件。");
        }

        return new ZipExtractionResult(fileCount, totalBytes);
    }
}
