using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace McPack.Core.Client;

/// <summary>
/// 客户端更新引擎。
///
/// 安全顺序：
/// 1. 下载并严格解析 manifest（路径不合法立即整体中止，绝不落盘）；
/// 2. 校验本地受管文件；
/// 3. 所有需要新增/更新的文件先下载到临时目录并通过 SHA-1、大小校验；
/// 4. 全部下载成功后才开始应用；
/// 5. 条件删除与原子替换；
/// 6. 全部应用成功后才写回状态文件。
/// </summary>
public sealed class UpdateRunner : IDisposable
{
    private sealed class RequestFailedException : Exception
    {
        public RequestFailedException(string message, bool retryable)
            : base(message)
        {
            Retryable = retryable;
        }

        public bool Retryable { get; }
    }

    private sealed record ApplyOutcome(
        int Added,
        int Updated,
        int Removed,
        int Skipped,
        long WrittenBytes,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors);

    private readonly UpdateOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _rootDirectory;
    private readonly string _workDirectory;
    private readonly string _statePath;
    private readonly string _stateTargetPath;

    public UpdateRunner(UpdateOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        _options = options;
        _rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootDirectory));
        if (!Directory.Exists(_rootDirectory))
        {
            throw new DirectoryNotFoundException($"更新根目录不存在：{_rootDirectory}");
        }

        _workDirectory = string.IsNullOrWhiteSpace(options.WorkingDirectory)
            ? _rootDirectory
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WorkingDirectory));
        if (!Directory.Exists(_workDirectory))
        {
            throw new DirectoryNotFoundException($"工作目录不存在：{_workDirectory}");
        }

        ValidateInternalName(options.StateFileName, nameof(options.StateFileName));
        ValidateInternalName(options.TempDirectoryName, nameof(options.TempDirectoryName));
        ValidateInternalName(options.BackupDirectoryName, nameof(options.BackupDirectoryName));
        _statePath = Path.Combine(_workDirectory, options.StateFileName);
        _stateTargetPath = _statePath + ".target";

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(20),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
        }
    }

    public async Task<UpdateResult> RunAsync(
        bool dryRun = false,
        bool force = false,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var warnings = new List<string>();
        var errors = new List<string>();
        var added = 0;
        var updated = 0;
        var removed = 0;
        var skipped = 0;
        var failed = 0;
        var updatedBytes = 0L;
        var packVersion = (string?)null;
        var plan = (UpdatePlan?)null;
        var newManifest = (ManifestDocument?)null;
        string? stagingDirectory = null;

        UpdateResult BuildResult(bool success)
        {
            stopwatch.Stop();
            return new UpdateResult(
                success,
                dryRun,
                packVersion,
                plan,
                added,
                updated,
                removed,
                skipped,
                failed,
                updatedBytes,
                warnings.ToArray(),
                errors.ToArray(),
                stopwatch.Elapsed);
        }

        try
        {
            progress?.Report(new UpdateProgress(UpdatePhase.FetchingManifest, "正在下载服务器 manifest……"));

            byte[] manifestBytes;
            try
            {
                manifestBytes = await FetchManifestAsync(progress, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add($"无法获取服务器 manifest：{exception.Message}");
                failed = 1;
                progress?.Report(new UpdateProgress(UpdatePhase.FetchingManifest, errors[^1]));
                return BuildResult(false);
            }

            try
            {
                newManifest = ManifestJson.Deserialize(manifestBytes);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 解析阶段已经完成全部 manifest 路径合法性检查；此处失败时尚未进行任何文件和状态写入。
                errors.Add($"服务器 manifest 不合法，已中止更新：{exception.Message}");
                failed = 1;
                progress?.Report(new UpdateProgress(UpdatePhase.FetchingManifest, errors[^1]));
                return BuildResult(false);
            }

            packVersion = newManifest.PackVersion;
            progress?.Report(new UpdateProgress(
                UpdatePhase.FetchingManifest,
                $"服务器版本 {newManifest.PackVersion}，共 {newManifest.Files.Count} 个受管文件。"));

            var baseline = await LoadStateAsync(warnings, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(new UpdateProgress(
                UpdatePhase.CheckingLocalFiles,
                "正在核对本地受管文件……"));

            var planWarnings = new List<string>();
            plan = await BuildPlanAsync(
                    newManifest,
                    baseline,
                    force,
                    planWarnings,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            warnings.AddRange(planWarnings);
            skipped = plan.SkippedFiles;

            progress?.Report(new UpdateProgress(
                UpdatePhase.CheckingLocalFiles,
                $"核对完成：需要下载 {plan.Downloads.Count} 个，跳过 {plan.SkippedFiles} 个，待条件删除 {plan.Removals.Count} 个。"));

            if (dryRun)
            {
                added = plan.Downloads.Count(download => download.Kind == DownloadPlanKind.Add);
                updated = plan.Downloads.Count(download => download.Kind == DownloadPlanKind.Update);
                removed = plan.Removals.Count;
                updatedBytes = plan.TotalDownloadBytes;
                progress?.Report(new UpdateProgress(
                    UpdatePhase.Completed,
                    $"试运行：新增 {added} / 更新 {updated} / 删除 {removed} / 跳过 {skipped}。",
                    BytesTotal: updatedBytes));
                return BuildResult(true);
            }

            var stagedFiles = new ConcurrentDictionary<string, string>(PathUtilities.Comparer);

            if (plan.Downloads.Count > 0)
            {
                var tempRoot = Path.Combine(_workDirectory, _options.TempDirectoryName);
                Directory.CreateDirectory(tempRoot);
                stagingDirectory = Path.Combine(
                    tempRoot,
                    "run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" +
                    Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(stagingDirectory);

                var failures = await DownloadAllAsync(
                        plan.Downloads,
                        stagingDirectory,
                        stagedFiles,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (failures.Count > 0)
                {
                    errors.AddRange(failures);
                    failed = failures.Count;
                    progress?.Report(new UpdateProgress(
                        UpdatePhase.Downloading,
                        $"有 {failed} 个文件下载失败，本次不应用任何更改。"));
                    return BuildResult(false);
                }
            }

            var outcome = await ApplyAsync(
                    plan,
                    stagedFiles,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);

            warnings.AddRange(outcome.Warnings);
            errors.AddRange(outcome.Errors);
            added = outcome.Added;
            updated = outcome.Updated;
            removed = outcome.Removed;
            skipped += outcome.Skipped;
            updatedBytes = outcome.WrittenBytes;
            failed = errors.Count;

            if (failed > 0)
            {
                progress?.Report(new UpdateProgress(
                    UpdatePhase.Applying,
                    $"有 {failed} 个操作失败，状态文件不会更新。"));
                return BuildResult(false);
            }

            progress?.Report(new UpdateProgress(UpdatePhase.WritingState, "正在写入本地状态文件……"));
            try
            {
                var stateBytes = ManifestJson.Serialize(newManifest);
                await AtomicFile.WriteAllBytesAsync(_statePath, stateBytes, cancellationToken).ConfigureAwait(false);
                await AtomicFile.WriteAllBytesAsync(
                        _stateTargetPath,
                        Encoding.UTF8.GetBytes(_rootDirectory + Environment.NewLine),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add($"更新已应用，但状态文件写入失败：{exception.Message}");
                failed = 1;
                progress?.Report(new UpdateProgress(UpdatePhase.WritingState, errors[^1]));
                return BuildResult(false);
            }

            progress?.Report(new UpdateProgress(
                UpdatePhase.Completed,
                $"更新完成：新增 {added} / 更新 {updated} / 删除 {removed} / 跳过 {skipped} / 警告 {warnings.Count}。"));
            return BuildResult(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            errors.Add($"更新失败：{exception.Message}");
            failed = Math.Max(1, errors.Count);
            progress?.Report(new UpdateProgress(UpdatePhase.Completed, errors[^1]));
            return BuildResult(false);
        }
        finally
        {
            DeleteStagingDirectory(stagingDirectory);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<byte[]> FetchManifestAsync(
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var attempts = _options.RetryCount + 1;
        var lastError = "未知错误";

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var timeout = CreateTimeoutToken(cancellationToken, _options.ManifestRequestTimeout);
                using var request = CreateRequest(_options.ManifestUri);
                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    throw new RequestFailedException(
                        $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                        IsTransientStatusCode(response.StatusCode));
                }

                return await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var (retryable, message) = ClassifyDownloadException(exception);
                lastError = message;

                if (!retryable || attempt >= attempts)
                {
                    break;
                }

                progress?.Report(new UpdateProgress(
                    UpdatePhase.FetchingManifest,
                    $"manifest 下载失败，准备第 {attempt + 1} 次尝试：{lastError}"));
                await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException(lastError);
    }

    private async Task<ManifestDocument?> LoadStateAsync(
        List<string> warnings,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_statePath))
        {
            return null;
        }

        if (File.Exists(_stateTargetPath))
        {
            try
            {
                var storedTarget = (await File.ReadAllTextAsync(
                        _stateTargetPath,
                        Encoding.UTF8,
                        cancellationToken)
                    .ConfigureAwait(false)).Trim();

                if (storedTarget.Length > 0)
                {
                    var normalizedTarget = Path.TrimEndingDirectorySeparator(
                        Path.GetFullPath(storedTarget));
                    if (!PathUtilities.AreEqual(normalizedTarget, _rootDirectory))
                    {
                        var mismatchWarning =
                            $"本地状态属于另一个目标目录（{normalizedTarget}），本次按首次安装处理且不删除旧文件。";
                        warnings.Add(mismatchWarning);
                        progress?.Report(new UpdateProgress(
                            UpdatePhase.CheckingLocalFiles,
                            mismatchWarning));
                        return null;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var markerWarning =
                    $"本地状态目标目录标记无法读取，本次按首次安装处理且不删除旧文件：{exception.Message}";
                warnings.Add(markerWarning);
                progress?.Report(new UpdateProgress(
                    UpdatePhase.CheckingLocalFiles,
                    markerWarning));
                return null;
            }
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(_statePath, cancellationToken).ConfigureAwait(false);
            return ManifestJson.Deserialize(bytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var warning = $"本地状态文件无法读取，本次按首次安装处理且不删除旧文件：{exception.Message}";
            warnings.Add(warning);
            progress?.Report(new UpdateProgress(UpdatePhase.CheckingLocalFiles, warning));
            return null;
        }
    }

    private async Task<UpdatePlan> BuildPlanAsync(
        ManifestDocument remoteManifest,
        ManifestDocument? baseline,
        bool force,
        List<string> warnings,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var remoteEntries = remoteManifest.Files
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        var needsDownload = new bool[remoteEntries.Length];
        var localWarnings = new ConcurrentQueue<string>();

        if (force)
        {
            Array.Fill(needsDownload, true);
            progress?.Report(new UpdateProgress(
                UpdatePhase.CheckingLocalFiles,
                "强制模式：跳过本地文件校验，所有远端文件都会重新下载。",
                0,
                remoteEntries.Length));
        }
        else if (remoteEntries.Length > 0)
        {
            var completed = 0;
            progress?.Report(new UpdateProgress(
                UpdatePhase.CheckingLocalFiles,
                $"正在校验 {remoteEntries.Length} 个本地受管文件……",
                0,
                remoteEntries.Length));

            await Parallel.ForEachAsync(
                Enumerable.Range(0, remoteEntries.Length),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = _options.MaxConcurrency,
                    CancellationToken = cancellationToken,
                },
                async (index, token) =>
                {
                    var path = remoteEntries[index].Key;
                    var remoteFile = remoteEntries[index].Value;
                    var needs = false;

                    try
                    {
                        var targetPath = ManifestPath.ResolveUnderRoot(_rootDirectory, path);
                        if (!File.Exists(targetPath))
                        {
                            needs = true;
                        }
                        else
                        {
                            var fileInfo = new FileInfo(targetPath);
                            if (fileInfo.Length != remoteFile.Size)
                            {
                                needs = true;
                            }
                            else
                            {
                                var digest = await FileHasher.ComputeAsync(targetPath, token).ConfigureAwait(false);
                                needs = !string.Equals(
                                    digest.Sha1,
                                    remoteFile.Sha1,
                                    StringComparison.Ordinal);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        // 读不了本地文件时不假装它是最新的；安排重新下载，真正的写入问题会在应用阶段报告。
                        localWarnings.Enqueue($"{path}: 本地文件校验失败，将重新下载（{exception.Message}）");
                        needs = true;
                    }

                    needsDownload[index] = needs;
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(new UpdateProgress(
                        UpdatePhase.CheckingLocalFiles,
                        path,
                        done,
                        remoteEntries.Length));
                }).ConfigureAwait(false);
        }
        else
        {
            progress?.Report(new UpdateProgress(
                UpdatePhase.CheckingLocalFiles,
                "远端 manifest 没有受管文件。"));
        }

        warnings.AddRange(localWarnings.OrderBy(message => message, StringComparer.Ordinal));

        var baselineLookup = new Dictionary<string, ManifestFileInfo>(PathUtilities.Comparer);
        if (baseline is not null)
        {
            foreach (var (path, file) in baseline.Files)
            {
                baselineLookup[path] = file;
            }
        }

        var downloads = new List<DownloadPlanItem>();
        var skipped = 0;
        for (var index = 0; index < remoteEntries.Length; index++)
        {
            if (!needsDownload[index])
            {
                skipped++;
                continue;
            }

            var (path, remoteFile) = remoteEntries[index];
            downloads.Add(new DownloadPlanItem(
                path,
                baselineLookup.ContainsKey(path) ? DownloadPlanKind.Update : DownloadPlanKind.Add,
                remoteFile));
        }

        var remotePaths = new HashSet<string>(
            remoteManifest.Files.Keys,
            PathUtilities.Comparer);

        var removals = baseline is null
            ? Array.Empty<RemovePlanItem>()
            : baseline.Files
                .Where(pair => !remotePaths.Contains(pair.Key))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new RemovePlanItem(pair.Key, pair.Value))
                .ToArray();

        return new UpdatePlan(downloads, removals, skipped, force);
    }

    private async Task<IReadOnlyList<string>> DownloadAllAsync(
        IReadOnlyList<DownloadPlanItem> downloads,
        string stagingDirectory,
        ConcurrentDictionary<string, string> stagedFiles,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var failures = new ConcurrentBag<string>();
        var processed = 0;
        var processedBytes = 0L;
        var totalBytes = downloads.Sum(download => download.RemoteFile.Size);
        var baseUri = BuildBaseUri(_options.ManifestUri);

        progress?.Report(new UpdateProgress(
            UpdatePhase.Downloading,
            $"开始下载 {downloads.Count} 个文件……",
            0,
            downloads.Count,
            0,
            totalBytes));

        await Parallel.ForEachAsync(
            Enumerable.Range(0, downloads.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = _options.MaxConcurrency,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var download = downloads[index];
                var stagedPath = Path.Combine(stagingDirectory, $"{index:D6}.download");
                var downloadUrl = string.Empty;

                try
                {
                    var downloadUri = BuildDownloadUri(baseUri, download.Path);
                    downloadUrl = downloadUri.ToString();
                    await DownloadFileWithRetriesAsync(
                            download,
                            downloadUri,
                            stagedPath,
                            progress,
                            token)
                        .ConfigureAwait(false);
                    stagedFiles[download.Path] = stagedPath;
                    var bytes = Interlocked.Add(ref processedBytes, download.RemoteFile.Size);
                    var done = Interlocked.Increment(ref processed);
                    progress?.Report(new UpdateProgress(
                        UpdatePhase.Downloading,
                        $"已下载：{download.Path}",
                        done,
                        downloads.Count,
                        bytes,
                        totalBytes));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    failures.Add($"{download.Path}: 下载失败（{downloadUrl}）：{exception.Message}");
                    var done = Interlocked.Increment(ref processed);
                    progress?.Report(new UpdateProgress(
                        UpdatePhase.Downloading,
                        $"下载失败：{download.Path}（{exception.Message}）",
                        done,
                        downloads.Count,
                        Interlocked.Read(ref processedBytes),
                        totalBytes));
                }
            }).ConfigureAwait(false);

        return failures.OrderBy(message => message, StringComparer.Ordinal).ToArray();
    }

    private async Task DownloadFileWithRetriesAsync(
        DownloadPlanItem download,
        Uri downloadUri,
        string stagedPath,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var attempts = _options.RetryCount + 1;
        var lastError = "未知错误";

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDelete(stagedPath);

            try
            {
                using var timeout = CreateTimeoutToken(cancellationToken, _options.FileRequestTimeout);
                using var request = CreateRequest(downloadUri);
                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    throw new RequestFailedException(
                        $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                        IsTransientStatusCode(response.StatusCode));
                }

                await using var source = await response.Content
                    .ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);
                await using var target = new FileStream(
                    stagedPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                long totalBytes = 0;

                try
                {
                    int read;
                    while ((read = await source
                               .ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token)
                               .ConfigureAwait(false)) > 0)
                    {
                        await target
                            .WriteAsync(buffer.AsMemory(0, read), timeout.Token)
                            .ConfigureAwait(false);
                        hasher.AppendData(buffer, 0, read);
                        totalBytes += read;
                    }

                    await target.FlushAsync(timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                var actualSha1 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (totalBytes != download.RemoteFile.Size ||
                    !string.Equals(actualSha1, download.RemoteFile.Sha1, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"下载校验失败（期望 size={download.RemoteFile.Size}, sha1={download.RemoteFile.Sha1}；" +
                        $"实际 size={totalBytes}, sha1={actualSha1}）");
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                TryDelete(stagedPath);
                var (retryable, message) = ClassifyDownloadException(exception);
                lastError = message;

                if (!retryable || attempt >= attempts)
                {
                    break;
                }

                progress?.Report(new UpdateProgress(
                    UpdatePhase.Downloading,
                    $"下载失败，准备第 {attempt + 1} 次尝试：{download.Path}（{lastError}）"));
                await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException(lastError);
    }

    private async Task<ApplyOutcome> ApplyAsync(
        UpdatePlan plan,
        IReadOnlyDictionary<string, string> stagedFiles,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var errors = new List<string>();
        var added = 0;
        var updated = 0;
        var removed = 0;
        var skipped = 0;
        var writtenBytes = 0L;
        var totalOperations = plan.Removals.Count + plan.Downloads.Count;
        var completed = 0;

        string? backupRunDirectory = null;
        if (_options.BackupRemovedFiles)
        {
            backupRunDirectory = Path.Combine(
                _workDirectory,
                _options.BackupDirectoryName,
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        }

        progress?.Report(new UpdateProgress(
            UpdatePhase.Applying,
            $"开始应用更改：删除 {plan.Removals.Count} 个，写入 {plan.Downloads.Count} 个……",
            0,
            totalOperations));

        foreach (var removal in plan.Removals)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var targetPath = ManifestPath.ResolveUnderRoot(_rootDirectory, removal.Path);

                if (!File.Exists(targetPath))
                {
                    skipped++;
                    if (Directory.Exists(targetPath))
                    {
                        warnings.Add($"保留非文件路径：{removal.Path}（目标路径已是目录）");
                    }
                }
                else
                {
                    FileDigest digest;
                    try
                    {
                        digest = await FileHasher.ComputeAsync(targetPath, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        warnings.Add($"保留无法校验的文件：{removal.Path}（{exception.Message}）");
                        progress?.Report(new UpdateProgress(
                            UpdatePhase.Applying,
                            $"保留：{removal.Path}（{exception.Message}）",
                            ++completed,
                            totalOperations));
                        continue;
                    }

                    if (!string.Equals(digest.Sha1, removal.BaselineFile.Sha1, StringComparison.Ordinal))
                    {
                        warnings.Add(
                            $"保留玩家修改过的文件：{removal.Path}（当前 SHA-1 与上次安装状态不一致）");
                    }
                    else
                    {
                        if (backupRunDirectory is not null)
                        {
                            try
                            {
                                var backupPath = ManifestPath.ResolveUnderRoot(backupRunDirectory, removal.Path);
                                var backupParent = Path.GetDirectoryName(backupPath);
                                if (!string.IsNullOrEmpty(backupParent))
                                {
                                    Directory.CreateDirectory(backupParent);
                                }

                                File.Copy(targetPath, backupPath, overwrite: false);
                            }
                            catch (Exception exception)
                            {
                                errors.Add($"删除前备份失败，已保留：{removal.Path}（{exception.Message}）");
                                progress?.Report(new UpdateProgress(
                                    UpdatePhase.Applying,
                                    $"备份失败：{removal.Path}",
                                    ++completed,
                                    totalOperations));
                                continue;
                            }
                        }

                        File.Delete(targetPath);
                        removed++;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add($"{removal.Path}: 删除失败：{exception.Message}");
            }

            completed++;
            progress?.Report(new UpdateProgress(
                UpdatePhase.Applying,
                $"处理删除：{removal.Path}",
                completed,
                totalOperations));
        }

        foreach (var download in plan.Downloads)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!stagedFiles.TryGetValue(download.Path, out var stagedPath) ||
                    !File.Exists(stagedPath))
                {
                    throw new IOException("下载暂存文件不存在。");
                }

                var targetPath = ManifestPath.ResolveUnderRoot(_rootDirectory, download.Path);
                var parentDirectory = Path.GetDirectoryName(targetPath);
                if (string.IsNullOrEmpty(parentDirectory))
                {
                    throw new IOException("目标路径没有父目录。");
                }

                Directory.CreateDirectory(parentDirectory);
                if (Directory.Exists(targetPath))
                {
                    throw new IOException("目标路径已是一个目录，无法替换为文件。");
                }

                var targetTempPath = Path.Combine(
                    parentDirectory,
                    "." + Path.GetFileName(targetPath) + ".mcpack-new-" + Guid.NewGuid().ToString("N") + ".tmp");

                try
                {
                    File.Copy(stagedPath, targetTempPath, overwrite: false);
                    File.Move(targetTempPath, targetPath, overwrite: true);
                }
                finally
                {
                    TryDelete(targetTempPath);
                }

                if (download.Kind == DownloadPlanKind.Add)
                {
                    added++;
                }
                else
                {
                    updated++;
                }

                writtenBytes += download.RemoteFile.Size;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add($"{download.Path}: 写入失败：{exception.Message}");
            }

            completed++;
            progress?.Report(new UpdateProgress(
                UpdatePhase.Applying,
                $"处理写入：{download.Path}",
                completed,
                totalOperations));
        }

        return new ApplyOutcome(added, updated, removed, skipped, writtenBytes, warnings, errors);
    }

    private static void ValidateOptions(UpdateOptions options)
    {
        if (!options.ManifestUri.IsAbsoluteUri ||
            (options.ManifestUri.Scheme != Uri.UriSchemeHttp &&
             options.ManifestUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("ManifestUri 必须是 http 或 https 绝对地址。", nameof(options));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(options.RootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.UserAgent);

        if (options.MaxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency 至少为 1。");
        }

        if (options.RetryCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RetryCount 不能为负数。");
        }

        if (options.RetryBaseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RetryBaseDelay 不能为负数。");
        }

        if (options.ManifestRequestTimeout <= TimeSpan.Zero ||
            options.FileRequestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "请求超时必须大于 0。");
        }
    }

    private static void ValidateInternalName(string name, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name is "." or ".." ||
            !string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"{propertyName} 必须是合法的单层文件名/目录名。", propertyName);
        }
    }

    private static HttpRequestMessage CreateRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.Pragma.Add(new NameValueHeaderValue("no-cache"));
        return request;
    }

    private static CancellationTokenSource CreateTimeoutToken(
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private static (bool Retryable, string Message) ClassifyDownloadException(Exception exception)
    {
        return exception switch
        {
            RequestFailedException requestFailed => (requestFailed.Retryable, requestFailed.Message),
            OperationCanceledException => (true, "请求超时"),
            HttpRequestException httpRequest => (true, httpRequest.Message),
            InvalidDataException invalidData => (true, invalidData.Message),
            IOException io => (true, io.Message),
            _ => (false, exception.Message),
        };
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        var numericCode = (int)statusCode;
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
               numericCode >= 500;
    }

    private async Task DelayBeforeRetryAsync(int failedAttempt, CancellationToken cancellationToken)
    {
        var delayMilliseconds = Math.Min(
            _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, failedAttempt - 1),
            10_000);
        if (delayMilliseconds > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static Uri BuildBaseUri(Uri manifestUri)
    {
        var builder = new UriBuilder(manifestUri)
        {
            Query = string.Empty,
            Fragment = string.Empty,
        };

        var slash = builder.Path.LastIndexOf('/');
        builder.Path = slash >= 0 ? builder.Path[..(slash + 1)] : "/";
        return builder.Uri;
    }

    private static Uri BuildDownloadUri(Uri baseUri, string relativePath)
    {
        var encodedPath = string.Join(
            "/",
            relativePath.Split('/').Select(Uri.EscapeDataString));
        return new Uri(baseUri, encodedPath);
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

    private static void DeleteStagingDirectory(string? stagingDirectory)
    {
        if (string.IsNullOrWhiteSpace(stagingDirectory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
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
