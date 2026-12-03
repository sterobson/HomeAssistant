using System.IO;

namespace HomeAssistant.Services;

/// <summary>What the folder the app runs from looked like when it was read: the build's version stamp and its main assembly.</summary>
internal sealed record InstallFingerprint(string? VersionText, long? AssemblyLength, DateTime? AssemblyWrittenUtc);

/// <summary>
/// Notices that the files a running app was started from have been replaced under it.
///
/// A deploy that copies a new build over the add-on's folder without stopping the add-on rewrites <c>HomeAssistant.dll</c>
/// while the process has it mapped into memory. The process then reads the new file's bytes where it expected the old
/// ones, and fails the next time it needs something it has not used yet: compiling a method that has never run, naming a
/// type, formatting a stack trace. Seen on 2026-12-03 as <c>BadImageFormatException: Index not found</c> within a minute
/// or two of each such copy, including inside the logger itself, so the process cannot even say what is wrong. A website
/// update's signal handler is exactly such a method, so the update silently did nothing. Nothing the process does can be
/// trusted after that except being restarted, so all it can usefully do is say so, which is what this is for.
/// </summary>
internal static class InstalledFiles
{
    public const string AssemblyFileName = "HomeAssistant.dll";
    public const string VersionFileName = "version.txt";

    /// <summary>What is reported when the files changed but the version now on disk cannot be read.</summary>
    public const string UnknownDiskVersion = "unknown";

    /// <summary>Reads the fingerprint of a folder. Never throws: whatever cannot be read is null.</summary>
    public static InstallFingerprint Read(string folder)
    {
        string? versionText = null;
        try
        {
            string versionPath = Path.Combine(folder, VersionFileName);
            if (File.Exists(versionPath))
            {
                versionText = File.ReadAllText(versionPath).Trim();
            }
        }
        catch
        {
            // Mid-copy files can be locked; that shows as a change below, not as an error.
        }

        long? length = null;
        DateTime? written = null;
        try
        {
            FileInfo assembly = new(Path.Combine(folder, AssemblyFileName));
            if (assembly.Exists)
            {
                length = assembly.Length;
                written = assembly.LastWriteTimeUtc;
            }
        }
        catch
        {
            // As above.
        }

        return new InstallFingerprint(versionText, length, written);
    }

    /// <summary>
    /// Null while the files are as they were. Otherwise the version stamp now on disk, or <see cref="UnknownDiskVersion"/>
    /// when it cannot be read (a copy in progress, or a build with no version file).
    /// </summary>
    public static string? ReplacedWith(InstallFingerprint atStart, InstallFingerprint now)
    {
        if (atStart == now)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(now.VersionText) ? UnknownDiskVersion : now.VersionText;
    }
}
