using McPack.Core.Client;
using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class UpdateRunnerTests
{
    private const string StateFileName = ".mcpack_state.json";

    [Fact]
    public async Task First_install_downloads_all_files_and_writes_state()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        remote.WriteFile("config/测试 文件.toml", "配置");
        remote.WriteFile("config/100% #1.toml", "odd name");
        remote.WriteFile("empty.bin", Array.Empty<byte>());
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server, retryCount: 0), http);

        var result = await runner.RunAsync();

        Assert.True(result.Success);
        Assert.Equal("4.1.0", result.PackVersion);
        Assert.Equal(4, result.Added);
        Assert.Equal(0, result.Updated);
        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.Failed);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
        Assert.NotNull(result.Plan);
        Assert.Equal(4, result.Plan!.Downloads.Count);

        Assert.Equal("alpha", await File.ReadAllTextAsync(client.GetPath("mods/a.jar")));
        Assert.Equal("配置", await File.ReadAllTextAsync(client.GetPath("config/测试 文件.toml")));
        Assert.Equal("odd name", await File.ReadAllTextAsync(client.GetPath("config/100% #1.toml")));
        Assert.Equal(0, new FileInfo(client.GetPath("empty.bin")).Length);

        var statePath = client.GetPath(StateFileName);
        Assert.True(File.Exists(statePath));
        var state = ManifestJson.Deserialize(await File.ReadAllBytesAsync(statePath));
        Assert.Equal("4.1.0", state.PackVersion);
        Assert.Equal(4, state.Files.Count);

        var tempRoot = client.GetPath(".mcpack_tmp");
        if (Directory.Exists(tempRoot))
        {
            Assert.Empty(Directory.GetDirectories(tempRoot));
        }
    }

    [Fact]
    public async Task Local_deletion_and_content_change_are_repaired_and_unchanged_file_is_skipped()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/delete-me.jar", "delete");
        remote.WriteFile("config/change-me.toml", "one");
        remote.WriteFile("mods/keep.jar", "keep");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);

        var first = await runner.RunAsync();
        Assert.True(first.Success);

        File.Delete(client.GetPath("mods/delete-me.jar"));
        await File.WriteAllTextAsync(client.GetPath("config/change-me.toml"), "two");

        var second = await runner.RunAsync();

        Assert.True(second.Success);
        Assert.Equal(0, second.Added);
        Assert.Equal(2, second.Updated);
        Assert.Equal(0, second.Removed);
        Assert.Equal(1, second.Skipped);
        Assert.NotNull(second.Plan);
        Assert.Equal(2, second.Plan!.Downloads.Count);
        Assert.Equal(1, second.Plan.SkippedFiles);
        Assert.Equal("delete", await File.ReadAllTextAsync(client.GetPath("mods/delete-me.jar")));
        Assert.Equal("one", await File.ReadAllTextAsync(client.GetPath("config/change-me.toml")));
        Assert.Equal("keep", await File.ReadAllTextAsync(client.GetPath("mods/keep.jar")));

        var third = await runner.RunAsync();
        Assert.True(third.Success);
        Assert.Equal(0, third.Added);
        Assert.Equal(0, third.Updated);
        Assert.Equal(0, third.Removed);
        Assert.Equal(3, third.Skipped);
        Assert.Empty(third.Plan!.Downloads);
    }

    [Fact]
    public async Task Server_removal_conditionally_deletes_unmodified_file_and_keeps_backup()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/old.jar", "old");
        remote.WriteFile("mods/keep.jar", "keep");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);

        Assert.True((await runner.RunAsync()).Success);

        File.Delete(remote.GetPath("mods/old.jar"));
        await GenerateManifestAsync(remote.Root, "4.1.1");

        var result = await runner.RunAsync();

        Assert.True(result.Success);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Removed);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Failed);
        Assert.False(File.Exists(client.GetPath("mods/old.jar")));
        Assert.True(File.Exists(client.GetPath("mods/keep.jar")));

        var backupFiles = Directory.GetFiles(
            client.GetPath(".mcpack_backup"),
            "old.jar",
            SearchOption.AllDirectories);
        var backupFile = Assert.Single(backupFiles);
        Assert.Equal("old", await File.ReadAllTextAsync(backupFile));

        var state = ManifestJson.Deserialize(
            await File.ReadAllBytesAsync(client.GetPath(StateFileName)));
        Assert.DoesNotContain("mods/old.jar", state.Files.Keys);
        Assert.Contains("mods/keep.jar", state.Files.Keys);
    }

    [Fact]
    public async Task Player_modified_file_is_preserved_when_server_removes_it()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/old.jar", "old");
        remote.WriteFile("mods/keep.jar", "keep");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);

        Assert.True((await runner.RunAsync()).Success);
        await File.WriteAllTextAsync(client.GetPath("mods/old.jar"), "player edit");

        File.Delete(remote.GetPath("mods/old.jar"));
        await GenerateManifestAsync(remote.Root, "4.1.1");

        var result = await runner.RunAsync();

        Assert.True(result.Success);
        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.Failed);
        Assert.NotEmpty(result.Warnings);
        Assert.Contains(result.Warnings, warning => warning.Contains("mods/old.jar"));
        Assert.Equal("player edit", await File.ReadAllTextAsync(client.GetPath("mods/old.jar")));

        var state = ManifestJson.Deserialize(
            await File.ReadAllBytesAsync(client.GetPath(StateFileName)));
        Assert.DoesNotContain("mods/old.jar", state.Files.Keys);

        var secondRun = await runner.RunAsync();
        Assert.True(secondRun.Success);
        Assert.Equal("player edit", await File.ReadAllTextAsync(client.GetPath("mods/old.jar")));
    }

    [Fact]
    public async Task Unsafe_manifest_aborts_before_any_download_or_state_write()
    {
        using var remote = new TempDirectory();
        var evilFileName = "evil-" + Guid.NewGuid().ToString("N") + ".txt";
        var sha1 = new string('a', 40);
        var json = $$"""
            {
              "manifestVersion": 1,
              "packVersion": "evil",
              "generatedAt": "2026-12-05T10:00:00Z",
              "files": {
                "../{{evilFileName}}": { "sha1": "{{sha1}}", "size": 1 },
                "/etc/passwd": { "sha1": "{{sha1}}", "size": 1 },
                "C:\\evil.txt": { "sha1": "{{sha1}}", "size": 1 }
              }
            }
            """;
        await File.WriteAllTextAsync(remote.GetPath("manifest.json"), json);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);

        var result = await runner.RunAsync();

        Assert.False(result.Success);
        Assert.NotEmpty(result.Errors);
        Assert.Contains(result.Errors, error => error.Contains(".."));
        Assert.False(File.Exists(client.GetPath(StateFileName)));

        var outsidePath = Path.GetFullPath(Path.Combine(client.Root, "..", evilFileName));
        Assert.False(File.Exists(outsidePath));
        Assert.False(File.Exists(client.GetPath("evil.txt")));
        Assert.Equal(0, server.GetRequestCount(evilFileName));
    }

    [Fact]
    public async Task Download_failure_aborts_before_apply_and_leaves_no_state()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/good.jar", "good");
        remote.WriteFile("mods/missing.jar", "missing");
        await GenerateManifestAsync(remote.Root);
        File.Delete(remote.GetPath("mods/missing.jar"));

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server, retryCount: 0), http);

        var result = await runner.RunAsync();

        Assert.False(result.Success);
        Assert.True(result.Failed >= 1);
        Assert.Contains(result.Errors, error => error.Contains("mods/missing.jar"));
        Assert.False(File.Exists(client.GetPath("mods/good.jar")));
        Assert.False(File.Exists(client.GetPath("mods/missing.jar")));
        Assert.False(File.Exists(client.GetPath(StateFileName)));
    }

    [Fact]
    public async Task Dry_run_does_not_download_or_write_state()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);

        var result = await runner.RunAsync(dryRun: true);

        Assert.True(result.Success);
        Assert.True(result.DryRun);
        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Failed);
        Assert.NotNull(result.Plan);
        Assert.Single(result.Plan!.Downloads);
        Assert.False(File.Exists(client.GetPath("mods/a.jar")));
        Assert.False(File.Exists(client.GetPath(StateFileName)));
        Assert.Equal(0, server.GetRequestCount("mods/a.jar"));
    }

    [Fact]
    public async Task Force_redownloads_files_even_when_local_hash_is_correct()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);

        Assert.True((await runner.RunAsync()).Success);
        var result = await runner.RunAsync(force: true);

        Assert.True(result.Success);
        Assert.NotNull(result.Plan);
        Assert.True(result.Plan!.Force);
        Assert.Single(result.Plan.Downloads);
        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(2, server.GetRequestCount("mods/a.jar"));
    }

    [Fact]
    public async Task Transient_server_failure_is_retried()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        server.FailNextRequests("mods/a.jar", 1);

        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(
            CreateUpdateOptions(client, server, retryCount: 1, retryBaseDelay: TimeSpan.FromMilliseconds(10)),
            http);

        var result = await runner.RunAsync();

        Assert.True(result.Success);
        Assert.Equal("alpha", await File.ReadAllTextAsync(client.GetPath("mods/a.jar")));
        Assert.Equal(2, server.GetRequestCount("mods/a.jar"));
    }

    [Fact]
    public async Task Working_directory_holds_state_temp_and_backups_while_target_holds_game_files()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        remote.WriteFile("mods/old.jar", "old");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var target = new TempDirectory();
        using var work = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(
            CreateUpdateOptions(target, server, workingDirectory: work),
            http);

        var first = await runner.RunAsync();

        Assert.True(first.Success);
        Assert.Equal("alpha", await File.ReadAllTextAsync(target.GetPath("mods/a.jar")));
        Assert.True(File.Exists(work.GetPath(StateFileName)));
        Assert.False(File.Exists(target.GetPath(StateFileName)));

        var markerPath = work.GetPath(StateFileName + ".target");
        Assert.True(File.Exists(markerPath));
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(target.Root),
            (await File.ReadAllTextAsync(markerPath)).Trim());

        File.Delete(remote.GetPath("mods/old.jar"));
        await GenerateManifestAsync(remote.Root, "4.1.1");

        var second = await runner.RunAsync();

        Assert.True(second.Success);
        Assert.Equal(1, second.Removed);
        Assert.False(File.Exists(target.GetPath("mods/old.jar")));

        var backupFiles = Directory.GetFiles(
            work.GetPath(".mcpack_backup"),
            "old.jar",
            SearchOption.AllDirectories);
        Assert.Single(backupFiles);
        Assert.Equal("old", await File.ReadAllTextAsync(backupFiles[0]));

        Assert.False(Directory.Exists(target.GetPath(".mcpack_backup")));
        Assert.False(Directory.Exists(target.GetPath(".mcpack_tmp")));
    }

    [Fact]
    public async Task Changing_target_with_the_same_working_directory_does_not_delete_files_from_new_target()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        remote.WriteFile("mods/exported.jar", "exported");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var targetA = new TempDirectory();
        using var targetB = new TempDirectory();
        using var work = new TempDirectory();
        using var http = CreateHttpClient();

        using (var runnerA = new UpdateRunner(
                   CreateUpdateOptions(targetA, server, workingDirectory: work),
                   http))
        {
            Assert.True((await runnerA.RunAsync()).Success);
        }

        Directory.CreateDirectory(targetB.GetPath("mods"));
        File.Copy(targetA.GetPath("mods/a.jar"), targetB.GetPath("mods/a.jar"));
        File.Copy(targetA.GetPath("mods/exported.jar"), targetB.GetPath("mods/exported.jar"));

        File.Delete(remote.GetPath("mods/exported.jar"));
        await GenerateManifestAsync(remote.Root, "4.1.1");

        using var runnerB = new UpdateRunner(
            CreateUpdateOptions(targetB, server, workingDirectory: work),
            http);
        var result = await runnerB.RunAsync();

        Assert.True(result.Success);
        Assert.Equal(0, result.Removed);
        Assert.Contains(result.Warnings, warning => warning.Contains("另一个目标目录"));
        Assert.True(File.Exists(targetB.GetPath("mods/exported.jar")));
        Assert.True(File.Exists(targetB.GetPath("mods/a.jar")));

        var marker = (await File.ReadAllTextAsync(work.GetPath(StateFileName + ".target"))).Trim();
        Assert.Equal(Path.TrimEndingDirectorySeparator(targetB.Root), marker);
    }

    [Fact]
    public async Task Result_and_progress_report_download_count_and_bytes()
    {
        using var remote = new TempDirectory();
        remote.WriteFile("mods/a.jar", "alpha");
        remote.WriteFile("config/b.toml", "beta-beta");
        await GenerateManifestAsync(remote.Root);

        await using var server = new TestHttpServer(remote.Root);
        using var client = new TempDirectory();
        using var http = CreateHttpClient();
        using var runner = new UpdateRunner(CreateUpdateOptions(client, server), http);
        var progress = new CollectingProgress();

        var first = await runner.RunAsync(progress: progress);

        Assert.True(first.Success);
        Assert.Equal(2, first.Added);
        Assert.Equal(14, first.Plan!.TotalDownloadBytes);
        Assert.Equal(14, first.UpdatedBytes);

        Assert.Contains(progress.Items, item =>
            item.Phase == UpdatePhase.Downloading &&
            item.Completed == 2 &&
            item.Total == 2 &&
            item.BytesCompleted == 14 &&
            item.BytesTotal == 14);

        var second = await runner.RunAsync();

        Assert.True(second.Success);
        Assert.Equal(0, second.Added);
        Assert.Equal(0, second.UpdatedBytes);

        var dryRun = await runner.RunAsync(dryRun: true, force: true);

        Assert.True(dryRun.Success);
        Assert.True(dryRun.DryRun);
        Assert.Equal(14, dryRun.UpdatedBytes);
    }

    [Fact]
    public void Default_excludes_cover_updater_working_files()
    {
        Assert.Contains(".mcpack_state.json", DefaultExcludes.Patterns);
        Assert.Contains(".mcpack_state.json.target", DefaultExcludes.Patterns);
        Assert.Contains(".mcpack_logs/**", DefaultExcludes.Patterns);
        Assert.Contains(".mcpack_backup/**", DefaultExcludes.Patterns);
    }

    private sealed class CollectingProgress : IProgress<UpdateProgress>
    {
        private readonly List<UpdateProgress> _items = new();

        public IReadOnlyList<UpdateProgress> Items
        {
            get
            {
                lock (_items)
                {
                    return _items.ToArray();
                }
            }
        }

        public void Report(UpdateProgress value)
        {
            lock (_items)
            {
                _items.Add(value);
            }
        }
    }

    private static async Task GenerateManifestAsync(string sourceDirectory, string version = "4.1.0")
    {
        await ManifestGenerator.GenerateAsync(new GenerateOptions
        {
            SourceDirectory = sourceDirectory,
            PackVersion = version,
            OutputManifestPath = Path.Combine(sourceDirectory, "manifest.json"),
            ExcludePatterns = [],
            MaxConcurrency = 2,
        });
    }

    private static UpdateOptions CreateUpdateOptions(
        TempDirectory client,
        TestHttpServer server,
        int retryCount = 0,
        TimeSpan? retryBaseDelay = null,
        TempDirectory? workingDirectory = null)
    {
        return new UpdateOptions
        {
            ManifestUri = server.ManifestUri,
            RootDirectory = client.Root,
            WorkingDirectory = workingDirectory?.Root ?? string.Empty,
            MaxConcurrency = 2,
            RetryCount = retryCount,
            RetryBaseDelay = retryBaseDelay ?? TimeSpan.Zero,
            ManifestRequestTimeout = TimeSpan.FromSeconds(10),
            FileRequestTimeout = TimeSpan.FromSeconds(30),
            BackupRemovedFiles = true,
        };
    }

    private static HttpClient CreateHttpClient()
    {
        return new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }
}
