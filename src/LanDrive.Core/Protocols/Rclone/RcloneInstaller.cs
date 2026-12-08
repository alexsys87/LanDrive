using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LanDrive.Core.Updates;

namespace LanDrive.Core.Protocols.Rclone;

/// <summary>
/// Downloads rclone from downloads.rclone.org, checks it against the published SHA256SUMS and keeps each version in its
/// own folder (rclone/v1.68.2/rclone.exe) with "current" naming the active one, so an update never touches an rclone
/// that is running for an open connection. Older versions are removed when they are no longer in use.
/// </summary>
public sealed class RcloneInstaller(HttpClient http, string installDirectory, string baseUrl = "https://downloads.rclone.org/")
{
    private const string CurrentFile = "current";

    public string InstallDirectory { get; } = installDirectory;

    /// <summary>Platform part of the archive name: windows-amd64, windows-arm64, linux-amd64, …</summary>
    public static string Platform
    {
        get
        {
            string os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            string arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "386",
                _ => "amd64",
            };
            return $"{os}-{arch}";
        }
    }

    /// <summary>The downloaded rclone in use, or null.</summary>
    public string? CurrentExe
    {
        get
        {
            try
            {
                string pointer = Path.Combine(InstallDirectory, CurrentFile);
                if (!File.Exists(pointer)) return null;
                string exe = Path.Combine(InstallDirectory, File.ReadAllText(pointer).Trim(), RcloneTool.ExeName);
                return File.Exists(exe) ? exe : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>Latest stable version according to downloads.rclone.org/version.txt.</summary>
    public async Task<Version> GetLatestVersionAsync(CancellationToken ct)
    {
        string text = await http.GetStringAsync(new Uri(new Uri(baseUrl), "version.txt"), ct).ConfigureAwait(false);
        return RcloneTool.ParseVersion(text) ?? throw new InvalidDataException("Unexpected version.txt: " + text.Trim());
    }

    /// <summary>Downloads, verifies and activates <paramref name="version"/>; returns the path of its executable.</summary>
    public async Task<string> InstallAsync(Version version, IProgress<double>? progress, CancellationToken ct)
    {
        string tag = $"v{version.Major}.{version.Minor}.{version.Build}";
        string archive = $"rclone-{tag}-{Platform}.zip";
        var folderUri = new Uri(new Uri(baseUrl), tag + "/");

        string sums = await http.GetStringAsync(new Uri(folderUri, "SHA256SUMS"), ct).ConfigureAwait(false);
        string expected = GitHubUpdater.FindChecksum(sums, archive)
            ?? throw new InvalidDataException($"SHA256SUMS of rclone {tag} has no entry for {archive}.");

        Directory.CreateDirectory(InstallDirectory);
        string zipPath = Path.Combine(InstallDirectory, archive + ".part");
        try
        {
            using (var response = await http.GetAsync(new Uri(folderUri, archive), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = File.Create(zipPath);
                var buffer = new byte[128 * 1024];
                long done = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    if (total > 0) progress?.Report((double)done / total);
                }
            }

            string actual;
            await using (var stream = File.OpenRead(zipPath))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The rclone archive is damaged: SHA-256 {actual} instead of {expected}.");

            string folder = Path.Combine(InstallDirectory, tag);
            string exe = Path.Combine(folder, RcloneTool.ExeName);
            Directory.CreateDirectory(folder);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.Name, RcloneTool.ExeName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"{archive} has no {RcloneTool.ExeName}.");
                string partial = exe + ".part";
                entry.ExtractToFile(partial, overwrite: true);
                File.Move(partial, exe, overwrite: true);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(InstallDirectory, CurrentFile), tag, ct).ConfigureAwait(false);
            RemoveOldVersions();
            return exe;
        }
        finally
        {
            try { File.Delete(zipPath); } catch (IOException) { }
        }
    }

    /// <summary>Deletes version folders other than the current one; folders whose rclone still runs are kept.</summary>
    public void RemoveOldVersions()
    {
        string? current = CurrentExe is { } exe ? Path.GetFileName(Path.GetDirectoryName(exe)) : null;
        if (!Directory.Exists(InstallDirectory)) return;
        foreach (var dir in Directory.EnumerateDirectories(InstallDirectory, "v*"))
        {
            if (Path.GetFileName(dir) == current) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // in use: next time
        }
    }
}
