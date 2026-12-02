using System;
using System.Text.RegularExpressions;

internal static class ResetForecastTimeTests
{
    private static readonly DateTimeOffset DecemberPost =
        new DateTimeOffset(2026, 12, 2, 4, 44, 12, TimeSpan.Zero);

    private static string Describe(string text, DateTimeOffset posted, DateTimeOffset? expectedBy = null)
    {
        return ResetForecastTime.Describe(new ResetAnnouncement
        {
            Text = text,
            PostedAt = posted,
            ExpectedBy = expectedBy
        });
    }

    private static void Check(bool passed, string reason, string actual)
    {
        if (!passed)
            throw new InvalidOperationException(reason + Environment.NewLine + actual);
    }

    private static void BothZones(string message, string singapore, string pacific)
    {
        int sg = message.IndexOf(singapore, StringComparison.Ordinal);
        int pt = message.IndexOf(pacific, StringComparison.Ordinal);
        Check(sg >= 0 && pt > sg, "Expected " + singapore + " followed by " + pacific, message);
    }

    public static void Main()
    {
        string posted = ResetForecastTime.Posted(DecemberPost);
        BothZones(posted, "2026-12-02 12:44 SGT", "2026-12-01 20:44 PST");

        // The post was published on Dec 1 in California, despite its Dec 2 UTC timestamp.
        string eod = Describe("Took a while longer to propagate, but all done. Tomorrow, we reset again. " +
            "Will just say that it will by by EOD and not a specific time to give a little more flexibility.",
            DecemberPost, new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        BothZones(eod, "2026-12-03 16:00 SGT", "2026-12-02 当日结束 PST");
        Check(eod.Contains("前") || eod.Contains("最晚"), "EOD is an upper bound", eod);

        string winter = Describe("Tomorrow we will reset usage limits around 4pm PT.", DecemberPost);
        BothZones(winter, "2026-12-03 08:00 SGT", "2026-12-02 16:00 PST");
        Check(winter.Contains("约"), "Preserve the approximate time from the post", winter);

        string[] calendarAnnouncements =
        {
            "Global reset on Dec 3, 2026 at 4pm PT.",
            "Global reset on 2026-12-03 at 4pm PT."
        };
        foreach (string announcement in calendarAnnouncements)
            BothZones(Describe(announcement, DecemberPost), "2026-12-04 08:00 SGT", "2026-12-03 16:00 PST");

        string mixed = Describe("We finished the last reset at 4pm PT. Tomorrow, we reset again.", DecemberPost);
        Check(!string.IsNullOrWhiteSpace(mixed) && !mixed.Contains("2026-12-02 16:00 PST") &&
            !mixed.Contains("2026-12-03 08:00 SGT"),
            "Do not transfer the previous reset's clock time to tomorrow", mixed);

        var julyPost = new DateTimeOffset(2026, 7, 2, 4, 44, 12, TimeSpan.Zero);
        string summer = Describe("Tomorrow we will reset usage limits at 4pm PT.", julyPost);
        BothZones(summer, "2026-07-03 07:00 SGT", "2026-07-02 16:00 PDT");
        string explicitStandard = Describe("Tomorrow we will reset usage limits at 4pm PST.", julyPost);
        BothZones(explicitStandard, "2026-07-03 08:00 SGT", "2026-07-02 16:00 PST");

        string unknown = Describe("Another reset coming soon.", DecemberPost);
        Check(!string.IsNullOrWhiteSpace(unknown) && !Regex.IsMatch(unknown, @"\b\d{1,2}:\d{2}\b"),
            "An unspecified time must not acquire a clock time", unknown);

        var estimate = new DateTimeOffset(2026, 12, 3, 5, 30, 0, TimeSpan.Zero);
        string sourceEstimate = Describe("Another reset coming soon.", DecemberPost, estimate);
        BothZones(sourceEstimate, "2026-12-03 13:30 SGT", "2026-12-02 21:30 PST");
        Check(sourceEstimate.Contains("来源估计"), "Identify the source's inferred time", sourceEstimate);

        Console.WriteLine("Post date, EOD deadline, seasonal UTC offsets, and forecast precision passed.");
    }
}
