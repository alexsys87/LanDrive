using System.Collections.Concurrent;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Core.Tests;

public class ChangeWatchTests
{
    private static DriveVolume Create(MemoryFileSystem fs, TempDir dir, TimeSpan poll) =>
        new(new DirectSession(fs), new DriveVolumeOptions
        {
            CacheDirectory = dir.File("cache"),
            FailedUploadsDirectory = dir.File("failed"),
            DirectoryCacheTtl = TimeSpan.FromMinutes(5),
            ChangePollInterval = poll,
        });

    [Fact]
    public async Task ReportsChangesMadeOnTheServer()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        fs.AddDirectory("/docs");
        fs.AddFile("/docs/old.txt", [1]);
        fs.AddFile("/docs/edit.txt", [1]);
        fs.AddDirectory("/docs/sub");
        using var volume = Create(fs, dir, TimeSpan.FromMilliseconds(50));
        var changes = new ConcurrentQueue<DriveChange>();
        volume.ChangesDetected += (_, list) => { foreach (var c in list) changes.Enqueue(c); };

        Assert.Equal(3, (await volume.ListAsync("/DOCS")).Count);
        Assert.Contains("/docs", volume.WatchedFolders);

        fs.AddFile("/docs/new.txt", [1, 2]);
        fs.AddFile("/docs/edit.txt", [1, 2, 3]);
        await fs.DeleteFileAsync("/docs/old.txt", default);
        await fs.DeleteDirectoryAsync("/docs/sub", default);

        await Wait.UntilAsync(() => changes.Count >= 4);
        var all = changes.ToList();
        Assert.Contains(new DriveChange("/docs/new.txt", DriveChangeKind.Added, false), all);
        Assert.Contains(new DriveChange("/docs/edit.txt", DriveChangeKind.Modified, false), all);
        Assert.Contains(new DriveChange("/docs/old.txt", DriveChangeKind.Removed, false), all);
        Assert.Contains(new DriveChange("/docs/sub", DriveChangeKind.Removed, true), all);

        // The drive shows the new state right away (the poll refreshed the cache).
        var names = (await volume.ListAsync("/docs")).Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(new List<string> { "edit.txt", "new.txt" }, names);

        // No change, no report.
        await Task.Delay(200);
        Assert.Equal(4, changes.Count);
    }

    [Fact]
    public async Task OwnChangesAreNotReported()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        using var volume = Create(fs, dir, TimeSpan.FromMilliseconds(30));
        int reports = 0;
        volume.ChangesDetected += (_, _) => Interlocked.Increment(ref reports);
        await volume.ListAsync("/");
        var h = await volume.CreateAsync("/mine.txt", false);
        await volume.WriteAsync(h, 0, new byte[] { 1 }, false, false);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        await volume.RenameAsync("/mine.txt", "/moved.txt", false);
        await Task.Delay(200);
        Assert.Equal(0, reports);
    }

    [Fact]
    public async Task ChangesThroughTheFileBrowserAreReported()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        using var volume = Create(fs, dir, TimeSpan.Zero); // no polling
        var changes = new List<DriveChange>();
        volume.ChangesDetected += (_, list) => changes.AddRange(list);
        await volume.ListAsync("/");
        fs.AddDirectory("/uploaded");
        await volume.ChangedOutsideAsync("/uploaded");
        Assert.Equal(new DriveChange("/uploaded", DriveChangeKind.Added, true), Assert.Single(changes));
        Assert.Empty(volume.WatchedFolders);
    }

    [Fact]
    public async Task ExpiredListingIsComparedToo()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        using var volume = new DriveVolume(new DirectSession(fs), new DriveVolumeOptions
        {
            CacheDirectory = dir.File("cache"),
            FailedUploadsDirectory = dir.File("failed"),
            DirectoryCacheTtl = TimeSpan.Zero,
        });
        var changes = new List<DriveChange>();
        volume.ChangesDetected += (_, list) => changes.AddRange(list);
        await volume.ListAsync("/");
        fs.AddFile("/x", [1]);
        await volume.ListAsync("/");
        Assert.Equal(new DriveChange("/x", DriveChangeKind.Added, false), Assert.Single(changes));
    }
}
