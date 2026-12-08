using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace LanDrive.Mount;

/// <summary>
/// WinFsp callbacks translated to <see cref="DriveVolume"/> calls. Callbacks run on WinFsp's dispatcher
/// threads, so waiting for the asynchronous volume operations there is safe.
/// </summary>
internal sealed class WinFspFileSystem(DriveVolume volume, string volumeLabel) : FileSystemBase
{
    private const uint FileAttributeReadOnly = 0x1;
    private const uint FileAttributeHidden = 0x2;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeArchive = 0x20;
    private const uint AllocationUnit = 4096;

    // Everyone may do everything; the server decides what is really allowed.
    private static readonly byte[] DefaultSecurity = Sddl("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)");

    private static byte[] Sddl(string sddl)
    {
        var sd = new RawSecurityDescriptor(sddl);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>Last error of a callback, for the log.</summary>
    public event EventHandler<Exception>? OperationFailed;

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        host.VolumeSerialNumber = (uint)(host.VolumeCreationTime / (10000 * 1000));
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.PassQueryDirectoryPattern = false;
        host.FlushAndPurgeOnCleanup = true; // other programs see uploaded content, not a stale page cache
        host.FileInfoTimeout = 1000;
        return STATUS_SUCCESS;
    }

    public override int ExceptionHandler(Exception ex)
    {
        OperationFailed?.Invoke(this, ex);
        return StatusOf(ex);
    }

    internal static int StatusOf(Exception ex) => ex switch
    {
        RemoteException r => r.Error switch
        {
            RemoteError.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
            RemoteError.AlreadyExists => STATUS_OBJECT_NAME_COLLISION,
            RemoteError.AccessDenied => STATUS_ACCESS_DENIED,
            RemoteError.DirectoryNotEmpty => STATUS_DIRECTORY_NOT_EMPTY,
            RemoteError.NotSupported => STATUS_NOT_SUPPORTED,
            RemoteError.Offline or RemoteError.ConnectionLost => STATUS_NETWORK_UNREACHABLE,
            RemoteError.Timeout => STATUS_IO_TIMEOUT,
            RemoteError.AuthenticationFailed or RemoteError.UntrustedHost => STATUS_LOGON_FAILURE,
            _ => STATUS_UNEXPECTED_IO_ERROR,
        },
        OperationCanceledException => STATUS_IO_TIMEOUT,
        UnauthorizedAccessException => STATUS_ACCESS_DENIED,
        IOException => STATUS_UNEXPECTED_IO_ERROR,
        _ => STATUS_UNEXPECTED_IO_ERROR,
    };

    private int Run(Action action)
    {
        try
        {
            action();
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            var inner = ex is AggregateException { InnerException: { } i } ? i : ex;
            if (inner is RemoteException { Error: not (RemoteError.NotFound or RemoteError.AlreadyExists) })
                OperationFailed?.Invoke(this, inner);
            return StatusOf(inner);
        }
    }

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();
    private static void Wait(Task task) => task.GetAwaiter().GetResult();

    private static string ToRemote(string fileName) => RemotePath.Normalize(fileName);

    private FileInfo InfoOf(RemoteItem item, long? length = null, DateTime? modified = null)
    {
        ulong size = item.IsDirectory ? 0 : (ulong)(length ?? item.Length);
        ulong time = ToFileTime(modified ?? item.LastWriteTimeUtc);
        uint attributes = item.IsDirectory ? FileAttributeDirectory : FileAttributeArchive;
        if (volume.IsHidden(item.Name)) attributes |= FileAttributeHidden;
        if (!item.IsDirectory && (item.IsReadOnly || volume.IsReadOnly)) attributes |= FileAttributeReadOnly;
        return new FileInfo
        {
            FileAttributes = attributes,
            FileSize = size,
            AllocationSize = (size + AllocationUnit - 1) / AllocationUnit * AllocationUnit,
            CreationTime = time,
            LastAccessTime = time,
            LastWriteTime = time,
            ChangeTime = time,
        };
    }

