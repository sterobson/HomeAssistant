namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>
/// A trim in force, kept in <c>export-limit.json</c> from before the first write until the inverter is seen back at its full
/// limit, so that a restart can always put it back.
/// </summary>
public class ExportTrimRecord
{
    public string EntityId { get; set; } = string.Empty;

    /// <summary>The limit as it was before the trim: what is put back, and the most the app ever writes.</summary>
    public int FullW { get; set; }

    public int TrimmedW { get; set; }

    public int SentW { get; set; }
    public DateTimeOffset SentAt { get; set; }

    /// <summary>How many times <see cref="SentW"/> has been sent.</summary>
    public int Attempts { get; set; }

    /// <summary>Since when the full limit has been wanted and not seen, for the warning.</summary>
    public DateTimeOffset? RestoreWantedSince { get; set; }
}

public enum ExportTrimKind
{
    Nothing,

    /// <summary>Write the trimmed limit.</summary>
    Trim,

    /// <summary>Write the full limit back.</summary>
    Restore,

    /// <summary>The full limit is back and has held: forget the trim.</summary>
    Clear,

    /// <summary>The limit reads something the app did not write: someone else set it, so it is theirs now.</summary>
    Adopt,

    /// <summary>A trim is wanted but the entity would not accept the full limit back, so nothing is written.</summary>
    Blocked,
}

public record ExportTrimStep(ExportTrimKind Kind, int Watts = 0);

/// <summary>What to do with the export limit, from what is wanted and what is read. Pure, so every case can be tested.</summary>
public static class ExportTrim
{
    /// <summary>
    /// How long after a write before the reading is believed. The solax_modbus number shows the written value at once, whatever the
    /// inverter did; the next poll (every 15 s) shows what the inverter has.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(45);

    /// <summary>After three tries of one value, the next waits this long.</summary>
    public static readonly TimeSpan SlowRetry = TimeSpan.FromMinutes(5);

    /// <summary>How near the trimmed value a reading counts as ours (the entity's step is 100 W, so an inverter may round).</summary>
    private const double TrimmedTolerance = 100;

    public static bool IsAtTrim(ExportTrimRecord record, double valueW) =>
        Math.Abs(valueW - record.TrimmedW) <= TrimmedTolerance && Math.Abs(valueW - record.FullW) >= 1;

    public static ExportTrimStep Decide(bool wantTrim, double? valueW, double? maxW, ExportTrimRecord? record, DateTimeOffset now)
    {
        // A reading of 0 is the inverter not answering (or export switched off): never something to trim from or adopt.
        double? value = valueW > 0 ? valueW : null;

        if (record == null)
        {
            if (!wantTrim || value is not { } full || full <= PowerDownRules.PowerDownExportTrimW * 2)
            {
                return new ExportTrimStep(ExportTrimKind.Nothing);
            }

            int fullW = (int)Math.Round(full);
            return maxW is { } max && max >= fullW
                ? new ExportTrimStep(ExportTrimKind.Trim, PowerDownRules.TrimmedLimitW(fullW))
                : new ExportTrimStep(ExportTrimKind.Blocked);
        }

        if (value is not { } reading)
        {
            return new ExportTrimStep(ExportTrimKind.Nothing);
        }

        TimeSpan since = now - record.SentAt;
        bool settled = since >= Settle;
        bool due = since >= (record.Attempts < 3 ? Settle : SlowRetry);

        if (Math.Abs(reading - record.FullW) < 1)
        {
            if (!wantTrim)
            {
                return new ExportTrimStep(settled ? ExportTrimKind.Clear : ExportTrimKind.Nothing);
            }

            if (maxW is not { } max || max < record.FullW)
            {
                return new ExportTrimStep(settled ? ExportTrimKind.Clear : ExportTrimKind.Nothing);
            }

            bool trimWasSent = record.SentW == record.TrimmedW;
            return (trimWasSent ? due : settled)
                ? new ExportTrimStep(ExportTrimKind.Trim, record.TrimmedW)
                : new ExportTrimStep(ExportTrimKind.Nothing);
        }

        if (IsAtTrim(record, reading))
        {
            if (wantTrim)
            {
                return new ExportTrimStep(ExportTrimKind.Nothing);
            }

            // The first restore goes at once; the same value again only when due.
            return record.SentW != record.FullW || due
                ? new ExportTrimStep(ExportTrimKind.Restore, record.FullW)
                : new ExportTrimStep(ExportTrimKind.Nothing);
        }

        return new ExportTrimStep(settled ? ExportTrimKind.Adopt : ExportTrimKind.Nothing);
    }
}
