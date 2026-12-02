using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

internal static class ResetMonitorStateTests
{
    private static ResetAnnouncement Post(string id, DateTimeOffset time)
    {
        return new ResetAnnouncement { PostId = id, PostedAt = time, Text = "Tomorrow, we reset again.",
            Url = "https://x.com/thsottiaux/status/" + id };
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static QuotaSample Week(long time, int used)
    {
        return new QuotaSample { AccountKey = "test", PlanType = "test-plan", SampledAt = time,
            Windows = new List<QuotaSampleWindow> { new QuotaSampleWindow {
                LimitId = "codex", DurationMinutes = 10080, UsedPercent = used } } };
    }

    private static void CheckCountdown(string path, long time)
    {
        var state = ResetMonitorState.Load(path);
        Check(!state.CountdownEnabled && !state.ObserveQuota(Week(time, 34)), "opt-in on upgrade");
        state.SetCountdownEnabled(true);
        Check(!state.ObserveQuota(Week(++time, 0)), "enabling at 100 sets a baseline");
        Check(!state.ObserveQuota(Week(++time, 22)), "used quota starts a new comparison");
        Check(!state.ObserveQuota(new QuotaSample { SampledAt = ++time, Error = "offline" }), "offline sample");
        state.Save(path);
        state = ResetMonitorState.Load(path);
        Check(state.ObserveQuota(Week(++time, 0)), "a real refill across a failed read and restart");
        state.Save(path); // A process interruption here must not cause a second CLI launch.
        state = ResetMonitorState.Load(path);
        Check(state.CountdownAttemptAt == time && !state.ObserveQuota(Week(++time, 0)), "durable once per transition");
        state.ObserveQuota(Week(++time, 7));
        Check(state.ObserveQuota(Week(++time, 0)), "the next refill triggers independently");
        state.SetCountdownEnabled(false);
        state.ObserveQuota(Week(++time, 12));
        Check(!state.ObserveQuota(Week(++time, 0)), "disabled option");
    }

    private static void CheckForecastAcknowledgements(string path, DateTimeOffset now)
    {
        var old = Post("old-live", now.AddHours(-16));
        old.ExpectedBy = now.AddHours(7);
        var preInstall = Post("pre-install", now.AddMinutes(-15));
        var longLead = Post("long-lead", now.AddDays(-2));
        longLead.ExpectedBy = now.AddDays(4);
        var expired = Post("expired", now.AddHours(-2));
        expired.ExpectedBy = now.AddMinutes(-1);
        var feed = new[] { old, old, preInstall, expired, longLead, Post("future", now.AddMinutes(10)) };
        var state = new ResetMonitorState {
            StartedAt = now.ToUnixTimeSeconds(), PreferSsh = true,
            History = new List<ResetMonitorNotice> {
                new ResetMonitorNotice { PostId = "old-live", Time = old.PostedAt.ToUnixTimeSeconds() },
                new ResetMonitorNotice { PostId = "old-withdrawn", Time = now.AddHours(-6).ToUnixTimeSeconds() }
            }
        };
        state.Save(path);
        state = ResetMonitorState.Load(path);
        Check(!state.PendingForecasts.Any(), "legacy history alone cannot create an unread forecast");
        var next = state.Next();
        var newNotices = next.NewForecasts(feed, now);
        Check(newNotices.Count == 3, "one old live post, one pre-install post, and one dated upcoming post");
        next.Record(newNotices, now.ToUnixTimeSeconds());
        Check(!state.PendingForecasts.Any() && state.History.Count == 2, "registration is copy-on-write");
        Check(next.History.Count == 4 && next.PendingForecasts.Count() == 3, "upgrade in place and deduplicate");
        next.Save(path);
        state = ResetMonitorState.Load(path);
        Check(state.PendingForecasts.Count() == 3 && !state.NewForecasts(feed, now).Any(), "restore without requeueing");
        next = state.Next();
        next.AcknowledgeForecast("pre-install");
        next.AcknowledgeForecast("long-lead");
        Check(state.PendingForecasts.Count() == 3 && next.PendingForecasts.Single().PostId == "old-live",
            "an uncommitted acknowledgement must not change the saved state or another post");
        next.Save(path);
        state = ResetMonitorState.Load(path);
        Check(state.PreferSsh && state.PendingForecasts.Single().PostId == "old-live" &&
            !state.NewForecasts(feed, now).Any(), "acknowledged posts stay closed after restart");
        var later = now.AddDays(3);
        next = state.Next();
        next.Record(Enumerable.Range(0, 65).Select(i => new ResetMonitorNotice { Time = later.ToUnixTimeSeconds() }),
            later.ToUnixTimeSeconds());
        Check(next.PendingForecasts.Single().PostId == "old-live", "keep unread even past deadline and history limit");
        Check(!next.History.Any(n => n.PostId == "pre-install") && !next.NewForecasts(new[] { longLead, preInstall }, later).Any(),
            "eligible acknowledged ID survives trimming and stale posts stay hidden");
        next.AcknowledgeForecast("old-live");
        next.Save(path);
        state = ResetMonitorState.Load(path);
        Check(!state.PendingForecasts.Any() && !state.NewForecasts(new[] { old }, later).Any(),
            "dismiss an overdue forecast and keep it closed");
    }

    public static void Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "CodexResetStateTest-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "state.json");
        try
        {
            var state = ResetMonitorState.Load(path);
            var start = DateTimeOffset.FromUnixTimeSeconds(state.StartedAt);
            var now = start.AddMinutes(5);
            var fresh = Post("2", now.AddMinutes(-1));
            fresh.ExpectedBy = now.AddHours(4);
            var events = new[] { Post("1", start.AddDays(-2)), fresh, fresh, Post("3", now.AddMinutes(10)) };
            var next = state.Next();
            next.PreferSsh = true;
            next.ForecastStatus = "Test source online";
            next.ForecastCheckedAt = now.ToUnixTimeSeconds();
            var additions = next.NewForecasts(events, now);
            Check(additions.Count == 1 && additions[0].PostId == "2", "fresh post and duplicate");
            next.Record(additions, now.ToUnixTimeSeconds());
            Check(state.History.Count == 0, "copy before commit");
            next.Quota = new QuotaSample { AccountKey = "test", SampledAt = now.ToUnixTimeSeconds(),
                Windows = new List<QuotaSampleWindow> { new QuotaSampleWindow { LimitId = "codex", UsedPercent = 12 } } };
            next.Save(path);
            var reloaded = ResetMonitorState.Load(path);
            Check(reloaded.PreferSsh && reloaded.ForecastStatus == next.ForecastStatus &&
                reloaded.ForecastCheckedAt == next.ForecastCheckedAt, "feed status and settings");
            Check(reloaded.NewForecasts(events, now).Count == 0, "no duplicate after restart");
            Check(reloaded.Quota.Windows[0].UsedPercent == 12 && reloaded.History.Count == 1, "two channels persist");
            var saved = reloaded.History[0];
            Check(saved.Message == fresh.Text && saved.ExpectedBy == fresh.ExpectedBy.Value.ToUnixTimeSeconds() &&
                saved.DisplayMessage() == fresh.DisplayMessage(), "popup and history preserve forecast times and original");
            var legacy = new ResetMonitorNotice { Time = saved.Time, PostId = saved.PostId, Message = saved.Message };
            Check(legacy.DisplayMessage().Contains("SGT") && legacy.DisplayMessage().EndsWith(saved.Message),
                "older history also displays both time zones");
            var second = reloaded.NewForecasts(events, now.AddMinutes(20));
            Check(second.Count == 1 && second[0].PostId == "3", "next event");
            reloaded.Record(second, now.AddMinutes(20).ToUnixTimeSeconds());
            reloaded.Save(path);
            Check(ResetMonitorState.Load(path).History.Count == 2, "replace existing state");
            Check(reloaded.NewForecasts(new[] { Post("4", now) }, now.AddHours(25)).Count == 0, "stale replay");
            CheckForecastAcknowledgements(path, now);
            CheckCountdown(path, now.ToUnixTimeSeconds());
            Console.WriteLine("Monitor state and restart tests passed.");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(dir)) Directory.Delete(dir);
        }
    }
}
