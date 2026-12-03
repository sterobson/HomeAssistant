using System;
using System.Collections.Generic;

namespace HomeAssistant.Shared;

/// <summary>
/// The steps of a website-requested update of the house app, as stored by the Functions app and shown in the settings
/// menu. <see cref="Requested"/> and <see cref="Running"/> are written by the Functions app itself (the request, and the
/// running report that matches it); the others are reported by the house app as it goes. The names are the wire format.
/// </summary>
public static class AppUpdateStages
{
    /// <summary>The website asked for the version. Nothing has been heard from the house app yet.</summary>
    public const string Requested = "requested";

    /// <summary>The house app saw the request and is about to start.</summary>
    public const string Received = "received";

    public const string Downloading = "downloading";

    /// <summary>Unpacked; swapping the folders over.</summary>
    public const string Applying = "applying";

    /// <summary>The new files are in place and the add-on is being restarted.</summary>
    public const string Restarting = "restarting";

    /// <summary>The house app reported running exactly the requested version.</summary>
    public const string Running = "running";

    /// <summary>The house app gave up; the detail says why.</summary>
    public const string Failed = "failed";

    private static readonly HashSet<string> AppReported = new(StringComparer.Ordinal)
    {
        Received, Downloading, Applying, Restarting, Failed
    };

    /// <summary>True for the stages the house app may report itself (it never reports "requested" or "running").</summary>
    public static bool IsAppReported(string? stage) => stage != null && AppReported.Contains(stage);
}
