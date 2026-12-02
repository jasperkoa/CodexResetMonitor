using System;
using System.Collections.Generic;

internal static class QuotaFullDetectionTests
{
    private static QuotaSampleWindow Window(int? used, bool weekly = false, string bucket = "codex")
    {
        return new QuotaSampleWindow
        {
            LimitId = bucket, UsedPercent = used, IsSecondary = weekly, DurationMinutes = weekly ? 10080 : 300
        };
    }

    private static QuotaSample Sample(long at, params QuotaSampleWindow[] windows)
    {
        return new QuotaSample
        {
            AccountKey = "user-workspace", PlanType = "pro", SampledAt = at,
            Windows = new List<QuotaSampleWindow>(windows)
        };
    }

    private static void Check(bool expected, QuotaSample before, QuotaSample after, string description)
    {
        if (QuotaFullDetection.ShouldSend(before, after) != expected)
            throw new InvalidOperationException(description);
    }

    private static void ExpectSkipped(QuotaSample previous, QuotaSample detected, QuotaSample fresh)
    {
        try { QuotaCountdownCli.CheckBeforeSend(previous, detected, fresh); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Preflight should have skipped the model request.");
    }

    public static void Main()
    {
        var before = Sample(1000, Window(40), Window(20, true));
        var full = Sample(1300, Window(0), Window(20, true));
        Check(false, null, full, "first sample");
        Check(true, before, full, "short window full, weekly quota still available");
        Check(false, full, Sample(1600, Window(0), Window(20, true)), "already full, repeated sample");
        Check(true, before, Sample(1300, Window(0), Window(0, true)), "two windows full, one send");
        Check(true, before, Sample(1300, Window(40), Window(0, true)), "weekly full while short quota is available");
        Check(false, before, Sample(1300, Window(0), Window(100, true)), "weekly exhausted blocks short");
        Check(false, before, Sample(1300, Window(100), Window(0, true)), "short exhausted blocks weekly");
        Check(false, before, Sample(1300, Window(0), Window(null, true)), "weekly availability unknown");
        Check(false, before, Sample(1300, Window(12), Window(20, true)), "partial recovery");
        Check(true, Sample(1000, Window(100)), Sample(1300, Window(0)), "single window restored from exhaustion");

        QuotaCountdownCli.CheckBeforeSend(before, full, Sample(1301, Window(0), Window(19, true)));
        ExpectSkipped(before, full, Sample(1301, Window(1), Window(0, true)));
        var switched = Sample(1301, Window(0), Window(20, true));
        switched.AccountKey = "switched";
        ExpectSkipped(before, full, switched);

        before.Windows[0].ResetsAt = 1100;
        Check(true, before, full, "regular scheduled reset");
        before.Windows[0].ResetsAt = 2200;
        Check(true, before, full, "unscheduled early reset");
        Check(false, Sample(1300, Window(10)), full, "out-of-order or duplicate sample");

        Check(false, Sample(1000, Window(68, false, "other")), Sample(1300, Window(0, false, "other")),
            "other bucket recovered");
        Check(true, before, Sample(1300, Window(0), Window(100, false, "other")),
            "exhausted unrelated bucket");
        Check(false, Sample(1000, Window(40, true)), Sample(1300, Window(0)), "window role changed");
        var changedWindow = Window(0);
        changedWindow.DurationMinutes = 1440;
        Check(false, before, Sample(1300, changedWindow), "window duration changed");
        full.AccountKey = "other-user-or-workspace";
        Check(false, before, full, "user or workspace changed");
        full.AccountKey = before.AccountKey;
        full.PlanType = "plus";
        Check(false, before, full, "plan changed");
        full.PlanType = before.PlanType;
        before.Error = "provider unavailable";
        Check(false, before, full, "failed previous sample");

        Console.WriteLine("Full quota transitions, repeated samples, and multi-window availability passed.");
    }
}
