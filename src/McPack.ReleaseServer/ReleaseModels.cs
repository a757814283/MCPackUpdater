namespace McPack.ReleaseServer;

public sealed class ReleaseStateDocument
{
    public int StateVersion { get; set; } = 1;

    public string CurrentVersion { get; set; } = string.Empty;

    public DateTimeOffset? UpdatedAt { get; set; }

    public List<ReleaseVersionRecord> Versions { get; set; } = new();
}

public sealed class ReleaseVersionRecord
{
    public string Version { get; set; } = string.Empty;

    public DateTimeOffset PublishedAt { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }

    public int FileCount { get; set; }

    public long TotalBytes { get; set; }

    public string? ChangeFileName { get; set; }

    public ReleaseChangeSummary? ChangeSummary { get; set; }
}

public sealed record ReleaseChangeSummary(
    int Added,
    int Updated,
    int Removed,
    int Unchanged);

public sealed record AddedFile(string Path, string Sha1, long Size);

public sealed record UpdatedFile(
    string Path,
    string OldSha1,
    string NewSha1,
    long OldSize,
    long NewSize);

public sealed record RemovedFile(string Path, string Sha1, long Size);

public sealed class ReleaseChangeRecord
{
    public string Version { get; set; } = string.Empty;

    public string? PreviousVersion { get; set; }

    public DateTimeOffset PublishedAt { get; set; }

    public int Added { get; set; }

    public int Updated { get; set; }

    public int Removed { get; set; }

    public int Unchanged { get; set; }

    public List<AddedFile> AddedFiles { get; set; } = new();

    public List<UpdatedFile> UpdatedFiles { get; set; } = new();

    public List<RemovedFile> RemovedFiles { get; set; } = new();
}

public sealed record ReleaseVersionDto(
    string Version,
    bool Current,
    DateTimeOffset PublishedAt,
    DateTimeOffset? ArchivedAt,
    int FileCount,
    long TotalBytes,
    string ManifestUrl,
    ReleaseChangeSummary? ChangeSummary);

public sealed record ReleaseStatusDto(
    string CurrentVersion,
    string LatestManifestUrl,
    string PublicPrefix,
    long MaxUploadBytes,
    IReadOnlyList<ReleaseVersionDto> Versions);

public sealed record PublishReleaseResponse(
    string Version,
    string ManifestUrl,
    ReleaseChangeSummary Changes);

public sealed class DraftMetadata
{
    public int StateVersion { get; set; } = 1;

    public string BaseVersion { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed record DraftStatusDto(
    bool Exists,
    string BaseVersion,
    DateTimeOffset? CreatedAt,
    int FileCount,
    long TotalBytes);

public sealed record DraftEntryDto(
    string Name,
    string Path,
    long Size,
    DateTimeOffset LastModified);

public sealed record DraftDirectoryDto(
    string Path,
    IReadOnlyList<string> Directories,
    IReadOnlyList<DraftEntryDto> Files);

public sealed record DraftImportSummary(
    int Added,
    int Updated,
    int Deleted,
    int MissingDeletes);

public sealed record DraftImportResponse(
    DraftStatusDto Draft,
    bool DraftCreated,
    DraftImportSummary Summary);

public sealed record PublishDiffReleaseResponse(
    string Version,
    string ManifestUrl,
    ReleaseChangeSummary Changes,
    DraftImportSummary Import);

public sealed record RollbackReleaseResponse(
    string Version,
    string PreviousVersion,
    string ManifestUrl);

public sealed record ExcludePatternsDto(IReadOnlyList<string> Patterns);

public sealed class UpdateExcludePatternsRequest
{
    public List<string>? Patterns { get; set; }
}

public sealed record RegenerateManifestResponse(
    string Version,
    string GeneratedAt,
    int FileCount,
    long TotalBytes,
    int ExcludedFileCount,
    bool GeneratedAtPreserved,
    ReleaseChangeSummary? Changes,
    IReadOnlyList<string> Warnings);

public sealed class ReleaseValidationException : Exception
{
    public ReleaseValidationException(string message)
        : base(message)
    {
    }
}

public sealed class ReleaseConflictException : Exception
{
    public ReleaseConflictException(string message)
        : base(message)
    {
    }
}
