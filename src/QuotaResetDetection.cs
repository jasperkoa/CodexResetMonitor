using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;

[DataContract]
internal sealed class QuotaSample
{
    [DataMember] public string AccountKey { get; set; }
    [DataMember] public string PlanType { get; set; }
    [DataMember] public string Error { get; set; }
    [DataMember] public long SampledAt { get; set; }
    [DataMember] public List<QuotaSampleWindow> Windows { get; set; }
}

[DataContract]
internal sealed class QuotaSampleWindow
{
    [DataMember] public string LimitId { get; set; }
    [DataMember] public bool IsSecondary { get; set; }
    [DataMember] public int? DurationMinutes { get; set; }
    [DataMember] public int? UsedPercent { get; set; }
    [DataMember] public long? ResetsAt { get; set; }
}

[DataContract]
internal sealed class QuotaChange
{
    [DataMember] public string LimitId { get; set; }
    [DataMember] public bool IsSecondary { get; set; }
    [DataMember] public int? DurationMinutes { get; set; }
    [DataMember] public int? PreviousUsedPercent { get; set; }
    [DataMember] public int? CurrentUsedPercent { get; set; }
    [DataMember] public long? PreviousResetsAt { get; set; }
    [DataMember] public long? CurrentResetsAt { get; set; }
}

internal static class QuotaResetDetection
{
    // The monitor polls every five minutes. Resume from sleep and long gaps start a new baseline.
    private const int MaximumGapSeconds = 15 * 60;
    private const int ResetGraceSeconds = 2 * 60;

    public static QuotaSample Sample(CancellationToken token)
    {
        var usage = CodexUsageClient.Fetch(token, null, false, true);
        return new QuotaSample
        {
            AccountKey = usage.AccountKey,
            PlanType = usage.PlanType,
            Error = usage.LimitsError,
            SampledAt = usage.UpdatedAt.ToUnixTimeSeconds(),
            Windows = usage.Windows.Select(window => new QuotaSampleWindow
            {
                LimitId = window.LimitId,
                IsSecondary = window.IsSecondary,
                DurationMinutes = window.WindowDurationMins,
                UsedPercent = window.UsedPercent,
                ResetsAt = window.ResetsAt.HasValue ? (long?)window.ResetsAt.Value.ToUnixTimeSeconds() : null
            }).ToList()
        };
    }

    public static List<QuotaChange> Compare(QuotaSample previous, QuotaSample current)
    {
        var changes = new List<QuotaChange>();
        if (previous == null || current == null || previous.Error != null || current.Error != null ||
            string.IsNullOrEmpty(current.AccountKey) || current.AccountKey != previous.AccountKey ||
            string.IsNullOrEmpty(current.PlanType) || current.PlanType != previous.PlanType ||
            current.SampledAt <= previous.SampledAt || current.SampledAt - previous.SampledAt > MaximumGapSeconds ||
            previous.Windows == null || current.Windows == null)
            return changes;

        foreach (var window in current.Windows)
        {
            if (string.IsNullOrEmpty(window.LimitId) || !(window.DurationMinutes > 0) ||
                !(window.UsedPercent >= 0 && window.UsedPercent <= 100) || window.ResetsAt <= current.SampledAt)
                continue;

            var old = previous.Windows.FirstOrDefault(candidate => candidate.LimitId == window.LimitId &&
                candidate.DurationMinutes == window.DurationMinutes && candidate.IsSecondary == window.IsSecondary);
            if (old == null || !(old.ResetsAt > current.SampledAt + ResetGraceSeconds) ||
                !(old.UsedPercent <= 100 && old.UsedPercent > window.UsedPercent))
                continue;

            changes.Add(new QuotaChange
            {
                LimitId = window.LimitId,
                IsSecondary = window.IsSecondary,
                DurationMinutes = window.DurationMinutes,
                PreviousUsedPercent = old.UsedPercent,
                CurrentUsedPercent = window.UsedPercent,
                PreviousResetsAt = old.ResetsAt,
                CurrentResetsAt = window.ResetsAt
            });
        }
        return changes;
    }
}
