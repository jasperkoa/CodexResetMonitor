using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;

internal static class QuotaResetDetectionTests
{
    private const long Start = 1800000000;

    private static QuotaSample Sample(int percent, int after = 0, int deadline = 7200)
    {
        return new QuotaSample
        {
            AccountKey = "test-user/workspace",
            PlanType = "plus",
            SampledAt = Start + after,
            Windows = new List<QuotaSampleWindow> { new QuotaSampleWindow
            {
                LimitId = "codex", IsSecondary = true, DurationMinutes = 10080,
                ResetsAt = Start + deadline, UsedPercent = percent
            } }
        };
    }

    private static void Check(bool passed, string name)
    {
        if (!passed)
            throw new InvalidOperationException(name);
    }

    private static void Quiet(QuotaSample before, QuotaSample after, string reason)
    {
        Check(QuotaResetDetection.Compare(before, after).Count == 0, reason);
    }

    private static void Main()
    {
        var before = Sample(74);
        var after = Sample(6, 300);
        var change = QuotaResetDetection.Compare(before, after);
        Check(change.Count == 1 && change[0].PreviousUsedPercent == 74 &&
            change[0].CurrentUsedPercent == 6 && change[0].LimitId == "codex", "partial recovery");
        after.Windows[0].ResetsAt = null;
        Check(QuotaResetDetection.Compare(before, after).Count == 1, "next deadline still unavailable");
        Check(QuotaResetDetection.Compare(Sample(1), Sample(0, 300)).Count == 1, "small observable recovery");
        Quiet(Sample(0), Sample(0, 300, 50000), "already full, deadline moved");
        Quiet(before, Sample(75, 300), "ordinary consumption");
        Quiet(Sample(80, 0, 220), Sample(0, 300), "regular expiry between samples");
        Quiet(Sample(80, 0, 380), Sample(0, 300), "deadline grace period");
        Quiet(before, Sample(0, 1200), "monitor slept beyond allowed gap");
        Quiet(before, Sample(0, -1), "clock moved backwards");
        Quiet(null, after, "initial sample");

        var unavailable = Sample(0, 300);
        unavailable.Error = "offline";
        Quiet(before, unavailable, "failed read");
        Quiet(unavailable, Sample(0, 600), "just resumed after failed read");
        var missing = Sample(80);
        missing.Windows[0].ResetsAt = null;
        Quiet(missing, after, "previous deadline unknown");
        var different = Sample(0, 300);
        different.AccountKey = "second workspace";
        Quiet(before, different, "identity changed");
        different.AccountKey = null;
        Quiet(before, different, "identity unavailable");
        different = Sample(0, 300);
        different.PlanType = "pro";
        Quiet(before, different, "plan changed");
        different = Sample(0, 300);
        different.Windows[0].LimitId = "codex_other";
        Quiet(before, different, "bucket changed");
        different = Sample(0, 300);
        different.Windows[0].IsSecondary = false;
        Quiet(before, different, "window role changed");
        different = Sample(0, 300);
        different.Windows[0].DurationMinutes = 300;
        Quiet(before, different, "window length changed");
        different = Sample(0, 300);
        different.Windows[0].UsedPercent = null;
        Quiet(before, different, "missing usage");
        different = Sample(0, 300, 240);
        Quiet(before, different, "stale current deadline");

        var serializer = new DataContractJsonSerializer(typeof(QuotaSample));
        using (var buffer = new MemoryStream())
        {
            serializer.WriteObject(buffer, before);
            buffer.Position = 0;
            var restored = (QuotaSample)serializer.ReadObject(buffer);
            Check(QuotaResetDetection.Compare(restored, after).Count == 1, "persisted baseline");
        }
        Console.WriteLine("Quota detection tests passed.");
    }
}
