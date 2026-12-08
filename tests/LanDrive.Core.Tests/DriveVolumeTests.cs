using System.Text;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Core.Tests;

public class DriveVolumeTests
{
    private static (DriveVolume Volume, MemoryFileSystem Fs, TempDir Dir) Create(MemoryFileSystem? fs = null, bool readOnly = false)
    {
        fs ??= new MemoryFileSystem();
        var dir = new TempDir();
        var volume = new DriveVolume(new DirectSession(fs), new DriveVolumeOptions
        {
            CacheDirectory = dir.File("cache"),
            FailedUploadsDirectory = dir.File("failed"),
            DirectoryCacheTtl = TimeSpan.FromMinutes(1),
            ReadOnly = readOnly,
        });
        return (volume, fs, dir);
    }

    [Fact]
    public async Task ResolvesPathsIgnoringCase()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        fs.AddDirectory("/Docs");
        fs.AddFile("/Docs/Report.TXT", [1, 2, 3]);
        var (path, item) = await volume.ResolveAsync("\\docs\\report.txt");
        Assert.Equal("/Docs/Report.TXT", path);
        Assert.NotNull(item);
        Assert.Equal(3L, item!.Length);
        Assert.Null(await volume.GetItemAsync("/docs/missing.txt"));
        await Assert.ThrowsAsync<RemoteException>(() => volume.GetItemAsync("/nope/x.txt"));
    }

    [Fact]
    public async Task ReadsRangesWithOneSequentialStream()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        var data = Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray();
        fs.AddFile("/big.bin", data);
        var h = await volume.OpenAsync("/BIG.bin");
        var buffer = new byte[4096];
        long offset = 0;
        var copy = new MemoryStream();
        int n;
        while ((n = await volume.ReadAsync(h, offset, buffer)) > 0)
        {
            copy.Write(buffer, 0, n);
            offset += n;
        }
        Assert.Equal(data, copy.ToArray());
        Assert.Equal(1, fs.OpenReads);
        // A jump opens a new stream at the offset.
        Assert.Equal(10, await volume.ReadAsync(h, 50_000, buffer.AsMemory(0, 10)));
        Assert.Equal(data[50_000], buffer[0]);
        Assert.Equal(2, fs.OpenReads);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal(0, volume.OpenHandleCount);
    }

    [Fact]
    public async Task WithoutRandomAccessDownloadsOnceForJumps()
    {
        var (volume, fs, dir) = Create(new MemoryFileSystem(RemoteCapabilities.Write));
        using var _ = dir;
        var data = Encoding.ASCII.GetBytes("0123456789abcdef");
        fs.AddFile("/f", data);
        var h = await volume.OpenAsync("/f");
        var buffer = new byte[4];
        Assert.Equal(4, await volume.ReadAsync(h, 10, buffer));
        Assert.Equal("abcd", Encoding.ASCII.GetString(buffer));
        Assert.Equal(4, await volume.ReadAsync(h, 0, buffer));
        Assert.Equal("0123", Encoding.ASCII.GetString(buffer));
        Assert.Equal(1, fs.OpenReads);
        volume.Close(h);
    }

    [Fact]
    public async Task CreateWriteUploadsOnCleanup()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        var h = await volume.CreateAsync("/new.txt", directory: false);
        Assert.NotNull(fs.Read("/new.txt")); // empty file exists right away
        await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes("hello "), false, false);
        await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes("world"), writeToEndOfFile: true, constrainedIo: false);
        Assert.Equal(11L, h.Length);
        Assert.Equal(11L, (await volume.GetItemAsync("/NEW.TXT"))!.Length); // local length while writing
        var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        volume.SetLastWriteTime(h, mtime);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal("hello world", Encoding.UTF8.GetString(fs.Read("/new.txt")!));
        Assert.Equal(mtime, fs.Items["/new.txt"].Modified);
        Assert.Empty(Directory.EnumerateFiles(dir.File("cache")));
    }

    [Fact]
    public async Task EditOfExistingFileDownloadsFirst()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        fs.AddFile("/e.txt", Encoding.ASCII.GetBytes("abcdef"));
        var h = await volume.OpenAsync("/e.txt");
        await volume.WriteAsync(h, 2, Encoding.ASCII.GetBytes("XY"), false, false);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal("abXYef", Encoding.ASCII.GetString(fs.Read("/e.txt")!));

        // Overwrite (truncate to zero) does not download.
        int reads = fs.OpenReads;
        h = await volume.OpenAsync("/e.txt");
        await volume.SetLengthAsync(h, 0);
        await volume.WriteAsync(h, 0, Encoding.ASCII.GetBytes("new"), false, false);
        await volume.FlushAsync(h);
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal(reads, fs.OpenReads);
        Assert.Equal("new", Encoding.ASCII.GetString(fs.Read("/e.txt")!));
    }

    [Fact]
    public async Task ConstrainedIoDoesNotExtend()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        fs.AddFile("/c", [1, 2, 3, 4]);
        var h = await volume.OpenAsync("/c");
        Assert.Equal(2, await volume.WriteAsync(h, 2, new byte[] { 9, 9, 9, 9 }, false, constrainedIo: true));
        Assert.Equal(0, await volume.WriteAsync(h, 4, new byte[] { 9 }, false, constrainedIo: true));
        await volume.CleanupAsync(h, false);
        volume.Close(h);
        Assert.Equal(new byte[] { 1, 2, 9, 9 }, fs.Read("/c"));
    }

    [Fact]
    public async Task DirectoriesRenameAndDelete()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        var d = await volume.CreateAsync("/Folder", directory: true);
        volume.Close(d);
        var f = await volume.CreateAsync("/folder/a.txt", directory: false);
        await volume.WriteAsync(f, 0, new byte[] { 7 }, false, false);

        // Rename the folder while a file inside is open: the handle follows.
        await volume.RenameAsync("/FOLDER", "/Renamed", replace: false);
        Assert.Equal("/Renamed/a.txt", f.Path);
        await volume.CleanupAsync(f, false);
        volume.Close(f);
        Assert.Equal(new byte[] { 7 }, fs.Read("/Renamed/a.txt"));

        var folder = await volume.OpenAsync("/renamed");
        await Assert.ThrowsAsync<RemoteException>(() => volume.CheckCanDeleteAsync(folder));
        var file = await volume.OpenAsync("/renamed/A.TXT");
        await volume.CheckCanDeleteAsync(file);
        await volume.CleanupAsync(file, delete: true);
        volume.Close(file);
        await volume.CheckCanDeleteAsync(folder);
        await volume.CleanupAsync(folder, delete: true);
        volume.Close(folder);
        Assert.Empty(await volume.ListAsync("/"));
    }

    [Fact]
    public async Task RenameOntoExistingNeedsReplace()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        fs.AddFile("/a", [1]);
        fs.AddFile("/b", [2]);
        var ex = await Assert.ThrowsAsync<RemoteException>(() => volume.RenameAsync("/a", "/B", false));
        Assert.Equal(RemoteError.AlreadyExists, ex.Error);
        await volume.RenameAsync("/a", "/B", true);
        Assert.Equal(new byte[] { 1 }, fs.Read("/b"));
        Assert.Null(fs.Read("/a"));
        // Changing only the letter case is allowed.
        await volume.RenameAsync("/b", "/B", false);
        Assert.Equal(new byte[] { 1 }, fs.Read("/B"));
    }

    [Fact]
    public async Task ReadOnlyAndSystemFilesAndOffline()
    {
        var (volume, fs, dir) = Create(readOnly: true);
        using var _ = dir;
        fs.AddFile("/x", [1]);
        var ex = await Assert.ThrowsAsync<RemoteException>(() => volume.CreateAsync("/y", false));
        Assert.Equal(RemoteError.AccessDenied, ex.Error);

        var (rw, fs2, dir2) = Create();
        using var __ = dir2;
        var sys = await Assert.ThrowsAsync<RemoteException>(() => rw.CreateAsync("/desktop.ini", false));
        Assert.Equal(RemoteError.AccessDenied, sys.Error);
        Assert.True(rw.IsHidden(".git"));
        Assert.False(rw.IsHidden("git"));
        Assert.Null(fs2.Read("/desktop.ini"));
    }

    [Fact]
    public async Task FailedUploadKeepsACopy()
    {
        var (volume, fs, dir) = Create();
        using var _ = dir;
        UploadFailure? failure = null;
        volume.UploadFailed += (_, f) => failure = f;
        var h = await volume.CreateAsync("/doc.txt", false);
        await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes("precious"), false, false);
        fs.Broken = true;
        await Assert.ThrowsAsync<RemoteException>(() => volume.CleanupAsync(h, false));
        volume.Close(h);
        Assert.NotNull(failure);
        Assert.Equal("precious", File.ReadAllText(failure!.SavedCopy));
    }
}
