using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace LanDrive.Core.Protocols.Rclone;

/// <summary>Running rclone commands: version, list of remotes, the interactive configuration.</summary>
public static partial class RcloneTool
{
    /// <summary>Executable name of rclone on this OS.</summary>
    public static string ExeName => OperatingSystem.IsWindows() ? "rclone.exe" : "rclone";

    /// <summary>
    /// The rclone to use: the configured path, else the copy LanDrive downloaded, else rclone found on PATH.
    /// Returns null if there is none.
    /// </summary>
    public static string? Find(string? configuredPath, string? managedExe)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath)) return File.Exists(configuredPath) ? configuredPath : null;
        if (managedExe is not null && File.Exists(managedExe)) return managedExe;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), ExeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>Common arguments: the configuration file (null — rclone's default one).</summary>
    public static IEnumerable<string> ConfigArgs(string? configFile) =>
        string.IsNullOrWhiteSpace(configFile) ? [] : ["--config", configFile];

    /// <summary>Runs rclone and returns its exit code, standard output and error output.</summary>
    public static async Task<(int Exit, string Output, string Error)> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (environment is not null) foreach (var (k, v) in environment) psi.Environment[k] = v;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("rclone did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    /// <summary>Version of an rclone executable ("rclone v1.68.2" → 1.68.2), or null if it does not run.</summary>
    public static async Task<Version?> GetVersionAsync(string exe, CancellationToken ct)
    {
        try
        {
            var (exit, output, _) = await RunAsync(exe, ["version"], ct).ConfigureAwait(false);
            return exit == 0 ? ParseVersion(output) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Parses "rclone v1.68.2" (also "-DEV" and similar suffixes).</summary>
    public static Version? ParseVersion(string text)
    {
        var m = VersionRegex().Match(text);
        var c = System.Globalization.CultureInfo.InvariantCulture;
        return m.Success ? new Version(int.Parse(m.Groups[1].Value, c), int.Parse(m.Groups[2].Value, c), int.Parse(m.Groups[3].Value, c)) : null;
    }

    [GeneratedRegex(@"rclone v(\d+)\.(\d+)\.(\d+)")]
    private static partial Regex VersionRegex();

    /// <summary>Remotes of the configuration ("gdrive", "s3", …, without the colon).</summary>
    public static async Task<IReadOnlyList<string>> ListRemotesAsync(string exe, string? configFile, CancellationToken ct)
    {
        var (exit, output, error) = await RunAsync(exe, ["listremotes", .. ConfigArgs(configFile)], ct).ConfigureAwait(false);
        if (exit != 0) throw new InvalidOperationException(error.Trim());
        return ParseRemotes(output);
    }

    internal static List<string> ParseRemotes(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.EndsWith(':')).Select(l => l[..^1]).Where(l => l.Length > 0).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>"gdrive" + "Backup" → "gdrive:Backup"; a remote given with its colon or an on-the-fly ":local:" is kept.</summary>
    public static string RemoteSpec(string remote, string? path)
    {
        remote = remote.Trim();
        if (!remote.Contains(':', StringComparison.Ordinal)) remote += ":";
        // A leading '/' is kept: for local, sftp and similar remotes it means an absolute path.
        string p = (path ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        if (p.Length == 0) return remote;
        return remote.EndsWith(':') ? remote + p : remote.TrimEnd('/') + "/" + p;
    }
}

/// <summary>Which rclone and which configuration file connections use (from the program settings).</summary>
public sealed record RcloneSettings(string? Executable, string? ConfigFile);
