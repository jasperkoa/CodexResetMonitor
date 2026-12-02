using System;
using System.IO;
using System.Runtime.Serialization;
using System.Threading;

internal static class ResetAnnouncementsTests
{
    // Selected fields of the public API response for Tibo's Dec 2 post.
    private const string Fixture = "{\"data\":{\"scheduled_reset\":{\"id\":\"2127987172976529572\"," +
        "\"status\":\"scheduled\",\"reset_type\":\"regular\",\"announced_at\":\"2026-12-02T04:44:12Z\"," +
        "\"scheduled_for\":\"2026-12-03T08:00:00Z\"," +
        "\"text\":\"Took a while longer to propagate, but all done. Tomorrow, we reset again. Will just say that it will by by EOD and not a specific time to give a little more flexibility.\"," +
        "\"source\":{\"type\":\"x_post\",\"author\":\"thsottiaux\",\"url\":\"https://x.com/thsottiaux/status/2127987172976529572\"}}}," +
        "\"meta\":{\"generated_at\":\"2026-12-02T20:18:26Z\"}}";

    public static int Main(string[] args)
    {
        var checkAt = new DateTimeOffset(2026, 12, 2, 20, 20, 0, TimeSpan.Zero);
        var result = ResetAnnouncements.Parse(Fixture, checkAt);
        Check(result.Announcements.Count == 1 && result.Announcements[0].PostedAt.Hour == 4 &&
            result.Announcements[0].ExpectedBy.Value.Hour == 8, "mixed completion and next reset");
        string[] positive = { "Global reset tomorrow around 4pm PST.", "We'll reset usage limits today.",
            "We have reset usage limits. And another one will come later in the day.",
            "Banked reset is online. Tomorrow, we reset again.", "Usage limits will be fully reset again in the next hour.",
            "Reset tomorrow.", "We're resetting usage limits tonight.", "Another reset coming soon.", "Limits reset tomorrow.",
            "Global reset at 4pm PST.", "Global reset on December 3, 2026.", "Global reset on 2026-12-03." };
        foreach (string item in positive) Check(ResetAnnouncements.IsUpcoming(item), item);
        string[] negative = { "The global reset was completed today.", "I have reset your quota.",
            "Maybe we'll reset tomorrow.", "Global reset tomorrow?", "I said yesterday that we will reset tomorrow.",
            "Yesterday’s post: “Global reset tomorrow.”", "Here's the old post: 'Global reset tomorrow.'",
            "RT @someone: Global reset tomorrow.", "We won't reset tomorrow.", "Global reset tomorrow. Cancelled.",
            "We will issue a banked reset.", "Banked reset is online.", "Is it time for a reset?", "See you tomorrow." };
        foreach (string item in negative) Check(!ResetAnnouncements.IsUpcoming(item), item);
        Check(ResetAnnouncements.Parse(Fixture.Replace("\"regular\"", "\"banked\""), checkAt).Announcements.Count == 0, "banked slot");
        Check(ResetAnnouncements.Parse(Fixture.Replace("\"author\":\"thsottiaux\"", "\"author\":\"someone\""), checkAt).Announcements.Count == 0, "other author");
        Check(ResetAnnouncements.Parse(Fixture.Replace("\"scheduled_for\":\"2026-12-03T08:00:00Z\"", "\"scheduled_for\":null"), checkAt)
            .Announcements[0].ExpectedBy == null, "unspecified schedule time");
        string empty = "{\"data\":{\"scheduled_reset\":null,\"active_watch\":{\"text\":\"Global reset tomorrow.\"}},\"meta\":{\"generated_at\":\"2026-12-02T20:18:26Z\"}}";
        Check(ResetAnnouncements.Parse(empty, checkAt).Announcements.Count == 0, "forecast alone");
        try { ResetAnnouncements.Parse(Fixture, checkAt.AddHours(1)); throw new Exception("accepted stale feed"); }
        catch (InvalidDataException) { }
        try { ResetAnnouncements.Parse(Fixture.Replace("https://x.com", "https://elsewhere.invalid"), checkAt); throw new Exception("accepted other host"); }
        catch (InvalidDataException) { }
        try { ResetAnnouncements.Parse(empty.Replace("scheduled_reset", "removed_field"), checkAt); throw new Exception("accepted changed schema"); }
        catch (SerializationException) { }
        Console.WriteLine("Announcement classification, original post, timestamps and source freshness passed.");
        CheckRouting(empty);
        if (args.Length == 0) return 0;
        bool exerciseFallback = args[0] == "--live-fallback";
        var live = exerciseFallback
            ? ResetAnnouncements.Fetch(CancellationToken.None, true, SimulateSshFailure, ResetAnnouncements.ReadDirect)
            : ResetAnnouncements.Fetch(CancellationToken.None, ResetAnnouncements.GetConfiguredSshHost());
        Console.WriteLine(live.Source + " | " + (live.Error ?? "OK") + " | " + live.SourceUpdatedAt);
        foreach (var announcement in live.Announcements) Console.WriteLine(announcement.Url);
        return live.Error == null ? 0 : 1;
    }

    private static string SimulateSshFailure(CancellationToken cancellation)
    {
        throw new IOException("simulated SSH failure");
    }

    private static void CheckRouting(string emptyFeed)
    {
        Check(ResetAnnouncements.ParseSshHost("example-1.host_test") == "example-1.host_test", "SSH host alias");
        foreach (string invalid in new[] { null, "", "-F", "bad host", "a@b", "host\n", "x\" -o ProxyCommand" })
            Check(ResetAnnouncements.ParseSshHost(invalid) == null, "missing or invalid SSH alias");
        var now = DateTimeOffset.UtcNow;
        string fresh = emptyFeed.Replace("2026-12-02T20:18:26Z", now.ToString("o"));
        string stale = emptyFeed.Replace("2026-12-02T20:18:26Z", now.AddHours(-1).ToString("o"));
        string calls = "";
        Func<CancellationToken, string> ssh = token => { calls += "S"; return fresh; };
        Func<CancellationToken, string> windows = token => { calls += "W"; return fresh; };
        var tokenNone = CancellationToken.None;
        var result = ResetAnnouncements.Fetch(tokenNone, true, ssh, windows);
        Check(calls == "S" && result.Error == null && result.Announcements.Count == 0,
            "healthy SSH without a pending post needs no fallback");
        calls = "";
        result = ResetAnnouncements.Fetch(tokenNone, true, token => { calls += "S"; return stale; }, windows);
        Check(calls == "SW" && result.Error == null && result.Source.Contains("Windows 备用"), "stale SSH then Windows");
        calls = "";
        result = ResetAnnouncements.Fetch(tokenNone, false, ssh, windows);
        Check(calls == "W" && result.Error == null, "Windows only when SSH is disabled");
        result = ResetAnnouncements.Fetch(tokenNone, true, SimulateSshFailure, token => { throw new TimeoutException(); });
        Check(result.Error != null && result.Error.Contains("SSH") && result.Error.Contains("Windows"), "both paths failed");
        Console.WriteLine("SSH priority, Windows fallback and disabled SSH tests passed.");
    }

    private static void Check(bool success, string name)
    {
        if (!success) throw new Exception("Failed: " + name);
    }
}
