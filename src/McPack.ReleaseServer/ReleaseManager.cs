using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using McPack.Core;
using McPack.Core.Server;

namespace McPack.ReleaseServer;

public sealed class ReleaseManager
{
    private const int MaxVersionLength = 64;

    /// <summary>
    /// 草稿目录位于 overrides 根目录下，以便发布时直接 rename 进 latest（同一文件系统）。
    /// 前缀以 .mcpack- 开头，公开访问和版本发现都会跳过它。
    /// </summary>
    private const string DraftDirectoryName = ".mcpack-draft";

    private const string RootManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions StateJsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ReleaseServerOptions _options;
    private readonly ILogger<ReleaseManager> _logger;
    private readonly string _overridesRoot;
    private readonly string _latestRoot;
    private readonly string _draftRoot;
    private readonly string _draftStateFilePath;
    private readonly string _stateRoot;
    private readonly string _stateFilePath;
    private readonly string _changesRoot;
    private readonly string _uploadsRoot;
    private readonly ExcludePatternStore _excludeStore;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly object _stateLock = new();

    private ReleaseStateDocument _state = new();
    private volatile IReadOnlyList<string> _excludePatterns = Array.Empty<string>();
    private volatile bool _initialized;

    public ReleaseManager(ReleaseServerOptions options, ILogger<ReleaseManager> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;

        _overridesRoot = Path.TrimEndingDirectorySeparator(options.OverridesRoot);
        _latestRoot = Path.Combine(_overridesRoot, "latest");
        _draftRoot = Path.Combine(_overridesRoot, DraftDirectoryName);
        _stateRoot = Path.TrimEndingDirectorySeparator(options.StateRoot);
        _stateFilePath = Path.Combine(_stateRoot, "state.json");
        _draftStateFilePath = Path.Combine(_stateRoot, "draft.json");
        _changesRoot = Path.Combine(_stateRoot, "changes");
        _uploadsRoot = Path.Combine(_stateRoot, "uploads");
        _excludeStore = new ExcludePatternStore(Path.Combine(_stateRoot, "excludes.txt"));
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initializeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(_overridesRoot);
            Directory.CreateDirectory(_stateRoot);
            Directory.CreateDirectory(_changesRoot);
            Directory.CreateDirectory(_uploadsRoot);

            _excludePatterns = await _excludeStore
                .LoadOrCreateAsync(DefaultReleaseExcludes.Patterns, cancellationToken)
                .ConfigureAwait(false);

            var state = await TryLoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                state = await BootstrapAsync(cancellationToken).ConfigureAwait(false);
                await SaveStateAsync(state, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var changed = await ReconcileAsync(state, cancellationToken).ConfigureAwait(false);
                if (changed)
                {
                    await SaveStateAsync(state, cancellationToken).ConfigureAwait(false);
                }
            }

            lock (_stateLock)
            {
                _state = state;
            }

            _initialized = true;
            _logger.LogInformation(
                "Release manager initialized. current={CurrentVersion}, versions={VersionCount}, excludes={ExcludeCount}, overrides={OverridesRoot}",
                state.CurrentVersion,
                state.Versions.Count,
                _excludePatterns.Count,
                _overridesRoot);
        }
        finally
        {
            _initializeLock.Release();
        }
    }

    public async Task<ReleaseStatusDto> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        string currentVersion;
        List<ReleaseVersionRecord> versions;

        lock (_stateLock)
        {
            currentVersion = _state.CurrentVersion;
            versions = _state.Versions
                .Select(version => new ReleaseVersionRecord
                {
                    Version = version.Version,
                    PublishedAt = version.PublishedAt,
                    ArchivedAt = version.ArchivedAt,
                    FileCount = version.FileCount,
                    TotalBytes = version.TotalBytes,
                    ChangeFileName = version.ChangeFileName,
                    ChangeSummary = version.ChangeSummary,
                })
                .ToList();
        }

        var versionDtos = versions
            .OrderByDescending(version => version.PublishedAt)
            .ThenByDescending(version => version.Version, StringComparer.OrdinalIgnoreCase)
            .Select(version =>
            {
                var isCurrent = string.Equals(
                    version.Version,
                    currentVersion,
                    StringComparison.OrdinalIgnoreCase);

                return new ReleaseVersionDto(
                    version.Version,
                    isCurrent,
                    version.PublishedAt,
                    version.ArchivedAt,
                    version.FileCount,
                    version.TotalBytes,
                    BuildManifestUrl(version.Version, isCurrent),
                    version.ChangeSummary);
            })
            .ToArray();

        return new ReleaseStatusDto(
            currentVersion,
            BuildManifestUrl(currentVersion, isCurrent: true),
            _options.PublicPrefix,
            _options.MaxUploadBytes,
            versionDtos);
    }

    public async Task<ReleaseChangeRecord?> GetChangeAsync(
        string version,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var requested = version?.Trim() ?? string.Empty;
        if (requested.Length == 0)
        {
            return null;
        }

        ReleaseVersionRecord? record;
        lock (_stateLock)
        {
            record = _state.Versions.FirstOrDefault(item =>
                string.Equals(item.Version, requested, StringComparison.OrdinalIgnoreCase));
        }

        if (record?.ChangeFileName is null)
        {
            return null;
        }

        var fileName = Path.GetFileName(record.ChangeFileName);
        if (!string.Equals(fileName, record.ChangeFileName, StringComparison.Ordinal))
        {
            return null;
        }

        var changesPath = Path.Combine(_changesRoot, fileName);
        if (!File.Exists(changesPath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(changesPath, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            return JsonSerializer.Deserialize<ReleaseChangeRecord>(json, StateJsonOptions);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Failed to read change record {Version}", requested);
            return null;
        }
    }

    public async Task<IReadOnlyList<string>> GetExcludePatternsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return _excludePatterns.ToArray();
    }

    /// <summary>
    /// 保存排除规则。规则只会影响之后发布或手动重建的 manifest，不会自动重算当前 latest。
    /// </summary>
    public async Task<IReadOnlyList<string>> SetExcludePatternsAsync(
        IEnumerable<string>? patterns,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var normalized = ExcludePatternStore.Normalize(patterns);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _excludeStore.SaveAsync(normalized, cancellationToken).ConfigureAwait(false);
            _excludePatterns = normalized;
        }
        finally
        {
            _publishLock.Release();
        }

        _logger.LogInformation("Updated release exclude patterns: count={Count}", normalized.Count);
        return normalized;
    }

    public async Task<PublishReleaseResponse> PublishAsync(
        string version,
        Stream zipStream,
        long? contentLength,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var newVersion = version?.Trim() ?? string.Empty;
        if (!IsValidVersionName(newVersion))
        {
            throw new ReleaseValidationException(
                "版本号不合法。只允许单层文件夹名，不能是 latest，长度不超过 64。");
        }

        if (contentLength is long declaredLength && declaredLength > _options.MaxUploadBytes)
        {
            throw new ReleaseValidationException(
                $"上传文件超过大小上限 {_options.MaxUploadBytes} 字节。");
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureNoDraft();

            ReleaseStateDocument workingState;
            lock (_stateLock)
            {
                workingState = CloneState(_state);
            }

            workingState.Versions ??= new List<ReleaseVersionRecord>();
            var excludePatterns = _excludePatterns;

            var hasLatest = Directory.Exists(_latestRoot);
            ManifestDocument? oldManifest = null;
            if (hasLatest)
            {
                var oldManifestPath = Path.Combine(_latestRoot, "manifest.json");
                if (!File.Exists(oldManifestPath))
                {
                    throw new ReleaseConflictException(
                        "当前 latest 缺少 manifest.json，无法安全归档旧版本，拒绝发布。");
                }

                try
                {
                    oldManifest = await LoadManifestAsync(oldManifestPath, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is ManifestException or IOException or UnauthorizedAccessException)
                {
                    throw new ReleaseConflictException(
                        "当前 latest 的 manifest.json 无法读取，拒绝发布：" + exception.Message);
                }
            }

            var previousVersion = workingState.CurrentVersion?.Trim() ?? string.Empty;
            if (previousVersion.Length == 0 && oldManifest is not null)
            {
                previousVersion = oldManifest.PackVersion.Trim();
            }

            if (!hasLatest && previousVersion.Length > 0)
            {
                throw new ReleaseConflictException(
                    "状态记录显示已有一个 latest，但磁盘上的 latest 文件夹不存在。请先恢复后再发布。");
            }

            if (hasLatest && previousVersion.Length == 0)
            {
                throw new ReleaseConflictException("无法确定当前 latest 的版本号，拒绝覆盖。");
            }

            if (hasLatest && !IsValidVersionName(previousVersion))
            {
                throw new ReleaseConflictException(
                    $"当前版本号 \"{previousVersion}\" 不能用作归档文件夹名，拒绝发布。");
            }

            if (string.Equals(newVersion, previousVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseConflictException($"版本 {newVersion} 已经是当前版本。");
            }

            if (workingState.Versions.Any(item =>
                    string.Equals(item.Version, newVersion, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ReleaseConflictException($"版本 {newVersion} 已存在于历史记录中。");
            }

            if (VersionDirectoryExists(newVersion))
            {
                throw new ReleaseConflictException($"版本目录 {newVersion} 已存在。");
            }

            string? archivePath = null;
            if (hasLatest)
            {
                archivePath = Path.Combine(_overridesRoot, previousVersion);
                if (Directory.Exists(archivePath) || File.Exists(archivePath))
                {
                    throw new ReleaseConflictException(
                        $"归档目录 {previousVersion} 已存在，无法安全归档当前 latest。");
                }
            }

            var now = DateTimeOffset.UtcNow;
            var operationId = Guid.NewGuid().ToString("N");
            var tempZipPath = Path.Combine(_uploadsRoot, operationId + ".zip");
            var stagingPath = Path.Combine(_overridesRoot, ".mcpack-staging-" + operationId);
            var changeFileName = newVersion + ".json";
            var changePath = Path.Combine(_changesRoot, changeFileName);

            try
            {
                await CopyUploadToFileAsync(
                        zipStream,
                        tempZipPath,
                        _options.MaxUploadBytes,
                        cancellationToken)
                    .ConfigureAwait(false);

                await ZipReleaseExtractor.ExtractAsync(
                        tempZipPath,
                        stagingPath,
                        _options.MaxExtractedBytes,
                        _options.MaxFileCount,
                        cancellationToken)
                    .ConfigureAwait(false);

                var stagingManifestPath = Path.Combine(stagingPath, "manifest.json");
                GenerateResult generated;
                try
                {
                    generated = await ManifestGenerator.GenerateAsync(
                            new GenerateOptions
                            {
                                SourceDirectory = stagingPath,
                                PackVersion = newVersion,
                                OutputManifestPath = stagingManifestPath,
                                ExcludePatterns = excludePatterns,
                                MaxConcurrency = _options.HashConcurrency,
                            },
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is ManifestException or IOException or UnauthorizedAccessException)
                {
                    throw new ReleaseValidationException("生成 manifest 失败：" + exception.Message);
                }

                if (generated.Scan.IncludedFileCount == 0)
                {
                    throw new ReleaseValidationException(
                        "压缩包中没有可发布的文件：除了 manifest.json 外，其余文件都被排除规则过滤掉了。");
                }

                var changeRecord = BuildChangeRecord(
                    oldManifest,
                    generated.Manifest,
                    newVersion,
                    hasLatest ? previousVersion : null,
                    now);

                await WriteJsonAsync(changePath, changeRecord, cancellationToken).ConfigureAwait(false);

                try
                {
                    if (hasLatest)
                    {
                        Directory.Move(_latestRoot, archivePath!);
                    }

                    try
                    {
                        Directory.Move(stagingPath, _latestRoot);
                    }
                    catch
                    {
                        if (hasLatest && archivePath is not null && Directory.Exists(archivePath))
                        {
                            Directory.Move(archivePath, _latestRoot);
                        }

                        TryDeleteFile(changePath);
                        throw;
                    }
                }
                catch
                {
                    TryDeleteFile(changePath);
                    throw;
                }

                var publishedVersion = new ReleaseVersionRecord
                {
                    Version = newVersion,
                    PublishedAt = now,
                    ArchivedAt = null,
                    FileCount = generated.Manifest.Files.Count,
                    TotalBytes = generated.Manifest.Files.Values.Sum(file => file.Size),
                    ChangeFileName = changeFileName,
                    ChangeSummary = new ReleaseChangeSummary(
                        changeRecord.Added,
                        changeRecord.Updated,
                        changeRecord.Removed,
                        changeRecord.Unchanged),
                };

                if (hasLatest)
                {
                    var archivedEntry = workingState.Versions.FirstOrDefault(item =>
                        string.Equals(item.Version, previousVersion, StringComparison.OrdinalIgnoreCase));

                    if (archivedEntry is null)
                    {
                        archivedEntry = new ReleaseVersionRecord
                        {
                            Version = previousVersion,
                            PublishedAt = ParseManifestTime(oldManifest!) ?? now,
                            FileCount = oldManifest!.Files.Count,
                            TotalBytes = oldManifest.Files.Values.Sum(file => file.Size),
                        };
                        workingState.Versions.Add(archivedEntry);
                    }

                    archivedEntry.ArchivedAt = now;
                }

                workingState.CurrentVersion = newVersion;
                workingState.UpdatedAt = now;
                workingState.Versions.Add(publishedVersion);

                try
                {
                    await SaveStateAsync(workingState, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Saving state failed after publishing {Version}; rolling back.", newVersion);

                    // 尽力回滚目录：把新 latest 放回 staging，再把归档版本恢复为 latest。
                    try
                    {
                        if (Directory.Exists(_latestRoot))
                        {
                            Directory.Move(_latestRoot, stagingPath);
                        }

                        if (hasLatest && archivePath is not null && Directory.Exists(archivePath))
                        {
                            Directory.Move(archivePath, _latestRoot);
                        }

                        if (Directory.Exists(stagingPath))
                        {
                            Directory.Delete(stagingPath, recursive: true);
                        }
                    }
                    catch (Exception rollbackException)
                    {
                        _logger.LogCritical(rollbackException, "Rollback after state failure also failed.");
                    }

                    TryDeleteFile(changePath);
                    throw;
                }

                lock (_stateLock)
                {
                    _state = workingState;
                }

                _logger.LogInformation(
                    "Published {Version}: files={FileCount}, bytes={TotalBytes}, added={Added}, updated={Updated}, removed={Removed}",
                    newVersion,
                    publishedVersion.FileCount,
                    publishedVersion.TotalBytes,
                    changeRecord.Added,
                    changeRecord.Updated,
                    changeRecord.Removed);

                return new PublishReleaseResponse(
                    newVersion,
                    BuildManifestUrl(newVersion, isCurrent: true),
                    publishedVersion.ChangeSummary!);
            }
            finally
            {
                TryDeleteFile(tempZipPath);
                if (Directory.Exists(stagingPath))
                {
                    try
                    {
                        Directory.Delete(stagingPath, recursive: true);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "Failed to clean staging directory {StagingPath}", stagingPath);
                    }
                }
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>
    /// 按当前排除规则重新扫描 latest 并重写 manifest.json。版本号保持不变，不归档旧内容。
    /// 用于 latest 内容被手工调整或排除规则变化后刷新客户端清单。
    /// </summary>
    public async Task<RegenerateManifestResponse> RegenerateLatestManifestAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureNoDraft();

            if (!Directory.Exists(_latestRoot))
            {
                throw new ReleaseConflictException("latest 目录不存在，无法重新生成 manifest。");
            }

            string currentVersion;
            lock (_stateLock)
            {
                currentVersion = _state.CurrentVersion?.Trim() ?? string.Empty;
            }

            if (!IsValidVersionName(currentVersion))
            {
                throw new ReleaseConflictException(
                    "无法确定当前 latest 的版本号，拒绝重新生成 manifest。");
            }

            // manifest 输出到 state 目录的临时文件，生成器只会自动排除那个临时路径；
            // 扫描 latest 时必须额外排除根目录中现有的 manifest.json 自身。
            var excludePatterns = _excludePatterns
                .Append("manifest.json")
                .ToArray();
            var manifestPath = Path.Combine(_latestRoot, "manifest.json");
            var warnings = new List<string>();

            ManifestDocument? oldManifest = null;
            if (File.Exists(manifestPath))
            {
                try
                {
                    oldManifest = await LoadManifestAsync(manifestPath, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is ManifestException or IOException or UnauthorizedAccessException)
                {
                    warnings.Add("现有 manifest.json 无法读取，将按磁盘内容重新生成：" + exception.Message);
                }
            }

            var operationId = Guid.NewGuid().ToString("N");
            var tempManifestPath = Path.Combine(
                _stateRoot,
                ".manifest-regen-" + operationId + ".json");
            GenerateResult generated;
            try
            {
                try
                {
                    generated = await ManifestGenerator.GenerateAsync(
                            new GenerateOptions
                            {
                                SourceDirectory = _latestRoot,
                                PackVersion = currentVersion,
                                OutputManifestPath = tempManifestPath,
                                ExcludePatterns = excludePatterns,
                                MaxConcurrency = _options.HashConcurrency,
                            },
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is ManifestException or ReleaseScanException or IOException or UnauthorizedAccessException)
                {
                    throw new ReleaseValidationException(
                        "重新生成 manifest 失败：" + exception.Message);
                }
            }
            finally
            {
                TryDeleteFile(tempManifestPath);
            }

            if (generated.Scan.IncludedFileCount == 0)
            {
                throw new ReleaseValidationException(
                    "排除规则把 latest 中的所有文件都过滤掉了，已取消重新生成，原 manifest 未改动。");
            }

            warnings.AddRange(generated.Warnings);

            // 内容未变化时沿用旧 generatedAt，保证重复刷新是幂等的。
            var finalManifest = generated.Manifest;
            var generatedAtPreserved = false;
            if (oldManifest is not null && oldManifest.HasSameContentAs(generated.Manifest))
            {
                finalManifest = new ManifestDocument(
                    generated.Manifest.PackVersion,
                    oldManifest.GeneratedAt,
                    generated.Manifest.Files);
                generatedAtPreserved = true;
            }

            var manifestBytes = ManifestJson.Serialize(finalManifest);
            await AtomicFile
                .WriteAllBytesAsync(manifestPath, manifestBytes, cancellationToken)
                .ConfigureAwait(false);

            var changes = oldManifest is null
                ? null
                : CompareManifests(oldManifest, finalManifest);

            var now = DateTimeOffset.UtcNow;
            var totalBytes = finalManifest.Files.Values.Sum(file => file.Size);

            ReleaseStateDocument workingState;
            lock (_stateLock)
            {
                workingState = CloneState(_state);
            }

            workingState.Versions ??= new List<ReleaseVersionRecord>();
            var record = workingState.Versions.FirstOrDefault(item =>
                string.Equals(item.Version, currentVersion, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                workingState.Versions.Add(new ReleaseVersionRecord
                {
                    Version = currentVersion,
                    PublishedAt = ParseManifestTime(finalManifest) ?? now,
                    FileCount = finalManifest.Files.Count,
                    TotalBytes = totalBytes,
                });
            }
            else
            {
                record.FileCount = finalManifest.Files.Count;
                record.TotalBytes = totalBytes;
            }

            workingState.UpdatedAt = now;
            await SaveStateAsync(workingState, cancellationToken).ConfigureAwait(false);

            lock (_stateLock)
            {
                _state = workingState;
            }

            _logger.LogInformation(
                "Regenerated latest manifest: version={Version}, files={FileCount}, excluded={ExcludedFileCount}, bytes={TotalBytes}, preservedGeneratedAt={Preserved}",
                currentVersion,
                finalManifest.Files.Count,
                generated.Scan.ExcludedFileCount,
                totalBytes,
                generatedAtPreserved);

            return new RegenerateManifestResponse(
                currentVersion,
                finalManifest.GeneratedAt,
                finalManifest.Files.Count,
                totalBytes,
                generated.Scan.ExcludedFileCount,
                generatedAtPreserved,
                changes,
                warnings);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<bool> DeleteVersionAsync(
        string version,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var target = version?.Trim() ?? string.Empty;
        if (!IsValidVersionName(target))
        {
            throw new ReleaseValidationException("版本号不合法。");
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ReleaseStateDocument workingState;
            string currentVersion;
            lock (_stateLock)
            {
                workingState = CloneState(_state);
                currentVersion = workingState.CurrentVersion;
            }

            if (string.Equals(target, currentVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseConflictException("不能删除当前 latest 版本。");
            }

            var record = workingState.Versions.FirstOrDefault(item =>
                string.Equals(item.Version, target, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                return false;
            }

            if (!IsValidVersionName(record.Version) ||
                string.Equals(record.Version, "latest", StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseValidationException("该版本的目录名不合法，拒绝删除。");
            }

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_overridesRoot));
            var versionPath = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(rootFull, record.Version)));
            var parent = Path.GetDirectoryName(versionPath);
            if (!string.Equals(parent, rootFull, comparison) ||
                string.Equals(Path.GetFileName(versionPath), "latest", StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseValidationException("版本目录不合法，拒绝删除。");
            }

            if (Directory.Exists(versionPath))
            {
                Directory.Delete(versionPath, recursive: true);
            }
            else if (File.Exists(versionPath))
            {
                File.Delete(versionPath);
            }

            if (!string.IsNullOrWhiteSpace(record.ChangeFileName) &&
                string.Equals(
                    Path.GetFileName(record.ChangeFileName),
                    record.ChangeFileName,
                    StringComparison.Ordinal))
            {
                var changePath = Path.Combine(_changesRoot, record.ChangeFileName);
                try
                {
                    if (File.Exists(changePath))
                    {
                        File.Delete(changePath);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "Deleted version {Version} but could not remove change record {ChangePath}",
                        record.Version,
                        changePath);
                }
            }

            workingState.Versions.Remove(record);
            workingState.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveStateAsync(workingState, cancellationToken).ConfigureAwait(false);

            lock (_stateLock)
            {
                _state = workingState;
            }

            _logger.LogInformation("Deleted archived version {Version}", record.Version);
            return true;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<DraftStatusDto> GetDraftStatusAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return GetDraftStatusCore();
    }

    /// <summary>
    /// 把当前 latest 完整复制为草稿。草稿期间 latest 不变，发布或丢弃后草稿目录消失。
    /// </summary>
    public async Task<DraftStatusDto> CreateDraftAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureNoDraft();

            if (!Directory.Exists(_latestRoot))
            {
                throw new ReleaseConflictException("latest 目录不存在，无法创建草稿。请先发布一个版本。");
            }

            string currentVersion;
            lock (_stateLock)
            {
                currentVersion = _state.CurrentVersion?.Trim() ?? string.Empty;
            }

            if (!IsValidVersionName(currentVersion))
            {
                throw new ReleaseConflictException("无法确定当前 latest 的版本号，无法创建草稿。");
            }

            var operationId = Guid.NewGuid().ToString("N");
            var tempDraftPath = Path.Combine(_overridesRoot, ".mcpack-draft-" + operationId);

            try
            {
                CopyDirectoryContents(_latestRoot, tempDraftPath, cancellationToken);
                Directory.Move(tempDraftPath, _draftRoot);
            }
            catch
            {
                TryDeleteDirectory(tempDraftPath);
                throw;
            }

            try
            {
                await WriteJsonAsync(
                        _draftStateFilePath,
                        new DraftMetadata
                        {
                            BaseVersion = currentVersion,
                            CreatedAt = DateTimeOffset.UtcNow,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to write draft metadata {Path}; draft is still usable.",
                    _draftStateFilePath);
            }

            _logger.LogInformation("Created draft from version {Version}", currentVersion);
            return GetDraftStatusCore();
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<bool> DiscardDraftAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existed = Directory.Exists(_draftRoot);
            if (existed)
            {
                Directory.Delete(_draftRoot, recursive: true);
            }

            TryDeleteFile(_draftStateFilePath);

            if (existed)
            {
                _logger.LogInformation("Discarded draft.");
            }

            return existed;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<DraftDirectoryDto?> GetDraftDirectoryAsync(
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDraftExists();

            var normalized = NormalizeRelativePath(relativePath);
            var directoryPath = normalized.Length == 0
                ? _draftRoot
                : ResolveDraftEntryPath(normalized);

            if (!Directory.Exists(directoryPath))
            {
                return null;
            }

            var directories = new List<string>();
            foreach (var directory in Directory.EnumerateDirectories(directoryPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(directory))
                {
                    continue;
                }

                directories.Add(Path.GetFileName(directory));
            }

            directories.Sort(StringComparer.OrdinalIgnoreCase);

            var files = new List<DraftEntryDto>();
            foreach (var file in Directory.EnumerateFiles(directoryPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(file))
                {
                    continue;
                }

                var name = Path.GetFileName(file);
                var fileRelativePath = normalized.Length == 0 ? name : normalized + "/" + name;
                if (string.Equals(fileRelativePath, RootManifestFileName, StringComparison.OrdinalIgnoreCase))
                {
                    // 根目录 manifest.json 由发布流程生成，不作为可编辑文件展示。
                    continue;
                }

                var info = new FileInfo(file);
                files.Add(new DraftEntryDto(
                    name,
                    fileRelativePath,
                    info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }

            files.Sort((left, right) =>
                StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));

            return new DraftDirectoryDto(normalized, directories, files);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<DraftEntryDto> UploadDraftFileAsync(
        string? relativePath,
        Stream source,
        long? contentLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var normalized = NormalizeRelativePath(relativePath);
        var targetPath = ResolveDraftEntryPath(normalized);

        if (contentLength is long declaredLength && declaredLength > _options.MaxUploadBytes)
        {
            throw new ReleaseValidationException(
                $"上传文件超过大小上限 {_options.MaxUploadBytes} 字节。");
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDraftExists();

            if (Directory.Exists(targetPath))
            {
                throw new ReleaseConflictException($"目标路径已是一个文件夹：{normalized}");
            }

            var (fileCount, totalBytes) = MeasureDraftFiles();
            var targetExists = File.Exists(targetPath);
            var existingBytes = targetExists ? new FileInfo(targetPath).Length : 0;

            if (!targetExists && fileCount + 1 > _options.MaxFileCount)
            {
                throw new ReleaseValidationException(
                    $"草稿文件数量超过上限 {_options.MaxFileCount}。");
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(parent))
            {
                throw new ReleaseValidationException($"无法解析目标路径：{normalized}");
            }

            Directory.CreateDirectory(parent);

            var tempPath = Path.Combine(
                _overridesRoot,
                ".mcpack-upload-" + Guid.NewGuid().ToString("N"));
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            var written = 0L;

            try
            {
                await using (var target = new FileStream(
                                 tempPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 128 * 1024,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = await source
                               .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                               .ConfigureAwait(false)) > 0)
                    {
                        written += read;
                        if (written > _options.MaxUploadBytes)
                        {
                            throw new ReleaseValidationException(
                                $"上传文件超过大小上限 {_options.MaxUploadBytes} 字节。");
                        }

                        if (totalBytes - existingBytes + written > _options.MaxExtractedBytes)
                        {
                            throw new ReleaseValidationException(
                                $"草稿总大小将超过上限 {_options.MaxExtractedBytes} 字节。");
                        }

                        await target
                            .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _logger.LogInformation(
                "Draft file uploaded: {Path} ({Bytes} bytes)",
                normalized,
                written);

            return new DraftEntryDto(
                Path.GetFileName(targetPath),
                normalized,
                written,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task CreateDraftDirectoryAsync(
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var targetPath = ResolveDraftEntryPath(relativePath);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDraftExists();

            if (File.Exists(targetPath))
            {
                throw new ReleaseConflictException("目标路径已存在同名文件。");
            }

            if (Directory.Exists(targetPath))
            {
                throw new ReleaseConflictException("文件夹已存在。");
            }

            Directory.CreateDirectory(targetPath);
            _logger.LogInformation("Draft folder created: {Path}", NormalizeRelativePath(relativePath));
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<bool> DeleteDraftEntryAsync(
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var targetPath = ResolveDraftEntryPath(relativePath);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDraftExists();

            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
                _logger.LogInformation("Draft file deleted: {Path}", NormalizeRelativePath(relativePath));
                return true;
            }

            if (Directory.Exists(targetPath))
            {
                Directory.Delete(targetPath, recursive: true);
                _logger.LogInformation("Draft folder deleted: {Path}", NormalizeRelativePath(relativePath));
                return true;
            }

            return false;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task<string?> GetDraftFilePathAsync(
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var targetPath = ResolveDraftEntryPath(relativePath);

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDraftExists();
            return File.Exists(targetPath) ? targetPath : null;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>
    /// 把差异包（PackMan 生成的只包含新增/修改文件及删除清单的 ZIP）导入草稿：
    /// 当前没有草稿时先复制 latest 创建草稿，再把压缩包内文件覆盖到草稿上并应用删除清单。
    /// 导入后仍需通过 PublishDraftAsync 发布草稿成为新版本。
    /// </summary>
    public async Task<DraftImportResponse> ImportDraftPackageAsync(
        Stream zipStream,
        long? contentLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        if (contentLength is long declaredLength && declaredLength > _options.MaxUploadBytes)
        {
            throw new ReleaseValidationException(
                $"上传文件超过大小上限 {_options.MaxUploadBytes} 字节。");
        }

        var operationId = Guid.NewGuid().ToString("N");
        var tempZipPath = Path.Combine(_uploadsRoot, operationId + ".zip");
        var stagingPath = Path.Combine(_overridesRoot, ".mcpack-staging-" + operationId);

        try
        {
            await CopyUploadToFileAsync(
                    zipStream,
                    tempZipPath,
                    _options.MaxUploadBytes,
                    cancellationToken)
                .ConfigureAwait(false);

            await ZipReleaseExtractor.ExtractAsync(
                    tempZipPath,
                    stagingPath,
                    _options.MaxExtractedBytes,
                    _options.MaxFileCount,
                    cancellationToken)
                .ConfigureAwait(false);

            var (overlayFiles, deletions) = await ReadDiffPackageContentsAsync(stagingPath, cancellationToken)
                .ConfigureAwait(false);

            await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!Directory.Exists(_latestRoot))
                {
                    throw new ReleaseConflictException("latest 目录不存在，无法创建草稿。请先发布一个版本。");
                }

                var draftCreated = false;
                if (!Directory.Exists(_draftRoot))
                {
                    string currentVersion;
                    lock (_stateLock)
                    {
                        currentVersion = _state.CurrentVersion?.Trim() ?? string.Empty;
                    }

                    if (!IsValidVersionName(currentVersion))
                    {
                        throw new ReleaseConflictException("无法确定当前 latest 的版本号，无法创建草稿。");
                    }

                    var tempDraftPath = Path.Combine(_overridesRoot, ".mcpack-draft-" + operationId);
                    try
                    {
                        CopyDirectoryContents(_latestRoot, tempDraftPath, cancellationToken);
                        Directory.Move(tempDraftPath, _draftRoot);
                    }
                    catch
                    {
                        TryDeleteDirectory(tempDraftPath);
                        throw;
                    }

                    try
                    {
                        await WriteJsonAsync(
                                _draftStateFilePath,
                                new DraftMetadata
                                {
                                    BaseVersion = currentVersion,
                                    CreatedAt = DateTimeOffset.UtcNow,
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(
                            exception,
                            "Failed to write draft metadata {Path}; draft is still usable.",
                            _draftStateFilePath);
                    }

                    draftCreated = true;
                }

                int added;
                int updated;
                int deleted;
                int missingDeletes;
                try
                {
                    ApplyDraftOverlay(
                        overlayFiles,
                        deletions,
                        out added,
                        out updated,
                        out deleted,
                        out missingDeletes,
                        cancellationToken);
                }
                catch
                {
                    if (draftCreated)
                    {
                        TryDeleteDirectory(_draftRoot);
                        TryDeleteFile(_draftStateFilePath);
                    }

                    throw;
                }

                _logger.LogInformation(
                    "Imported diff package into draft: createdDraft={CreatedDraft}, added={Added}, updated={Updated}, deleted={Deleted}, missingDeletes={MissingDeletes}",
                    draftCreated,
                    added,
                    updated,
                    deleted,
                    missingDeletes);

                return new DraftImportResponse(
                    GetDraftStatusCore(),
                    draftCreated,
                    new DraftImportSummary(added, updated, deleted, missingDeletes));
            }
            finally
            {
                _publishLock.Release();
            }
        }
        finally
        {
            TryDeleteFile(tempZipPath);
            TryDeleteDirectory(stagingPath);
        }
    }

    private sealed record OverlayFile(string RelativePath, string FullPath, long Size);

    /// <summary>
    /// 读取已解压到 staging 的差异包：消费根目录删除清单元数据、忽略根 manifest，
    /// 返回覆盖文件列表与校验后的删除清单。
    /// </summary>
    private async Task<(IReadOnlyList<OverlayFile> Files, List<string> Deletions)> ReadDiffPackageContentsAsync(
        string stagingPath,
        CancellationToken cancellationToken)
    {
        // 差异包元数据（删除清单）只由服务端消费，不写入草稿或发布目录。
        var metadataPath = Path.Combine(stagingPath, DiffPackage.MetadataFileName);
        var deletions = new List<string>();
        if (File.Exists(metadataPath))
        {
            DiffPackageMetadata metadata;
            try
            {
                var metadataBytes = await File.ReadAllBytesAsync(metadataPath, cancellationToken)
                    .ConfigureAwait(false);
                metadata = DiffPackageMetadata.Deserialize(metadataBytes);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or IOException)
            {
                throw new ReleaseValidationException("差异包元数据无法解析：" + exception.Message);
            }

            File.Delete(metadataPath);
            deletions = NormalizeDeletionPaths(metadata.Deleted);
        }

        // 根目录 manifest.json 由服务器发布时重新生成，不参与覆盖。
        TryDeleteFile(Path.Combine(stagingPath, RootManifestFileName));

        var overlayFiles = new List<OverlayFile>();
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        foreach (var file in Directory.EnumerateFiles(stagingPath, "*", enumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = ManifestPath.ToPosixRelative(Path.GetRelativePath(stagingPath, file));
            overlayFiles.Add(new OverlayFile(relativePath, file, new FileInfo(file).Length));
        }

        overlayFiles.Sort((left, right) =>
            StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));

        if (overlayFiles.Count == 0 && deletions.Count == 0)
        {
            throw new ReleaseValidationException("差异包内没有可导入的文件或删除项。");
        }

        var overlayPaths = new HashSet<string>(
            overlayFiles.Select(file => file.RelativePath),
            StringComparer.OrdinalIgnoreCase);
        foreach (var deletion in deletions)
        {
            if (overlayPaths.Contains(deletion))
            {
                throw new ReleaseValidationException($"差异包删除清单与文件清单冲突：{deletion}");
            }
        }

        return (overlayFiles, deletions);
    }

    private static List<string> NormalizeDeletionPaths(IEnumerable<string>? rawPaths)
    {
        var result = new List<string>();
        if (rawPaths is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawPaths)
        {
            var normalized = (raw ?? string.Empty).Trim().Replace('\\', '/');
            if (!ManifestPath.TryValidate(normalized, out var reason))
            {
                throw new ReleaseValidationException(
                    $"差异包删除清单包含不合法路径：{raw}（{reason}）");
            }

            if (string.Equals(normalized, RootManifestFileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseValidationException("差异包删除清单不能包含根目录 manifest.json。");
            }

            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private void ApplyDraftOverlay(
        IReadOnlyList<OverlayFile> overlayFiles,
        IReadOnlyList<string> deletions,
        out int added,
        out int updated,
        out int deleted,
        out int missingDeletes,
        CancellationToken cancellationToken)
    {
        added = 0;
        updated = 0;
        deleted = 0;
        missingDeletes = 0;

        var (draftFileCount, draftTotalBytes) = MeasureDraftFiles();
        var pending = new List<PendingDraftOverlay>(overlayFiles.Count);
        var newFileCount = 0;
        var projectedBytes = draftTotalBytes;

        // 先完成路径、冲突和上限校验，全部通过后再真正改动草稿。
        foreach (var file in overlayFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var targetPath = ManifestPath.ResolveUnderRoot(_draftRoot, file.RelativePath);
            if (Directory.Exists(targetPath))
            {
                throw new ReleaseValidationException(
                    $"草稿中已存在同名文件夹，无法覆盖：{file.RelativePath}");
            }

            EnsureNoFileInParentChain(_draftRoot, file.RelativePath);

            var targetExists = File.Exists(targetPath);
            var existingSize = targetExists ? new FileInfo(targetPath).Length : 0;
            if (!targetExists)
            {
                newFileCount++;
            }

            projectedBytes = projectedBytes - existingSize + file.Size;
            pending.Add(new PendingDraftOverlay(
                file.RelativePath,
                file.FullPath,
                targetPath,
                targetExists));
        }

        var deletionTargets = new List<(string RelativePath, string TargetPath)>(deletions.Count);
        foreach (var deletion in deletions)
        {
            deletionTargets.Add((deletion, ResolveDraftEntryPath(deletion)));
        }

        if (draftFileCount + newFileCount > _options.MaxFileCount)
        {
            throw new ReleaseValidationException(
                $"导入后草稿文件数量将超过上限 {_options.MaxFileCount}。");
        }

        if (projectedBytes > _options.MaxExtractedBytes)
        {
            throw new ReleaseValidationException(
                $"导入后草稿总大小将超过上限 {_options.MaxExtractedBytes} 字节。");
        }

        foreach (var item in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(item.TargetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            try
            {
                File.Move(item.FullPath, item.TargetPath, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ReleaseValidationException(
                    $"覆盖草稿文件失败：{item.RelativePath}（{exception.Message}）");
            }

            if (item.TargetExisted)
            {
                updated++;
            }
            else
            {
                added++;
            }
        }

        foreach (var (relativePath, targetPath) in deletionTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(targetPath))
            {
                missingDeletes++;
                continue;
            }

            try
            {
                File.Delete(targetPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ReleaseValidationException(
                    $"删除草稿文件失败：{relativePath}（{exception.Message}）");
            }

            deleted++;
        }
    }

    private static void EnsureNoFileInParentChain(string rootDirectory, string relativePath)
    {
        var segments = relativePath.Split('/');
        var current = rootDirectory;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (File.Exists(current))
            {
                throw new ReleaseValidationException(
                    $"草稿中已存在同名文件，无法创建目录：{string.Join('/', segments.Take(index + 1))}");
            }
        }
    }

    private sealed record PendingDraftOverlay(
        string RelativePath,
        string FullPath,
        string TargetPath,
        bool TargetExisted);

    /// <summary>
    /// 应用差异包并直接发布新版本：以当前 latest 为基准复制出草稿工作目录，
    /// 覆盖差异包中的文件、应用删除清单，生成新 manifest 后归档旧 latest 并换入新版本。
    /// 失败时不会留下草稿或破坏当前 latest。
    /// </summary>
    public async Task<PublishDiffReleaseResponse> PublishDiffAsync(
        string version,
        Stream zipStream,
        long? contentLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var newVersion = version?.Trim() ?? string.Empty;
        if (!IsValidVersionName(newVersion))
        {
            throw new ReleaseValidationException(
                "版本号不合法。只允许单层文件夹名，不能是 latest，长度不超过 64。");
        }

        if (contentLength is long declaredLength && declaredLength > _options.MaxUploadBytes)
        {
            throw new ReleaseValidationException(
                $"上传文件超过大小上限 {_options.MaxUploadBytes} 字节。");
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureNoDraft();

            if (!Directory.Exists(_latestRoot))
            {
                throw new ReleaseConflictException(
                    "latest 目录不存在，无法基于 latest 应用差异包。请先上传完整 ZIP 发布初始版本。");
            }

            var latestManifestPath = Path.Combine(_latestRoot, RootManifestFileName);
            if (!File.Exists(latestManifestPath))
            {
                throw new ReleaseConflictException(
                    "当前 latest 缺少 manifest.json，无法计算变更，拒绝发布。");
            }

            ManifestDocument oldManifest;
            try
            {
                oldManifest = await LoadManifestAsync(latestManifestPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is ManifestException or IOException or UnauthorizedAccessException)
            {
                throw new ReleaseConflictException(
                    "当前 latest 的 manifest.json 无法读取，拒绝发布：" + exception.Message);
            }

            ReleaseStateDocument workingState;
            string previousVersion;
            lock (_stateLock)
            {
                workingState = CloneState(_state);
                previousVersion = workingState.CurrentVersion?.Trim() ?? string.Empty;
            }

            workingState.Versions ??= new List<ReleaseVersionRecord>();
            if (previousVersion.Length == 0)
            {
                previousVersion = oldManifest.PackVersion.Trim();
            }

            if (!IsValidVersionName(previousVersion))
            {
                throw new ReleaseConflictException(
                    $"当前版本号 \"{previousVersion}\" 不能用作归档文件夹名，拒绝发布。");
            }

            if (string.Equals(newVersion, previousVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseConflictException($"版本 {newVersion} 已经是当前版本。");
            }

            if (workingState.Versions.Any(item =>
                    string.Equals(item.Version, newVersion, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ReleaseConflictException($"版本 {newVersion} 已存在于历史记录中。");
            }

            if (VersionDirectoryExists(newVersion))
            {
                throw new ReleaseConflictException($"版本目录 {newVersion} 已存在。");
            }

            var archivePath = Path.Combine(_overridesRoot, previousVersion);
            if (Directory.Exists(archivePath) || File.Exists(archivePath))
            {
                throw new ReleaseConflictException(
                    $"归档目录 {previousVersion} 已存在，无法安全归档当前 latest。");
            }

            var now = DateTimeOffset.UtcNow;
            var excludePatterns = _excludePatterns;
            var operationId = Guid.NewGuid().ToString("N");
            var tempZipPath = Path.Combine(_uploadsRoot, operationId + ".zip");
            var stagingPath = Path.Combine(_overridesRoot, ".mcpack-staging-" + operationId);
            var workPath = Path.Combine(_overridesRoot, ".mcpack-work-" + operationId);
            var changeFileName = newVersion + ".json";
            var changePath = Path.Combine(_changesRoot, changeFileName);

            try
            {
                await CopyUploadToFileAsync(
                        zipStream,
                        tempZipPath,
                        _options.MaxUploadBytes,
                        cancellationToken)
                    .ConfigureAwait(false);

                await ZipReleaseExtractor.ExtractAsync(
                        tempZipPath,
                        stagingPath,
                        _options.MaxExtractedBytes,
                        _options.MaxFileCount,
                        cancellationToken)
                    .ConfigureAwait(false);

                var (overlayFiles, deletions) = await ReadDiffPackageContentsAsync(stagingPath, cancellationToken)
                    .ConfigureAwait(false);

                // 以当前 latest 为基准复制草稿工作目录，再覆盖差异包内容并应用删除清单。
                CopyDirectoryContents(_latestRoot, workPath, cancellationToken);

                var added = 0;
                var updated = 0;
                var deleted = 0;
                var missingDeletes = 0;

                foreach (var file in overlayFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var targetPath = ManifestPath.ResolveUnderRoot(workPath, file.RelativePath);
                    if (Directory.Exists(targetPath))
                    {
                        throw new ReleaseValidationException(
                            $"latest 中已存在同名文件夹，无法覆盖：{file.RelativePath}");
                    }

                    EnsureNoFileInParentChain(workPath, file.RelativePath);

                    var targetExists = File.Exists(targetPath);
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    try
                    {
                        File.Move(file.FullPath, targetPath, overwrite: true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        throw new ReleaseValidationException(
                            $"覆盖文件失败：{file.RelativePath}（{exception.Message}）");
                    }

                    if (targetExists)
                    {
                        updated++;
                    }
                    else
                    {
                        added++;
                    }
                }

                foreach (var deletion in deletions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var targetPath = ManifestPath.ResolveUnderRoot(workPath, deletion);
                    if (!File.Exists(targetPath))
                    {
                        missingDeletes++;
                        continue;
                    }

                    try
                    {
                        File.Delete(targetPath);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        throw new ReleaseValidationException(
                            $"删除文件失败：{deletion}（{exception.Message}）");
                    }

                    deleted++;
                }

                var (finalFileCount, finalBytes) = MeasureReleaseFiles(workPath);
                if (finalFileCount > _options.MaxFileCount)
                {
                    throw new ReleaseValidationException(
                        $"发布后文件数量将超过上限 {_options.MaxFileCount}。");
                }

                if (finalBytes > _options.MaxExtractedBytes)
                {
                    throw new ReleaseValidationException(
                        $"发布后总大小将超过上限 {_options.MaxExtractedBytes} 字节。");
                }

                GenerateResult generated;
                try
                {
                    generated = await ManifestGenerator.GenerateAsync(
                            new GenerateOptions
                            {
                                SourceDirectory = workPath,
                                PackVersion = newVersion,
                                OutputManifestPath = Path.Combine(workPath, RootManifestFileName),
                                ExcludePatterns = excludePatterns,
                                MaxConcurrency = _options.HashConcurrency,
                            },
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is ManifestException or ReleaseScanException or IOException or UnauthorizedAccessException)
                {
                    throw new ReleaseValidationException("生成 manifest 失败：" + exception.Message);
                }

                if (generated.Scan.IncludedFileCount == 0)
                {
                    throw new ReleaseValidationException(
                        "差异包应用后没有可发布的文件：除了 manifest.json 外，其余文件都被排除规则过滤掉了。");
                }

                var changeRecord = BuildChangeRecord(
                    oldManifest,
                    generated.Manifest,
                    newVersion,
                    previousVersion,
                    now);

                await WriteJsonAsync(changePath, changeRecord, cancellationToken).ConfigureAwait(false);

                try
                {
                    Directory.Move(_latestRoot, archivePath);

                    try
                    {
                        Directory.Move(workPath, _latestRoot);
                    }
                    catch
                    {
                        if (Directory.Exists(archivePath) && !Directory.Exists(_latestRoot))
                        {
                            Directory.Move(archivePath, _latestRoot);
                        }

                        TryDeleteFile(changePath);
                        throw;
                    }
                }
                catch
                {
                    TryDeleteFile(changePath);
                    throw;
                }

                var publishedVersion = new ReleaseVersionRecord
                {
                    Version = newVersion,
                    PublishedAt = now,
                    ArchivedAt = null,
                    FileCount = generated.Manifest.Files.Count,
                    TotalBytes = generated.Manifest.Files.Values.Sum(file => file.Size),
                    ChangeFileName = changeFileName,
                    ChangeSummary = new ReleaseChangeSummary(
                        changeRecord.Added,
                        changeRecord.Updated,
                        changeRecord.Removed,
                        changeRecord.Unchanged),
                };

                var archivedEntry = workingState.Versions.FirstOrDefault(item =>
                    string.Equals(item.Version, previousVersion, StringComparison.OrdinalIgnoreCase));

                if (archivedEntry is null)
                {
                    archivedEntry = new ReleaseVersionRecord
                    {
                        Version = previousVersion,
                        PublishedAt = ParseManifestTime(oldManifest) ?? now,
                        FileCount = oldManifest.Files.Count,
                        TotalBytes = oldManifest.Files.Values.Sum(file => file.Size),
                    };
                    workingState.Versions.Add(archivedEntry);
                }

                archivedEntry.ArchivedAt = now;
                workingState.CurrentVersion = newVersion;
                workingState.UpdatedAt = now;
                workingState.Versions.Add(publishedVersion);

                try
                {
                    await SaveStateAsync(workingState, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogError(
                        exception,
                        "Saving state failed after publishing diff {Version}; rolling back.",
                        newVersion);

                    try
                    {
                        if (Directory.Exists(_latestRoot))
                        {
                            Directory.Move(_latestRoot, workPath);
                        }

                        if (Directory.Exists(archivePath) && !Directory.Exists(_latestRoot))
                        {
                            Directory.Move(archivePath, _latestRoot);
                        }
                    }
                    catch (Exception rollbackException)
                    {
                        _logger.LogCritical(
                            rollbackException,
                            "Rollback after diff publish state failure also failed.");
                    }

                    TryDeleteFile(changePath);
                    throw;
                }

                lock (_stateLock)
                {
                    _state = workingState;
                }

                _logger.LogInformation(
                    "Published diff {Version}: files={FileCount}, bytes={TotalBytes}, added={Added}, updated={Updated}, removed={Removed}; package added={PackageAdded}, updated={PackageUpdated}, deleted={PackageDeleted}",
                    newVersion,
                    publishedVersion.FileCount,
                    publishedVersion.TotalBytes,
                    changeRecord.Added,
                    changeRecord.Updated,
                    changeRecord.Removed,
                    added,
                    updated,
                    deleted);

                return new PublishDiffReleaseResponse(
                    newVersion,
                    BuildManifestUrl(newVersion, isCurrent: true),
                    publishedVersion.ChangeSummary!,
                    new DraftImportSummary(added, updated, deleted, missingDeletes));
            }
            finally
            {
                TryDeleteFile(tempZipPath);
                TryDeleteDirectory(stagingPath);
                TryDeleteDirectory(workPath);
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>
    /// 把草稿直接发布为新版本：归档当前 latest，草稿目录整体换入 latest，
    /// manifest 以草稿内容重新生成，变更记录与 ZIP 发布共用同一套结构。
    /// </summary>
    public async Task<PublishReleaseResponse> PublishDraftAsync(
        string version,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var newVersion = version?.Trim() ?? string.Empty;
        if (!IsValidVersionName(newVersion))
        {
            throw new ReleaseValidationException(
                "版本号不合法。只允许单层文件夹名，不能是 latest，长度不超过 64。");
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDraftExists();

            if (!Directory.Exists(_latestRoot))
            {
                throw new ReleaseConflictException("latest 目录不存在，无法归档旧版本，拒绝发布草稿。");
            }

            var latestManifestPath = Path.Combine(_latestRoot, RootManifestFileName);
            if (!File.Exists(latestManifestPath))
            {
                throw new ReleaseConflictException(
                    "当前 latest 缺少 manifest.json，无法计算变更，拒绝发布草稿。");
            }

            ManifestDocument oldManifest;
            try
            {
                oldManifest = await LoadManifestAsync(latestManifestPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is ManifestException or IOException or UnauthorizedAccessException)
            {
                throw new ReleaseConflictException(
                    "当前 latest 的 manifest.json 无法读取，拒绝发布草稿：" + exception.Message);
            }

            ReleaseStateDocument workingState;
            string previousVersion;
            lock (_stateLock)
            {
                workingState = CloneState(_state);
                previousVersion = workingState.CurrentVersion?.Trim() ?? string.Empty;
            }

            if (previousVersion.Length == 0)
            {
                previousVersion = oldManifest.PackVersion.Trim();
            }

            if (!IsValidVersionName(previousVersion))
            {
                throw new ReleaseConflictException(
                    $"当前版本号 \"{previousVersion}\" 不能用作归档文件夹名，拒绝发布草稿。");
            }

            if (string.Equals(newVersion, previousVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseConflictException($"版本 {newVersion} 已经是当前版本。");
            }

            workingState.Versions ??= new List<ReleaseVersionRecord>();
            if (workingState.Versions.Any(item =>
                    string.Equals(item.Version, newVersion, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ReleaseConflictException($"版本 {newVersion} 已存在于历史记录中。");
            }

            if (VersionDirectoryExists(newVersion))
            {
                throw new ReleaseConflictException($"版本目录 {newVersion} 已存在。");
            }

            var archivePath = Path.Combine(_overridesRoot, previousVersion);
            if (Directory.Exists(archivePath) || File.Exists(archivePath))
            {
                throw new ReleaseConflictException(
                    $"归档目录 {previousVersion} 已存在，无法安全归档当前 latest。");
            }

            var now = DateTimeOffset.UtcNow;
            var changeFileName = newVersion + ".json";
            var changePath = Path.Combine(_changesRoot, changeFileName);

            GenerateResult generated;
            try
            {
                generated = await ManifestGenerator.GenerateAsync(
                        new GenerateOptions
                        {
                            SourceDirectory = _draftRoot,
                            PackVersion = newVersion,
                            OutputManifestPath = Path.Combine(_draftRoot, RootManifestFileName),
                            ExcludePatterns = _excludePatterns,
                            MaxConcurrency = _options.HashConcurrency,
                        },
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is ManifestException or ReleaseScanException or IOException or UnauthorizedAccessException)
            {
                throw new ReleaseValidationException("生成 manifest 失败：" + exception.Message);
            }

            if (generated.Scan.IncludedFileCount == 0)
            {
                throw new ReleaseValidationException(
                    "草稿中没有可发布的文件：除了 manifest.json 外，其余文件都被排除规则过滤掉了。");
            }

            var changeRecord = BuildChangeRecord(
                oldManifest,
                generated.Manifest,
                newVersion,
                previousVersion,
                now);

            await WriteJsonAsync(changePath, changeRecord, cancellationToken).ConfigureAwait(false);

            try
            {
                Directory.Move(_latestRoot, archivePath);

                try
                {
                    Directory.Move(_draftRoot, _latestRoot);
                }
                catch
                {
                    if (Directory.Exists(archivePath) && !Directory.Exists(_latestRoot))
                    {
                        Directory.Move(archivePath, _latestRoot);
                    }

                    TryDeleteFile(changePath);
                    throw;
                }
            }
            catch
            {
                TryDeleteFile(changePath);
                throw;
            }

            var publishedVersion = new ReleaseVersionRecord
            {
                Version = newVersion,
                PublishedAt = now,
                ArchivedAt = null,
                FileCount = generated.Manifest.Files.Count,
                TotalBytes = generated.Manifest.Files.Values.Sum(file => file.Size),
                ChangeFileName = changeFileName,
                ChangeSummary = new ReleaseChangeSummary(
                    changeRecord.Added,
                    changeRecord.Updated,
                    changeRecord.Removed,
                    changeRecord.Unchanged),
            };

            var archivedEntry = workingState.Versions.FirstOrDefault(item =>
                string.Equals(item.Version, previousVersion, StringComparison.OrdinalIgnoreCase));

            if (archivedEntry is null)
            {
                archivedEntry = new ReleaseVersionRecord
                {
                    Version = previousVersion,
                    PublishedAt = ParseManifestTime(oldManifest) ?? now,
                    FileCount = oldManifest.Files.Count,
                    TotalBytes = oldManifest.Files.Values.Sum(file => file.Size),
                };
                workingState.Versions.Add(archivedEntry);
            }

            archivedEntry.ArchivedAt = now;
            workingState.CurrentVersion = newVersion;
            workingState.UpdatedAt = now;
            workingState.Versions.Add(publishedVersion);

            try
            {
                await SaveStateAsync(workingState, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Saving state failed after publishing draft {Version}; rolling back.",
                    newVersion);

                try
                {
                    if (Directory.Exists(_latestRoot))
                    {
                        Directory.Move(_latestRoot, _draftRoot);
                    }

                    if (Directory.Exists(archivePath) && !Directory.Exists(_latestRoot))
                    {
                        Directory.Move(archivePath, _latestRoot);
                    }
                }
                catch (Exception rollbackException)
                {
                    _logger.LogCritical(
                        rollbackException,
                        "Rollback after draft publish state failure also failed.");
                }

                TryDeleteFile(changePath);
                throw;
            }

            TryDeleteFile(_draftStateFilePath);

            lock (_stateLock)
            {
                _state = workingState;
            }

            _logger.LogInformation(
                "Published draft {Version}: files={FileCount}, bytes={TotalBytes}, added={Added}, updated={Updated}, removed={Removed}",
                newVersion,
                publishedVersion.FileCount,
                publishedVersion.TotalBytes,
                changeRecord.Added,
                changeRecord.Updated,
                changeRecord.Removed);

            return new PublishReleaseResponse(
                newVersion,
                BuildManifestUrl(newVersion, isCurrent: true),
                publishedVersion.ChangeSummary!);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>
    /// 回滚到某个归档版本：当前 latest 按当前版本号归档，所选版本目录换入 latest，
    /// 再按当前排除规则重新生成 manifest 并更新状态。
    /// </summary>
    public async Task<RollbackReleaseResponse> RollbackAsync(
        string version,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var target = version?.Trim() ?? string.Empty;
        if (!IsValidVersionName(target))
        {
            throw new ReleaseValidationException("版本号不合法。");
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureNoDraft();

            ReleaseStateDocument workingState;
            string currentVersion;
            lock (_stateLock)
            {
                workingState = CloneState(_state);
                currentVersion = workingState.CurrentVersion?.Trim() ?? string.Empty;
            }

            if (string.Equals(target, currentVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new ReleaseConflictException("该版本已经是当前 latest 版本，无需回滚。");
            }

            var record = workingState.Versions.FirstOrDefault(item =>
                string.Equals(item.Version, target, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                throw new ReleaseConflictException($"没有版本 {target} 的历史记录。");
            }

            if (!IsValidVersionName(record.Version))
            {
                throw new ReleaseValidationException("该版本的目录名不合法，拒绝回滚。");
            }

            if (!IsValidVersionName(currentVersion))
            {
                throw new ReleaseConflictException("无法确定当前 latest 的版本号，拒绝回滚。");
            }

            if (!Directory.Exists(_latestRoot))
            {
                throw new ReleaseConflictException("latest 目录不存在，拒绝回滚。");
            }

            var currentManifestPath = Path.Combine(_latestRoot, RootManifestFileName);
            if (!File.Exists(currentManifestPath))
            {
                throw new ReleaseConflictException("当前 latest 缺少 manifest.json，拒绝回滚。");
            }

            ManifestDocument currentManifest;
            try
            {
                currentManifest = await LoadManifestAsync(currentManifestPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is ManifestException or IOException or UnauthorizedAccessException)
            {
                throw new ReleaseConflictException(
                    "当前 latest 的 manifest.json 无法读取，拒绝回滚：" + exception.Message);
            }

            var targetPath = ResolveArchivedVersionPath(record.Version);
            if (!Directory.Exists(targetPath))
            {
                throw new ReleaseConflictException(
                    $"版本 {record.Version} 的归档目录不存在，无法回滚。");
            }

            if (!File.Exists(Path.Combine(targetPath, RootManifestFileName)))
            {
                throw new ReleaseConflictException(
                    $"版本 {record.Version} 的归档目录缺少 manifest.json，无法回滚。");
            }

            var archivePath = ResolveArchivedVersionPath(currentVersion);
            if (Directory.Exists(archivePath) || File.Exists(archivePath))
            {
                throw new ReleaseConflictException(
                    $"归档目录 {currentVersion} 已存在，无法安全归档当前 latest。");
            }

            var now = DateTimeOffset.UtcNow;

            try
            {
                Directory.Move(_latestRoot, archivePath);

                try
                {
                    Directory.Move(targetPath, _latestRoot);
                }
                catch
                {
                    if (Directory.Exists(archivePath) && !Directory.Exists(_latestRoot))
                    {
                        Directory.Move(archivePath, _latestRoot);
                    }

                    throw;
                }
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Failed to swap directories while rolling back to {Version}.",
                    record.Version);
                throw;
            }

            GenerateResult generated;
            var tempManifestPath = Path.Combine(
                _stateRoot,
                ".manifest-rollback-" + Guid.NewGuid().ToString("N") + ".json");

            // manifest 输出到 state 目录，扫描器不会自动排除 latest 里现有的 manifest.json，
            // 必须显式加入排除，否则清单会把 manifest.json 自己也列进去。
            var rollbackExcludes = _excludePatterns
                .Append(RootManifestFileName)
                .ToArray();

            try
            {
                try
                {
                    generated = await ManifestGenerator.GenerateAsync(
                            new GenerateOptions
                            {
                                SourceDirectory = _latestRoot,
                                PackVersion = record.Version,
                                OutputManifestPath = tempManifestPath,
                                ExcludePatterns = rollbackExcludes,
                                MaxConcurrency = _options.HashConcurrency,
                            },
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    TryDeleteFile(tempManifestPath);
                }

                if (generated.Scan.IncludedFileCount == 0)
                {
                    throw new ReleaseValidationException(
                        "所选版本中没有可发布的文件，已取消回滚。");
                }

                await AtomicFile
                    .WriteAllBytesAsync(
                        Path.Combine(_latestRoot, RootManifestFileName),
                        ManifestJson.Serialize(generated.Manifest),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RestoreDirectoriesAfterFailedSwap(targetPath, archivePath, record.Version);

                if (exception is ReleaseValidationException)
                {
                    throw;
                }

                throw new ReleaseValidationException("回滚失败：" + exception.Message);
            }

            var previousRecord = workingState.Versions.FirstOrDefault(item =>
                string.Equals(item.Version, currentVersion, StringComparison.OrdinalIgnoreCase));

            if (previousRecord is null)
            {
                previousRecord = new ReleaseVersionRecord
                {
                    Version = currentVersion,
                    PublishedAt = ParseManifestTime(currentManifest) ?? now,
                    FileCount = currentManifest.Files.Count,
                    TotalBytes = currentManifest.Files.Values.Sum(file => file.Size),
                };
                workingState.Versions.Add(previousRecord);
            }

            previousRecord.ArchivedAt = now;
            record.ArchivedAt = null;
            record.FileCount = generated.Manifest.Files.Count;
            record.TotalBytes = generated.Manifest.Files.Values.Sum(file => file.Size);
            workingState.CurrentVersion = record.Version;
            workingState.UpdatedAt = now;

            try
            {
                await SaveStateAsync(workingState, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Saving state failed after rolling back to {Version}; restoring directories.",
                    record.Version);

                RestoreDirectoriesAfterFailedSwap(targetPath, archivePath, record.Version);
                throw;
            }

            lock (_stateLock)
            {
                _state = workingState;
            }

            _logger.LogInformation(
                "Rolled back latest to version {Version}; previous version {PreviousVersion} archived.",
                record.Version,
                currentVersion);

            return new RollbackReleaseResponse(
                record.Version,
                currentVersion,
                BuildManifestUrl(record.Version, isCurrent: true));
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public static bool IsValidVersionName(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var value = version.Trim();
        if (value.Length > MaxVersionLength ||
            value.Contains('/') ||
            value.StartsWith(".", StringComparison.Ordinal) ||
            string.Equals(value, "latest", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ManifestPath.TryValidate(value, out _);
    }

    private DraftStatusDto GetDraftStatusCore()
    {
        string currentVersion;
        lock (_stateLock)
        {
            currentVersion = _state.CurrentVersion?.Trim() ?? string.Empty;
        }

        if (!Directory.Exists(_draftRoot))
        {
            return new DraftStatusDto(false, currentVersion, null, 0, 0);
        }

        var metadata = TryReadDraftMetadata();
        var createdAt = metadata?.CreatedAt;
        if (createdAt is null || createdAt == default)
        {
            try
            {
                createdAt = new DateTimeOffset(
                    Directory.GetCreationTimeUtc(_draftRoot),
                    TimeSpan.Zero);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                createdAt = null;
            }
        }

        var baseVersion = !string.IsNullOrWhiteSpace(metadata?.BaseVersion)
            ? metadata!.BaseVersion
            : currentVersion;

        var (fileCount, totalBytes) = MeasureDraftFiles();
        return new DraftStatusDto(true, baseVersion, createdAt, fileCount, totalBytes);
    }

    private DraftMetadata? TryReadDraftMetadata()
    {
        if (!File.Exists(_draftStateFilePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_draftStateFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<DraftMetadata>(json, StateJsonOptions);
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Failed to read draft metadata {Path}", _draftStateFilePath);
            return null;
        }
    }

    private (int FileCount, long TotalBytes) MeasureDraftFiles()
    {
        return MeasureReleaseFiles(_draftRoot);
    }

    private static (int FileCount, long TotalBytes) MeasureReleaseFiles(string rootDirectory)
    {
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        var fileCount = 0;
        var totalBytes = 0L;

        foreach (var file in Directory.EnumerateFiles(rootDirectory, "*", enumerationOptions))
        {
            var relativePath = ManifestPath.ToPosixRelative(Path.GetRelativePath(rootDirectory, file));
            if (string.Equals(relativePath, RootManifestFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            fileCount++;
            totalBytes += new FileInfo(file).Length;
        }

        return (fileCount, totalBytes);
    }

    private void EnsureDraftExists()
    {
        if (!Directory.Exists(_draftRoot))
        {
            throw new ReleaseConflictException("当前没有草稿。请先创建草稿。");
        }
    }

    private void EnsureNoDraft()
    {
        if (Directory.Exists(_draftRoot))
        {
            throw new ReleaseConflictException(
                "存在未发布或未丢弃的草稿，请先发布或丢弃草稿后再执行该操作。");
        }
    }

    private static bool IsReservedRootEntry(string name)
    {
        return string.Equals(name, "latest", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".mcpack-", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRelativePath(string? path)
    {
        return (path ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
    }

    private string ResolveDraftEntryPath(string? relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (normalized.Length == 0)
        {
            throw new ReleaseValidationException("路径不能为空。");
        }

        if (!ManifestPath.TryValidate(normalized, out var reason))
        {
            throw new ReleaseValidationException($"路径不合法：{reason}");
        }

        if (string.Equals(normalized, RootManifestFileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ReleaseValidationException(
                "根目录的 manifest.json 由系统在发布时自动生成，不能手动修改。");
        }

        return ManifestPath.ResolveUnderRoot(_draftRoot, normalized);
    }

    private string ResolveArchivedVersionPath(string version)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_overridesRoot));
        var versionPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(rootFull, version)));
        var parent = Path.GetDirectoryName(versionPath);
        var name = Path.GetFileName(versionPath);

        if (!string.Equals(parent, rootFull, comparison) ||
            !IsValidVersionName(name) ||
            !string.Equals(name, version, StringComparison.Ordinal))
        {
            throw new ReleaseValidationException("版本目录不合法，拒绝操作。");
        }

        return versionPath;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void CopyDirectoryContents(
        string sourceRoot,
        string destinationRoot,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationRoot);

        var directoryEnumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        foreach (var directory in Directory.EnumerateDirectories(sourceRoot, "*", directoryEnumeration))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceRoot, directory);
            Directory.CreateDirectory(Path.Combine(destinationRoot, relative));
        }

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", directoryEnumeration))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceRoot, file);
            var target = Path.Combine(destinationRoot, relative);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(file, target, overwrite: false);
        }
    }

    private void RestoreDirectoriesAfterFailedSwap(
        string targetPath,
        string archivePath,
        string targetVersion)
    {
        try
        {
            if (Directory.Exists(_latestRoot))
            {
                Directory.Move(_latestRoot, targetPath);
            }

            if (Directory.Exists(archivePath) && !Directory.Exists(_latestRoot))
            {
                Directory.Move(archivePath, _latestRoot);
            }
        }
        catch (Exception exception)
        {
            _logger.LogCritical(
                exception,
                "Restoring directories after failed rollback to {Version} also failed.",
                targetVersion);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private async Task<ReleaseStateDocument> BootstrapAsync(CancellationToken cancellationToken)
    {
        var state = new ReleaseStateDocument();

        if (!Directory.Exists(_latestRoot))
        {
            var flatEntries = GetFlatEntries();
            if (flatEntries.Count > 0)
            {
                Directory.CreateDirectory(_latestRoot);
                foreach (var entry in flatEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var destination = Path.Combine(_latestRoot, Path.GetFileName(entry));
                    if (Directory.Exists(entry))
                    {
                        Directory.Move(entry, destination);
                    }
                    else
                    {
                        File.Move(entry, destination);
                    }
                }

                _logger.LogInformation(
                    "Migrated {Count} existing override entries into {LatestRoot}",
                    flatEntries.Count,
                    _latestRoot);
            }
        }

        if (Directory.Exists(_latestRoot))
        {
            var manifest = await EnsureLatestManifestAsync(cancellationToken).ConfigureAwait(false);
            var version = MakeAvailableInitialVersion(manifest.PackVersion, state);
            var publishedAt = ParseManifestTime(manifest) ?? DateTimeOffset.UtcNow;

            state.CurrentVersion = version;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            state.Versions.Add(new ReleaseVersionRecord
            {
                Version = version,
                PublishedAt = publishedAt,
                FileCount = manifest.Files.Count,
                TotalBytes = manifest.Files.Values.Sum(file => file.Size),
            });
        }

        await DiscoverArchivedVersionsAsync(state, cancellationToken).ConfigureAwait(false);
        return state;
    }

    private async Task<bool> ReconcileAsync(
        ReleaseStateDocument state,
        CancellationToken cancellationToken)
    {
        state.Versions ??= new List<ReleaseVersionRecord>();
        var changed = false;

        if (!Directory.Exists(_latestRoot))
        {
            _logger.LogError("The latest directory is missing: {LatestRoot}", _latestRoot);
        }
        else
        {
            var manifestPath = Path.Combine(_latestRoot, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                _logger.LogError("The latest manifest is missing: {ManifestPath}", manifestPath);
            }
            else
            {
                try
                {
                    var manifest = await LoadManifestAsync(manifestPath, cancellationToken)
                        .ConfigureAwait(false);
                    var version = state.CurrentVersion?.Trim() ?? string.Empty;
                    if (version.Length == 0)
                    {
                        version = MakeAvailableInitialVersion(manifest.PackVersion, state);
                        state.CurrentVersion = version;
                        changed = true;
                    }

                    var current = state.Versions.FirstOrDefault(item =>
                        string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase));
                    if (current is null)
                    {
                        state.Versions.Add(new ReleaseVersionRecord
                        {
                            Version = version,
                            PublishedAt = ParseManifestTime(manifest) ?? DateTimeOffset.UtcNow,
                            FileCount = manifest.Files.Count,
                            TotalBytes = manifest.Files.Values.Sum(file => file.Size),
                        });
                        changed = true;
                    }
                    else
                    {
                        var fileCount = manifest.Files.Count;
                        var totalBytes = manifest.Files.Values.Sum(file => file.Size);
                        if (current.FileCount != fileCount || current.TotalBytes != totalBytes)
                        {
                            current.FileCount = fileCount;
                            current.TotalBytes = totalBytes;
                            changed = true;
                        }
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Cannot read the current latest manifest.");
                }
            }
        }

        changed |= await DiscoverArchivedVersionsAsync(state, cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private async Task<ManifestDocument> EnsureLatestManifestAsync(CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(_latestRoot, "manifest.json");
        if (File.Exists(manifestPath))
        {
            return await LoadManifestAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        }

        var initialVersion = IsValidVersionName(_options.InitialVersion)
            ? _options.InitialVersion.Trim()
            : "initial-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

        _logger.LogInformation(
            "No manifest found in latest; generating initial manifest with version {Version}",
            initialVersion);

        var generated = await ManifestGenerator.GenerateAsync(
                new GenerateOptions
                {
                    SourceDirectory = _latestRoot,
                    PackVersion = initialVersion,
                    OutputManifestPath = manifestPath,
                    ExcludePatterns = _excludePatterns,
                    MaxConcurrency = _options.HashConcurrency,
                },
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return generated.Manifest;
    }

    private async Task<bool> DiscoverArchivedVersionsAsync(
        ReleaseStateDocument state,
        CancellationToken cancellationToken)
    {
        var changed = false;

        foreach (var directory in Directory.EnumerateDirectories(_overridesRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            if (IsReservedRootEntry(name) || !IsValidVersionName(name))
            {
                continue;
            }

            if (state.Versions.Any(item =>
                    string.Equals(item.Version, name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var manifestPath = Path.Combine(directory, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                _logger.LogWarning("Skipping archived directory without manifest.json: {Directory}", directory);
                continue;
            }

            try
            {
                var manifest = await LoadManifestAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                var archivedAt = new DateTimeOffset(
                    Directory.GetLastWriteTimeUtc(directory),
                    TimeSpan.Zero);
                state.Versions.Add(new ReleaseVersionRecord
                {
                    Version = name,
                    PublishedAt = ParseManifestTime(manifest) ?? archivedAt,
                    ArchivedAt = archivedAt,
                    FileCount = manifest.Files.Count,
                    TotalBytes = manifest.Files.Values.Sum(file => file.Size),
                });
                changed = true;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Skipping archived directory with unreadable manifest: {Directory}",
                    directory);
            }
        }

        return changed;
    }

    private List<string> GetFlatEntries()
    {
        var entries = new List<string>();

        foreach (var entry in Directory.EnumerateFileSystemEntries(_overridesRoot))
        {
            var name = Path.GetFileName(entry);
            if (IsReservedRootEntry(name))
            {
                continue;
            }

            if (Directory.Exists(entry) && File.Exists(Path.Combine(entry, "manifest.json")))
            {
                // 已经像版本目录，不并入 latest。
                continue;
            }

            entries.Add(entry);
        }

        return entries;
    }

    private bool VersionDirectoryExists(string version)
    {
        foreach (var directory in Directory.EnumerateDirectories(_overridesRoot))
        {
            if (string.Equals(
                    Path.GetFileName(directory),
                    version,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private string MakeAvailableInitialVersion(
        string manifestPackVersion,
        ReleaseStateDocument state)
    {
        var candidate = manifestPackVersion?.Trim() ?? string.Empty;
        if (!IsValidVersionName(candidate))
        {
            candidate = IsValidVersionName(_options.InitialVersion)
                ? _options.InitialVersion.Trim()
                : "initial";
        }

        var available = candidate;
        if (state.Versions.Any(item =>
                string.Equals(item.Version, available, StringComparison.OrdinalIgnoreCase)) ||
            VersionDirectoryExists(available))
        {
            available = candidate + "-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        }

        return available;
    }

    private static ReleaseChangeSummary CompareManifests(
        ManifestDocument oldManifest,
        ManifestDocument newManifest)
    {
        var added = 0;
        var updated = 0;
        var unchanged = 0;

        foreach (var (path, newFile) in newManifest.Files)
        {
            if (!oldManifest.Files.TryGetValue(path, out var oldFile))
            {
                added++;
            }
            else if (!string.Equals(oldFile.Sha1, newFile.Sha1, StringComparison.Ordinal) ||
                     oldFile.Size != newFile.Size)
            {
                updated++;
            }
            else
            {
                unchanged++;
            }
        }

        var removed = oldManifest.Files.Keys.Count(path => !newManifest.Files.ContainsKey(path));
        return new ReleaseChangeSummary(added, updated, removed, unchanged);
    }

    private ReleaseChangeRecord BuildChangeRecord(
        ManifestDocument? oldManifest,
        ManifestDocument newManifest,
        string version,
        string? previousVersion,
        DateTimeOffset publishedAt)
    {
        var added = new List<AddedFile>();
        var updated = new List<UpdatedFile>();
        var removed = new List<RemovedFile>();
        var unchanged = 0;

        if (oldManifest is null)
        {
            foreach (var (path, file) in newManifest.Files)
            {
                added.Add(new AddedFile(path, file.Sha1, file.Size));
            }
        }
        else
        {
            var oldFiles = oldManifest.Files;
            var newFiles = newManifest.Files;

            foreach (var (path, newFile) in newFiles)
            {
                if (!oldFiles.TryGetValue(path, out var oldFile))
                {
                    added.Add(new AddedFile(path, newFile.Sha1, newFile.Size));
                }
                else if (!string.Equals(oldFile.Sha1, newFile.Sha1, StringComparison.Ordinal) ||
                         oldFile.Size != newFile.Size)
                {
                    updated.Add(new UpdatedFile(
                        path,
                        oldFile.Sha1,
                        newFile.Sha1,
                        oldFile.Size,
                        newFile.Size));
                }
                else
                {
                    unchanged++;
                }
            }

            foreach (var (path, oldFile) in oldFiles)
            {
                if (!newFiles.ContainsKey(path))
                {
                    removed.Add(new RemovedFile(path, oldFile.Sha1, oldFile.Size));
                }
            }
        }

        return new ReleaseChangeRecord
        {
            Version = version,
            PreviousVersion = previousVersion,
            PublishedAt = publishedAt,
            Added = added.Count,
            Updated = updated.Count,
            Removed = removed.Count,
            Unchanged = unchanged,
            AddedFiles = added,
            UpdatedFiles = updated,
            RemovedFiles = removed,
        };
    }

    private async Task<ReleaseStateDocument?> TryLoadStateAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_stateFilePath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_stateFilePath, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<ReleaseStateDocument>(json, StateJsonOptions);
            if (state is null)
            {
                throw new InvalidOperationException("state.json 内容为空。");
            }

            state.Versions ??= new List<ReleaseVersionRecord>();
            return state;
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"无法读取状态文件 {_stateFilePath}：{exception.Message}",
                exception);
        }
    }

    private async Task SaveStateAsync(
        ReleaseStateDocument state,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_stateRoot);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, StateJsonOptions);
        await AtomicFile.WriteAllBytesAsync(_stateFilePath, bytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ManifestDocument> LoadManifestAsync(
        string manifestPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException("manifest 文件不存在。", manifestPath);
        }

        var bytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        return ManifestJson.Deserialize(bytes);
    }

    private async Task WriteJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, StateJsonOptions);
        await AtomicFile.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyUploadToFileAsync(
        Stream source,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        var total = 0L;

        try
        {
            await using var target = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            int read;
            while ((read = await source
                       .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                       .ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new ReleaseValidationException(
                        $"上传文件超过大小上限 {maxBytes} 字节。");
                }

                await target
                    .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
            }

            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteFile(destinationPath);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (total == 0)
        {
            TryDeleteFile(destinationPath);
            throw new ReleaseValidationException("上传的压缩包为空。");
        }
    }

    private string BuildManifestUrl(string version, bool isCurrent)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return _options.PublicPrefix + "/latest/manifest.json";
        }

        return isCurrent
            ? _options.PublicPrefix + "/latest/manifest.json"
            : _options.PublicPrefix + "/" + Uri.EscapeDataString(version) + "/manifest.json";
    }

    private static ReleaseStateDocument CloneState(ReleaseStateDocument state)
    {
        var json = JsonSerializer.Serialize(state, StateJsonOptions);
        return JsonSerializer.Deserialize<ReleaseStateDocument>(json, StateJsonOptions)
               ?? new ReleaseStateDocument();
    }

    private static DateTimeOffset? ParseManifestTime(ManifestDocument manifest)
    {
        return DateTimeOffset.TryParse(
            manifest.GeneratedAt,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var generatedAt)
            ? generatedAt
            : null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
