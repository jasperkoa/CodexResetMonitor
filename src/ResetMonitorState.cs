using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

[DataContract]
internal sealed class ResetMonitorNotice
{
    [DataMember] public long Time;
    [DataMember] public string Title;
    [DataMember] public string Message;
    [DataMember(EmitDefaultValue = false)] public string PostId;
    [DataMember(EmitDefaultValue = false)] public string Url;
    [DataMember(EmitDefaultValue = false)] public long? ExpectedBy;

    internal string DisplayMessage()
    {
        if (PostId == null) return Message;
        return new ResetAnnouncement {
            Text = Message, PostedAt = DateTimeOffset.FromUnixTimeSeconds(Time),
            ExpectedBy = ExpectedBy.HasValue ? (DateTimeOffset?)DateTimeOffset.FromUnixTimeSeconds(ExpectedBy.Value) : null
        }.DisplayMessage();
    }
}

[DataContract]
internal sealed class ResetMonitorState
{
    [DataMember(IsRequired = true)] public long StartedAt;
    [DataMember] public bool PreferSsh;
    [DataMember] public QuotaSample Quota;
    [DataMember(EmitDefaultValue = false)] public bool CountdownEnabled;
    [DataMember(EmitDefaultValue = false)] public QuotaSample CountdownBaseline;
    [DataMember(EmitDefaultValue = false)] public long CountdownAttemptAt;
    [DataMember(EmitDefaultValue = false)] public string CountdownResult;
    [DataMember] public long ForecastCheckedAt;
    [DataMember] public string ForecastStatus;
    [DataMember(IsRequired = true)] public List<ResetMonitorNotice> History;

    internal static ResetMonitorState Load(string path)
    {
        if (!File.Exists(path))
        {
            return new ResetMonitorState {
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                History = new List<ResetMonitorNotice>()
            };
        }
        using (var input = File.OpenRead(path))
            return (ResetMonitorState)new DataContractJsonSerializer(typeof(ResetMonitorState)).ReadObject(input);
    }

    // Keep a previous, successfully saved state if writing the next sample fails.
    internal ResetMonitorState Next()
    {
        var copy = (ResetMonitorState)MemberwiseClone();
        copy.History = new List<ResetMonitorNotice>(History);
        return copy;
    }

    internal void SetCountdownEnabled(bool enabled)
    {
        if (CountdownEnabled == enabled) return;
        CountdownEnabled = enabled;
        CountdownBaseline = null;
    }

    internal bool ObserveQuota(QuotaSample sample)
    {
        Quota = sample;
        if (!CountdownEnabled || sample.Error != null) return false;
        bool send = QuotaFullDetection.ShouldSend(CountdownBaseline, sample);
        CountdownBaseline = sample;
        if (send)
        {
            CountdownAttemptAt = sample.SampledAt;
            CountdownResult = "已登记本次满额，尚未收到 CLI 执行结果。";
        }
        return send;
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + ".tmp";
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            new DataContractJsonSerializer(typeof(ResetMonitorState)).WriteObject(output, this);
            output.Flush(true);
        }
        if (File.Exists(path))
            File.Replace(temp, path, null);
        else
            File.Move(temp, path);
    }

    internal List<ResetMonitorNotice> NewForecasts(IEnumerable<ResetAnnouncement> posts, DateTimeOffset now)
    {
        var known = new HashSet<string>(History.Where(n => n.PostId != null).Select(n => n.PostId));
        long since = Math.Max(StartedAt, now.AddDays(-1).ToUnixTimeSeconds());
        var results = new List<ResetMonitorNotice>();
        foreach (var post in posts.OrderBy(p => p.PostedAt))
        {
            long postedAt = post.PostedAt.ToUnixTimeSeconds();
            if (postedAt < since || post.PostedAt > now || !known.Add(post.PostId))
                continue;
            results.Add(new ResetMonitorNotice {
                Time = postedAt, Title = "Tibo 发布重置预告", Message = post.Text, Url = post.Url, PostId = post.PostId,
                ExpectedBy = post.ExpectedBy.HasValue ? (long?)post.ExpectedBy.Value.ToUnixTimeSeconds() : null
            });
        }
        return results;
    }

    internal void Record(IEnumerable<ResetMonitorNotice> additions, long now)
    {
        // Preserve all post IDs that could still qualify for replay after a restart.
        History.AddRange(additions);
        if (History.Count > 60)
            History = History.Where((n, i) => i >= History.Count - 60 || n.Time >= now - 86400).ToList();
    }
}
