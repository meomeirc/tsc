using SharpCompress.Archives.SevenZip;

namespace TSC;

/// <summary>
/// Finds FFmpeg and, when present, installs ffmpeg.exe and ffprobe.exe from the optional
/// tools/ffmpeg.7z archive so video conversion and frame-rate probing share one build.
/// </summary>
internal static class FfmpegExecutableResolver
{
    private const long MinimumExecutableBytes = 5L * 1024 * 1024;
    private const long MaximumExecutableBytes = 512L * 1024 * 1024;
    private static readonly object ArchiveLock = new();
    private static readonly HashSet<string> AttemptedArchives = new(StringComparer.OrdinalIgnoreCase);

    public static string? FindExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured))
                return Path.GetFullPath(configured);

            if (Directory.Exists(configured))
            {
                var candidate = Path.Combine(configured, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        foreach (var candidate in new[]
        {
            Path.Combine(UserDataPaths.GameRootDirectory, "ffmpeg.exe"),
            Path.Combine(UserDataPaths.GameRootDirectory, "tools", "ffmpeg.exe"),
            Path.Combine(UserDataPaths.GameRootDirectory, "Tools", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe")
        })
        {
            if (File.Exists(candidate))
            {
                TryExtractCompanionProbeArchive(candidate);
                return candidate;
            }
        }

        // The bundled Essentials archive is optional. When it is included, extract
        // ffmpeg.exe and ffprobe.exe beside the archive instead of requiring a separate install.
        var appArchive = TryExtractAppLocalArchive();
        if (appArchive is not null)
            return appArchive;

#if !TSC_PUBLISH
        // Developer builds may run from bin/Debug/... while tools/ sits at the
        // project root. Published builds resolve user tools through GameRootDirectory.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            foreach (var candidate in new[]
            {
                Path.Combine(directory.FullName, "tools", "ffmpeg.exe"),
                Path.Combine(directory.FullName, "Tools", "ffmpeg.exe")
            })
            {
                if (File.Exists(candidate))
                {
                    TryExtractCompanionProbeArchive(candidate);
                    return candidate;
                }
            }

            foreach (var archivePath in new[]
            {
                Path.Combine(directory.FullName, "tools", "ffmpeg.7z"),
                Path.Combine(directory.FullName, "Tools", "ffmpeg.7z")
            })
            {
                if (!File.Exists(archivePath))
                    continue;

                var extracted = TryExtractArchive(archivePath);
                if (extracted is not null)
                    return extracted;
            }
        }
#endif

        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void TryExtractCompanionProbeArchive(string ffmpegPath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(ffmpegPath));
            if (string.IsNullOrWhiteSpace(directory) ||
                File.Exists(Path.Combine(directory, "ffprobe.exe")))
                return;

            var archivePath = Path.Combine(directory, "ffmpeg.7z");
            if (File.Exists(archivePath))
                _ = TryExtractArchive(archivePath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Program.LogRuntime($"FFPROBE_COMPANION_ARCHIVE_CHECK_FAILED ffmpeg={ffmpegPath} error={ex.GetType().Name}");
        }
    }

    private static string? TryExtractAppLocalArchive()
    {
        foreach (var archivePath in new[]
        {
            Path.Combine(UserDataPaths.GameRootDirectory, "tools", "ffmpeg.7z"),
            Path.Combine(UserDataPaths.GameRootDirectory, "Tools", "ffmpeg.7z")
        })
        {
            if (!File.Exists(archivePath))
                continue;

            var extracted = TryExtractArchive(archivePath);
            if (extracted is not null)
                return extracted;
        }

        return null;
    }

    private static string? TryExtractArchive(string archivePath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        lock (ArchiveLock)
        {
            var fullArchivePath = Path.GetFullPath(archivePath);
            var archiveDirectory = Path.GetDirectoryName(fullArchivePath);
            if (string.IsNullOrEmpty(archiveDirectory))
                return null;

            var destinationPath = Path.Combine(archiveDirectory, "ffmpeg.exe");
            var probeDestinationPath = Path.Combine(archiveDirectory, "ffprobe.exe");
            if (File.Exists(destinationPath) && File.Exists(probeDestinationPath))
                return destinationPath;

            // Avoid repeatedly parsing a broken archive if several game features
            // attempt to use FFmpeg during the same session.
            if (!AttemptedArchives.Add(fullArchivePath))
                return File.Exists(destinationPath) ? destinationPath : null;

            var temporaryPath = Path.Combine(archiveDirectory, $"ffmpeg-{Guid.NewGuid():N}.tmp");
            var temporaryProbePath = Path.Combine(archiveDirectory, $"ffprobe-{Guid.NewGuid():N}.tmp");
            try
            {
                using var archive = SevenZipArchive.OpenArchive(fullArchivePath);

                var ffmpegEntry = archive.Entries.FirstOrDefault(candidate =>
                {
                    var key = candidate.Key;
                    return !candidate.IsDirectory &&
                           !string.IsNullOrWhiteSpace(key) &&
                           string.Equals(Path.GetFileName(key.Replace('\\', '/')), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase);
                });
                var ffprobeEntry = archive.Entries.FirstOrDefault(candidate =>
                {
                    var key = candidate.Key;
                    return !candidate.IsDirectory &&
                           !string.IsNullOrWhiteSpace(key) &&
                           string.Equals(Path.GetFileName(key.Replace('\\', '/')), "ffprobe.exe", StringComparison.OrdinalIgnoreCase);
                });

                if (!File.Exists(destinationPath))
                {
                    if (ffmpegEntry is null)
                        throw new InvalidDataException("The archive does not contain ffmpeg.exe.");
                    if (ffmpegEntry.Size < MinimumExecutableBytes || ffmpegEntry.Size > MaximumExecutableBytes)
                        throw new InvalidDataException($"The archived ffmpeg.exe has an unexpected size ({ffmpegEntry.Size} bytes).");

                    using var input = ffmpegEntry.OpenEntryStream();
                    using var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan);
                    input.CopyTo(output, 128 * 1024);
                    output.Flush();
                    var extractedLength = new FileInfo(temporaryPath).Length;
                    if (extractedLength < MinimumExecutableBytes || extractedLength > MaximumExecutableBytes)
                        throw new InvalidDataException($"The extracted ffmpeg.exe has an unexpected size ({extractedLength} bytes).");
                }

                if (!File.Exists(probeDestinationPath))
                {
                    if (ffprobeEntry is null)
                    {
                        Program.LogRuntime($"FFPROBE_BUNDLED_ARCHIVE_ENTRY_MISSING archive={fullArchivePath}");
                    }
                    else
                    {
                        const long minimumProbeBytes = 1L * 1024 * 1024;
                        if (ffprobeEntry.Size < minimumProbeBytes || ffprobeEntry.Size > MaximumExecutableBytes)
                            throw new InvalidDataException($"The archived ffprobe.exe has an unexpected size ({ffprobeEntry.Size} bytes).");

                        using var input = ffprobeEntry.OpenEntryStream();
                        using var output = new FileStream(temporaryProbePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan);
                        input.CopyTo(output, 128 * 1024);
                        output.Flush();
                        var extractedProbeLength = new FileInfo(temporaryProbePath).Length;
                        if (extractedProbeLength < minimumProbeBytes || extractedProbeLength > MaximumExecutableBytes)
                            throw new InvalidDataException($"The extracted ffprobe.exe has an unexpected size ({extractedProbeLength} bytes).");
                    }
                }

                if (File.Exists(temporaryPath))
                    File.Move(temporaryPath, destinationPath, overwrite: true);
                if (File.Exists(temporaryProbePath))
                    File.Move(temporaryProbePath, probeDestinationPath, overwrite: true);

                Program.LogRuntime($"FFMPEG_BUNDLED_ARCHIVE_EXTRACTED archive={fullArchivePath} ffmpeg={destinationPath} ffprobe={(File.Exists(probeDestinationPath) ? probeDestinationPath : "unavailable")}");
                return File.Exists(destinationPath) ? destinationPath : null;
            }
            catch (Exception ex)
            {
                Program.LogRuntime($"FFMPEG_BUNDLED_ARCHIVE_EXTRACT_FAILED archive={fullArchivePath} error={ex}");
                return File.Exists(destinationPath) ? destinationPath : null;
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                    if (File.Exists(temporaryProbePath))
                        File.Delete(temporaryProbePath);
                }
                catch
                {
                    // Best-effort cleanup; keep the original extraction result.
                }
            }
        }
    }
}