    private FileInfo InfoOf(VfsHandle handle) => InfoOf(handle.Item, handle.Length, handle.LastWriteTimeUtc);

    private static ulong ToFileTime(DateTime utc)
    {
        if (utc <= DateTime.FromFileTimeUtc(0)) utc = DateTime.UnixEpoch;
        return (ulong)DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToFileTimeUtc();
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        var info = default(VolumeInfo);
        int status = Run(() =>
        {
            SpaceInfo space;
            try { space = Wait(volume.GetSpaceAsync()); }
            catch (RemoteException) { space = new SpaceInfo(volume.Options.FallbackTotalBytes, 0); }
            info.TotalSize = (ulong)Math.Max(0, space.TotalBytes);
            info.FreeSize = (ulong)Math.Max(0, space.FreeBytes);
            info.SetVolumeLabel(volumeLabel);
        });
        volumeInfo = info;
        return status;
    }

    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        uint attributes = 0;
        int status = Run(() =>
        {
            var item = Wait(volume.GetItemAsync(ToRemote(fileName))) ?? throw RemoteException.NotFound(fileName);
            attributes = InfoOf(item).FileAttributes;
        });
        fileAttributes = attributes;
        if (status == STATUS_SUCCESS && securityDescriptor is not null) securityDescriptor = DefaultSecurity;
        return status;
    }

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes, byte[] securityDescriptor,
        ulong allocationSize, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        VfsHandle? handle = null;
        int status = Run(() =>
        {
            bool directory = (createOptions & FILE_DIRECTORY_FILE) != 0;
            handle = Wait(volume.CreateAsync(ToRemote(fileName), directory));
        });
        fileNode = handle!;
        fileDesc = null!;
        fileInfo = handle is null ? default : InfoOf(handle);
        normalizedName = handle is null ? null! : handle.Path.Replace('/', '\\');
        return status;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object fileNode, out object fileDesc,
        out FileInfo fileInfo, out string normalizedName)
    {
        VfsHandle? handle = null;
        int status = Run(() => handle = Wait(volume.OpenAsync(ToRemote(fileName))));
        fileNode = handle!;
        fileDesc = null!;
        fileInfo = handle is null ? default : InfoOf(handle);
        normalizedName = handle is null ? null! : handle.Path.Replace('/', '\\');
        return status;
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes, ulong allocationSize,
        out FileInfo fileInfo)
    {
        var handle = (VfsHandle)fileNode;
        int status = Run(() => Wait(volume.SetLengthAsync(handle, 0)));
        fileInfo = InfoOf(handle);
        return status;
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        if (fileNode is not VfsHandle handle) return;
        bool delete = (flags & CleanupDelete) != 0;
        Run(() => Wait(volume.CleanupAsync(handle, delete)));
    }

    public override void Close(object fileNode, object fileDesc)
    {
        if (fileNode is VfsHandle handle) volume.Close(handle);
    }

    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        var handle = (VfsHandle)fileNode;
        if (offset >= (ulong)handle.Length)
        {
            bytesTransferred = 0;
            return STATUS_END_OF_FILE;
        }
        int read = 0;
        byte[] array = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            int status = Run(() => read = Wait(volume.ReadAsync(handle, (long)offset, array.AsMemory(0, (int)length))));
            if (status == STATUS_SUCCESS && read > 0) Marshal.Copy(array, 0, buffer, read);
            bytesTransferred = (uint)read;
            if (status == STATUS_SUCCESS && read == 0) return STATUS_END_OF_FILE;
            return status;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile, bool constrainedIo,
        out uint bytesTransferred, out FileInfo fileInfo)
    {
        var handle = (VfsHandle)fileNode;
        int written = 0;
        byte[] array = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            Marshal.Copy(buffer, array, 0, (int)length);
            int status = Run(() => written = Wait(volume.WriteAsync(handle, (long)offset, array.AsMemory(0, (int)length), writeToEndOfFile, constrainedIo)));
            bytesTransferred = (uint)written;
            fileInfo = InfoOf(handle);
            return status;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        if (fileNode is not VfsHandle handle)
        {
            fileInfo = default;
            return STATUS_SUCCESS; // flush of the whole volume
        }
        int status = Run(() => Wait(volume.FlushAsync(handle)));
        fileInfo = InfoOf(handle);
        return status;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = InfoOf((VfsHandle)fileNode);
        return STATUS_SUCCESS;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime, ulong lastAccessTime,
        ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        var handle = (VfsHandle)fileNode;
        if (lastWriteTime != 0 && lastWriteTime != ulong.MaxValue)
            volume.SetLastWriteTime(handle, DateTime.FromFileTimeUtc((long)lastWriteTime));
        fileInfo = InfoOf(handle);
        return STATUS_SUCCESS;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        var handle = (VfsHandle)fileNode;
        int status = STATUS_SUCCESS;
        // Allocation size only matters when it cuts the file.
        if (!setAllocationSize || (ulong)handle.Length > newSize)
            status = Run(() => Wait(volume.SetLengthAsync(handle, (long)newSize)));
        fileInfo = InfoOf(handle);
        return status;
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName) =>
        Run(() => Wait(volume.CheckCanDeleteAsync((VfsHandle)fileNode)));

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists) =>
        Run(() => Wait(volume.RenameAsync(ToRemote(fileName), ToRemote(newFileName), replaceIfExists)));

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = DefaultSecurity;
        return STATUS_SUCCESS;
    }

    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] securityDescriptor) =>
        STATUS_SUCCESS; // permissions are the server's business

    public override int ReadDirectory(object fileNode, object fileDesc, string pattern, string marker, IntPtr buffer, uint length,
        out uint bytesTransferred)
    {
        // List first so that an error reaches Windows (ReadDirectoryEntry cannot return one); the listing is cached.
        var handle = (VfsHandle)fileNode;
        int status = Run(() => Wait(volume.ListAsync(handle.Path)));
        if (status != STATUS_SUCCESS)
        {
            bytesTransferred = 0;
            return status;
        }
        return SeekableReadDirectory(fileNode, fileDesc, pattern, marker, buffer, length, out bytesTransferred);
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker, ref object context,
        out string fileName, out FileInfo fileInfo)
    {
        var handle = (VfsHandle)fileNode;
        if (context is not DirectoryContext enumerator)
        {
            var entries = new List<(string, FileInfo)>();
            bool isRoot = RemotePath.IsRoot(handle.Path);
            IReadOnlyList<RemoteItem> items = [];
            Run(() => items = Wait(volume.ListAsync(handle.Path)));
            var children = items
                .Where(i => i.Name.Length > 0 && i.Name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) < 0)
                .DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(i => (i.Name, InfoOf(i)));
            if (!isRoot)
            {
                var self = InfoOf(handle);
                if (marker is null) entries.Add((".", self));
                if (marker is null || marker == ".") entries.Add(("..", self));
            }
            string? after = marker is "." or ".." ? null : marker;
            entries.AddRange(after is null ? children : children.Where(c => StringComparer.OrdinalIgnoreCase.Compare(c.Item1, after) > 0));
            context = enumerator = new DirectoryContext(entries);
        }
        if (enumerator.Index < enumerator.Entries.Count)
        {
            (fileName, fileInfo) = enumerator.Entries[enumerator.Index++];
            return true;
        }
        fileName = null!;
        fileInfo = default;
        return false;
    }

    /// <summary>Entries of one directory enumeration and the position in them.</summary>
    private sealed class DirectoryContext(List<(string, FileInfo)> entries)
    {
        public List<(string, FileInfo)> Entries { get; } = entries;
        public int Index { get; set; }
    }
}
