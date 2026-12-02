using System.IO;
using System.Text.Json;

namespace HomeAssistant.Services;

/// <summary>Remembers which version an update last swapped in, so a build that never reports it cannot loop.</summary>
internal interface IUpdateAttemptLog
{
    /// <summary>True if this version was swapped in within the last hour, so applying it again would be a loop.</summary>
    bool WasRecentlyApplied(string version, out DateTimeOffset appliedAt);

    /// <summary>Records that this version has just been swapped in.</summary>
    void RecordApplied(string version);
}

/// <summary>
/// Now that an applied update restarts the add-on, a build whose <c>version.txt</c> is not the version that was asked
/// for would be downloaded, swapped in and restarted again and again, because each start still sees a different
/// version from the desired one. Before the restart existed that mistake stopped at one swap. This leaves a note in
/// the add-on's <c>/data</c> folder (which survives the restart) saying what was last applied and when, and the update
/// is refused for an hour if the same version is wanted again.
/// </summary>
internal sealed class UpdateAttemptLog(string folder, TimeProvider timeProvider, ILogger<UpdateAttemptLog> logger) : IUpdateAttemptLog
{
    internal static readonly TimeSpan RefuseFor = TimeSpan.FromHours(1);

    private string FilePath => Path.Combine(folder, "last-update-applied.json");

    private sealed record Entry(string Version, DateTimeOffset AppliedAt);

    public bool WasRecentlyApplied(string version, out DateTimeOffset appliedAt)
    {
        appliedAt = default;
        try
        {
            if (!File.Exists(FilePath))
                return false;

            Entry? entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(FilePath));
            if (entry == null || entry.Version != version)
                return false;

            appliedAt = entry.AppliedAt;
            return timeProvider.GetUtcNow() - entry.AppliedAt < RefuseFor;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the last-update note, so not holding the update back");
            return false;
        }
    }

    public void RecordApplied(string version)
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Entry(version, timeProvider.GetUtcNow())));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save the last-update note; a build with the wrong version.txt would not be stopped from looping");
        }
    }
}
