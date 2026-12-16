using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace McPack.Core.Server;

/// <summary>
/// 差异包格式约定（PackMan 生成，ReleaseServer 导入草稿时消费）。
///
/// ZIP 根目录就是发布目录的内容布局：新增/修改的文件按相对路径放入；
/// 删除的文件无法放入 ZIP，改由根目录的 <see cref="MetadataFileName"/> 列出。
/// </summary>
public static class DiffPackage
{
    /// <summary>差异包根目录中的删除清单元数据文件名，导入时不会写入草稿。</summary>
    public const string MetadataFileName = ".mcpack-diff.json";

    public const int FormatVersion = 1;
}

public sealed class DiffPackageMetadata
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public int FormatVersion { get; set; } = DiffPackage.FormatVersion;

    /// <summary>相对发布目录的 POSIX 路径；导入草稿时需要从新版本中移除。</summary>
    public List<string> Deleted { get; set; } = new();

    public byte[] Serialize()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
        var newline = Encoding.UTF8.GetBytes(Environment.NewLine);
        var result = new byte[bytes.Length + newline.Length];
        bytes.CopyTo(result, 0);
        newline.CopyTo(result, bytes.Length);
        return result;
    }

    public static DiffPackageMetadata Deserialize(ReadOnlyMemory<byte> utf8Json)
    {
        var metadata = JsonSerializer.Deserialize<DiffPackageMetadata>(utf8Json.Span, JsonOptions)
            ?? throw new InvalidDataException("差异包元数据内容为空。");

        if (metadata.FormatVersion != DiffPackage.FormatVersion)
        {
            throw new InvalidDataException(
                $"不支持的差异包元数据版本：{metadata.FormatVersion}（支持 {DiffPackage.FormatVersion}）。");
        }

        metadata.Deleted ??= new List<string>();
        return metadata;
    }
}

public sealed record DiffPackageResult(
    string OutputZipPath,
    int PackagedFileCount,
    long PackagedBytes,
    long ZipBytes,
    TimeSpan Elapsed);

/// <summary>
/// 根据目录对比结果写出差异包：包含全部新增/修改文件，以及记录删除清单的元数据文件。
/// 先写入同目录临时文件再原子替换，避免留下半个压缩包。
/// </summary>
public static class DiffPackageWriter
{
    private const int BufferSize = 128 * 1024;

    public static async Task<DiffPackageResult> CreateAsync(
        DiffCompareResult comparison,
        string outputZipPath,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        if (string.IsNullOrWhiteSpace(outputZipPath))
        {
            throw new ArgumentException("差异包输出路径不能为空。", nameof(outputZipPath));
        }

        if (!comparison.HasChanges)
        {
            throw new InvalidOperationException("两个目录之间没有差异，无需生成差异包。");
        }

        var stopwatch = Stopwatch.StartNew();
        var fullOutputPath = Path.GetFullPath(outputZipPath);
        if (Directory.Exists(fullOutputPath))
        {
            throw new ArgumentException("差异包输出路径是一个文件夹，请填写文件路径。", nameof(outputZipPath));
        }

        var directory = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException("差异包输出路径没有父目录。", nameof(outputZipPath));
        Directory.CreateDirectory(directory);

        var fileName = Path.GetFileName(fullOutputPath);
        var tempPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");

        var packaged = comparison.Changes
            .Where(entry => entry.Kind != DiffChangeKind.Deleted)
            .ToArray();
        var metadata = new DiffPackageMetadata
        {
            Deleted = comparison.Changes
                .Where(entry => entry.Kind == DiffChangeKind.Deleted)
                .Select(entry => entry.RelativePath)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList(),
        };

        progress?.Report(new ScanProgress(ScanPhase.Writing, $"正在写入差异包 {fullOutputPath}……"));

        try
        {
            await using (var fileStream = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             BufferSize,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var metadataEntry = archive.CreateEntry(DiffPackage.MetadataFileName, CompressionLevel.Optimal);
                    await using (var metadataStream = metadataEntry.Open())
                    {
                        await metadataStream
                            .WriteAsync(metadata.Serialize(), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    foreach (var entry in packaged)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var sourcePath = ManifestPath.ResolveUnderRoot(comparison.NewDirectory, entry.RelativePath);
                        if (!File.Exists(sourcePath))
                        {
                            throw new FileNotFoundException(
                                $"发布目录中的文件已不存在：{entry.RelativePath}",
                                sourcePath);
                        }

                        var zipEntry = archive.CreateEntry(entry.RelativePath, CompressionLevel.Optimal);
                        await using var entryStream = zipEntry.Open();
                        await using var sourceStream = new FileStream(
                            sourcePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            BufferSize,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await sourceStream.CopyToAsync(entryStream, BufferSize, cancellationToken).ConfigureAwait(false);
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);

            stopwatch.Stop();
            var packagedBytes = packaged.Sum(entry => entry.NewSize);
            var zipBytes = new FileInfo(fullOutputPath).Length;

            progress?.Report(new ScanProgress(
                ScanPhase.Completed,
                $"差异包写入完成：{packaged.Length} 个文件，压缩包 {zipBytes} 字节。"));

            return new DiffPackageResult(
                fullOutputPath,
                packaged.Length,
                packagedBytes,
                zipBytes,
                stopwatch.Elapsed);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
