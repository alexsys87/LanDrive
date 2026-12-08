using System.Text;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Core.Tests;

/// <summary>Background uploads and the read cache of <see cref="DriveVolume"/>.</summary>
public class BackgroundUploadTests
{
    private static DriveVolume Create(DirectSession session, TempDir dir, long readCache = 0, int attempts = 5, TimeSpan? poll = null) =>
        new(session, new DriveVolumeOptions
        {
            CacheDirectory = dir.File("cache"),
            FailedUploadsDirectory = dir.File("failed"),
            DirectoryCacheTtl = TimeSpan.FromMinutes(1),
            BackgroundUploads = true,
            UploadAttempts = attempts,
            UploadRetryDelay = TimeSpan.FromMilliseconds(10),
            // Long by default: the worker then runs only when signalled, which keeps the tests deterministic.
            UploadPollInterval = poll ?? TimeSpan.FromHours(1),
            ReadCacheBytes = readCache,
        });

    private static async Task WriteFileAsync(DriveVolume volume, string path, string text)
    {
        var h = await volume.CreateAsync(path, directory: false);
        await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes(text), false, false);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
    }

    private static async Task<string> ReadFileAsync(DriveVolume volume, string path)
    {
        var h = await volume.OpenAsync(path);
        var buffer = new byte[h.Length];
        int n = await volume.ReadAsync(h, 0, buffer);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        return Encoding.UTF8.GetString(buffer, 0, n);
    }

    private static async Task WaitUploadedAsync(DriveVolume volume)
    {
        volume.ResumeUploads();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await volume.WaitForUploadsAsync(cts.Token);
    }

    [Fact]
    public async Task SavesWhileOfflineAndUploadsWhenBack()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        fs.AddDirectory("/docs");
        var session = new DirectSession(fs);
        using var volume = Create(session, dir);
        await volume.ListAsync("/docs"); // known listing, reused offline

        session.IsOnline = false;
        await WriteFileAsync(volume, "/docs/a.txt", "hello");
        Assert.Null(fs.Read("/docs/a.txt"));
        Assert.Equal(1, volume.PendingUploadCount);
        var listed = Assert.Single(await volume.ListAsync("/DOCS"));
        Assert.Equal("a.txt", listed.Name);
        Assert.Equal(5L, listed.Length);
        Assert.Equal("hello", await ReadFileAsync(volume, "/docs/A.txt"));

        session.IsOnline = true;
        await WaitUploadedAsync(volume);
        Assert.Equal("hello", Encoding.UTF8.GetString(fs.Read("/docs/a.txt")!));
        Assert.Equal(0, volume.PendingUploadCount);
        Assert.Equal(5L, (await volume.GetItemAsync("/docs/a.txt"))!.Length);
    }

    [Fact]
    public async Task QueueSurvivesRestart()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        var session = new DirectSession(fs);
        using (var volume = Create(session, dir))
        {
            await volume.ListAsync("/");
            session.IsOnline = false;
            await WriteFileAsync(volume, "/kept.txt", "survives");
        }
        session.IsOnline = true;
        using (var volume = Create(session, dir))
        {
            Assert.Equal(1, volume.PendingUploadCount);
            await WaitUploadedAsync(volume);
        }
        Assert.Equal("survives", Encoding.UTF8.GetString(fs.Read("/kept.txt")!));
    }

    [Fact]
    public async Task NewerVersionReplacesQueuedOne()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        var session = new DirectSession(fs);
        using var volume = Create(session, dir);
        await volume.ListAsync("/");
        session.IsOnline = false;
        await WriteFileAsync(volume, "/v.txt", "one");
        var h = await volume.OpenAsync("/v.txt");
        await volume.SetLengthAsync(h, 0);
        await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes("two!"), false, false);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal(1, volume.PendingUploadCount);

        session.IsOnline = true;
        await WaitUploadedAsync(volume);
        Assert.Equal("two!", Encoding.UTF8.GetString(fs.Read("/v.txt")!));
        Assert.Equal(1, fs.Uploads);
    }

    [Fact]
    public async Task RejectedFileGoesToFailedUploads()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem { UploadError = RemoteError.AccessDenied };
        var session = new DirectSession(fs);
        using var volume = Create(session, dir, attempts: 2, poll: TimeSpan.FromMilliseconds(20));
        UploadFailure? failure = null;
        volume.UploadFailed += (_, f) => failure = f;
        await WriteFileAsync(volume, "/no.txt", "precious");
        await WaitUploadedAsync(volume);
        Assert.NotNull(failure);
        Assert.Equal("/no.txt", failure!.RemotePath);
        Assert.Equal("precious", File.ReadAllText(failure.SavedCopy));
        Assert.Null(fs.Read("/no.txt"));
    }

    [Fact]
    public async Task ConnectionErrorsDoNotCountAsAttempts()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        var session = new DirectSession(fs);
        using var volume = Create(session, dir, attempts: 1, poll: TimeSpan.FromMilliseconds(20));
        await volume.ListAsync("/");
        fs.Broken = true; // ConnectionLost on every call
        await WriteFileAsync(volume, "/wait.txt", "later");
        await Task.Delay(200);
        Assert.Equal(1, volume.PendingUploadCount);
        Assert.Contains("broken", volume.PendingUploads[0].LastError);
        fs.Broken = false;
        await WaitUploadedAsync(volume);
        Assert.Equal("later", Encoding.UTF8.GetString(fs.Read("/wait.txt")!));
    }

    [Fact]
    public async Task DeletingAQueuedFileCancelsItsUpload()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        var session = new DirectSession(fs);
        using var volume = Create(session, dir);
        await volume.ListAsync("/");
        session.IsOnline = false;
        await WriteFileAsync(volume, "/temp.txt", "x");
        var h = await volume.OpenAsync("/temp.txt");
        await volume.CheckCanDeleteAsync(h); // only local: deletable offline
        await volume.CleanupAsync(h, delete: true);
        volume.Close(h);
        Assert.Equal(0, volume.PendingUploadCount);
        Assert.Empty(await volume.ListAsync("/"));

        session.IsOnline = true;
        await WaitUploadedAsync(volume);
        Assert.Equal(0, fs.Uploads);
    }

    [Fact]
    public async Task SaveThroughTemporaryFileAndRename()
    {
        // The way editors save: write a temporary file, then rename it over the document.
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        fs.AddFile("/doc.txt", Encoding.UTF8.GetBytes("old"));
        var session = new DirectSession(fs);
        using var volume = Create(session, dir);
        await volume.ListAsync("/");

        await WriteFileAsync(volume, "/~doc.tmp", "new text");
        await volume.RenameAsync("/~doc.tmp", "/DOC.txt", replace: true);
        var listed = Assert.Single(await volume.ListAsync("/"));
        Assert.Equal("doc.txt", listed.Name);
        Assert.Equal(8L, listed.Length);

        await WaitUploadedAsync(volume);
        Assert.Equal("new text", Encoding.UTF8.GetString(fs.Read("/doc.txt")!));
        Assert.Null(fs.Read("/~doc.tmp"));
        Assert.DoesNotContain(fs.Items.Keys, k => k.Contains('~'));
    }

    [Fact]
    public async Task RenamingAFolderMovesItsQueuedFiles()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        fs.AddDirectory("/a");
        var session = new DirectSession(fs);
        using var volume = Create(session, dir);
        await WriteFileAsync(volume, "/a/f.txt", "inside");
        await volume.RenameAsync("/a", "/b", replace: false);
        await WaitUploadedAsync(volume);
        Assert.Equal("inside", Encoding.UTF8.GetString(fs.Read("/b/f.txt")!));
        Assert.Null(fs.Read("/a/f.txt"));
    }

    [Fact]
    public async Task FolderWithQueuedFilesIsNotEmpty()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        fs.AddDirectory("/d");
        var session = new DirectSession(fs);
        using var volume = Create(session, dir);
        await WriteFileAsync(volume, "/d/f.txt", "1");
        var folder = await volume.OpenAsync("/d");
        var ex = await Assert.ThrowsAsync<RemoteException>(() => volume.CheckCanDeleteAsync(folder));
        Assert.Equal(RemoteError.DirectoryNotEmpty, ex.Error);
        volume.Close(folder);
    }

    [Fact]
    public async Task ReadCacheServesRepeatedAndOfflineReads()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        var data = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
        fs.AddFile("/big.bin", data);
        var session = new DirectSession(fs);
        using var volume = Create(session, dir, readCache: 10_000_000);

        // Read sequentially in chunks, as Windows does.
        var h = await volume.OpenAsync("/big.bin");
        var buffer = new byte[65536];
        var copy = new MemoryStream();
        long offset = 0;
        int n;
        while ((n = await volume.ReadAsync(h, offset, buffer)) > 0)
        {
            copy.Write(buffer, 0, n);
            offset += n;
        }
        volume.Close(h);
        Assert.Equal(data, copy.ToArray());
        Assert.Equal(1, volume.Cache!.Count);
        int reads = fs.OpenReads;

        Assert.Equal(data.Length, Encoding.Latin1.GetBytes(await ReadLatin1Async(volume, "/big.bin")).Length);
        Assert.Equal(reads, fs.OpenReads); // from the cache

        session.IsOnline = false;
        Assert.Equal(data, Encoding.Latin1.GetBytes(await ReadLatin1Async(volume, "/big.bin")));

        // Changed on the server: the cached copy is not used.
        session.IsOnline = true;
        fs.AddFile("/big.bin", [1, 2, 3]);
        volume.InvalidateAll();
        Assert.Equal(new byte[] { 1, 2, 3 }, Encoding.Latin1.GetBytes(await ReadLatin1Async(volume, "/big.bin")));
        Assert.Equal(reads + 1, fs.OpenReads);
    }

    private static async Task<string> ReadLatin1Async(DriveVolume volume, string path)
    {
        var h = await volume.OpenAsync(path);
        var buffer = new byte[h.Length];
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await volume.ReadAsync(h, total, buffer.AsMemory(total, Math.Min(65536, buffer.Length - total)));
            if (n == 0) break;
            total += n;
        }
        volume.Close(h);
        return Encoding.Latin1.GetString(buffer, 0, total);
    }

    [Fact]
    public async Task UploadedFilesAreCachedAndEditableOffline()
    {
        using var dir = new TempDir();
        var fs = new MemoryFileSystem();
        var session = new DirectSession(fs);
        using var volume = Create(session, dir, readCache: 1_000_000);
        await WriteFileAsync(volume, "/notes.txt", "draft");
        await WaitUploadedAsync(volume);
        Assert.Equal(1, volume.Cache!.Count);

        Assert.Equal("draft", await ReadFileAsync(volume, "/notes.txt"));
        Assert.Equal(0, fs.OpenReads);

        // Edit while the server is away: the old content comes from the cache.
        session.IsOnline = false;
        var h = await volume.OpenAsync("/notes.txt");
        await volume.WriteAsync(h, 5, Encoding.UTF8.GetBytes(" v2"), false, false);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal("draft v2", await ReadFileAsync(volume, "/notes.txt"));

        session.IsOnline = true;
        await WaitUploadedAsync(volume);
        Assert.Equal("draft v2", Encoding.UTF8.GetString(fs.Read("/notes.txt")!));
        Assert.Equal(0, fs.OpenReads);
    }

    [Fact]
    public void ReadCacheEvictsLeastRecentlyUsedAndPersists()
    {
        using var dir = new TempDir();
        var folder = dir.File("rc");
        var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new ReadCache(folder, maxBytes: 10, maxFileBytes: 10);
        Assert.True(cache.Store("/a", new MemoryStream(new byte[6]), new RemoteItem("a", false, 6, t)));
        Assert.True(cache.Store("/b", new MemoryStream(new byte[6]), new RemoteItem("b", false, 6, t)));
        Assert.False(cache.Contains("/a"));
        Assert.True(cache.Contains("/b"));
        Assert.False(cache.Store("/big", new MemoryStream(new byte[11]), new RemoteItem("big", false, 11, t)));

        var reopened = new ReadCache(folder, 10, 10);
        Assert.True(reopened.Contains("/b"));
        using (var s = reopened.TryOpen("/b", new RemoteItem("b", false, 6, t.AddSeconds(1)))) Assert.NotNull(s);
        Assert.Null(reopened.TryOpen("/b", new RemoteItem("b", false, 7, t)));
        Assert.False(reopened.Contains("/b"));
        Assert.Empty(Directory.EnumerateFiles(folder));
    }

    [Fact]
    public void ReadCacheFillNeedsEveryByteInOrder()
    {
        using var dir = new TempDir();
        var cache = new ReadCache(dir.File("rc"), 1000, 1000);
        var item = new RemoteItem("f", false, 4, DateTime.UtcNow);
        using (var fill = cache.BeginFill("/f", item)!)
        {
            fill.Append(0, [1, 2]);
            fill.Append(3, [4]); // gap
            Assert.False(fill.IsActive);
        }
        Assert.False(cache.Contains("/f"));
        using (var fill = cache.BeginFill("/f", item)!)
        {
            fill.Append(0, [1, 2]);
            fill.Append(2, [3, 4]);
        }
        Assert.True(cache.Contains("/f"));
    }
}
