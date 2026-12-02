using System;
using System.Globalization;
using System.Text.RegularExpressions;

internal static class ResetForecastTime
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
    private static readonly TimeSpan SingaporeOffset = TimeSpan.FromHours(8);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const RegexOptions English = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ClockPattern = @"(?<![\d:])(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>[ap]\.?m)\b|(?<![\d:])(?<h>\d{1,2}):(?<m>\d{2})\b|\b(?<noon>noon)\b";
    private const string CalendarPattern = @"\b(?:(?<iso>\d{4}-\d{2}-\d{2})|(?<month>jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:(?:,\s*|\s+)(?<year>\d{4}))?|(?<weekday>mon(?:day)?|tue(?:s(?:day)?)?|wed(?:nesday)?|thu(?:rs(?:day)?)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?))\b";

    internal static bool HasCalendarDate(string text)
    {
        return Regex.IsMatch(text, CalendarPattern, English);
    }

    internal static string Posted(DateTimeOffset postedAt)
    {
        return "新加坡 " + SingaporeTime(postedAt) + " / 美国太平洋 " + PacificTime(postedAt);
    }

    internal static string Describe(ResetAnnouncement post)
    {
        string text = Regex.Replace(post.Text ?? "", "(?m)^\\s*>[^\\n]*|[\"“][^\"”]*[\"”]|(?<!\\w)['‘][^'’\\n]+['’](?!\\w)|https?://\\S+", " ");
        // Prior, completed events often share the same post with a fresh forecast.
        text = Regex.Replace(text, @"(?:^|(?<=[.!?;]))\s*[^.!?;\n]+[.!?;](?=\s|$)", delegate(Match sentence)
        {
            bool past = Regex.IsMatch(sentence.Value, @"\b(yesterday|previous|last (?:reset|night|week)|earlier|finished|completed|all done|have reset|has been reset|propagated)\b", English);
            return past && !Regex.IsMatch(sentence.Value, @"\b(tomorrow|will reset|going to reset)\b", English) ? " " : sentence.Value;
        });
        if (Regex.IsMatch(text, @"\b(?:UTC|GMT|SGT|BJT|[ECM][SD]T|[ECM]T|C[E]?[S]?T|BST|IST|JST|KST|HKT|A[EW]S?D?T|NZ[SD]T|Eastern|Central|Mountain|Singapore|Tokyo|Beijing|London|Shanghai|Hong Kong|New York)\b", English))
            return "预告时间　原帖另有时区，见原文。";
        bool standard = Regex.IsMatch(text, @"\bPST\b|Pacific Standard Time", English);
        bool daylight = Regex.IsMatch(text, @"\bPDT\b|Pacific Daylight Time", English);
        bool explicitPacific = standard || daylight || Regex.IsMatch(text, @"\b(?:PT|Pacific|Los Angeles)\b", English);
        bool today = Regex.IsMatch(text, @"\btoday\b", English);
        bool tomorrow = Regex.IsMatch(text, @"\btomorrow\b", English);
        bool endOfDay = Regex.IsMatch(text, @"\b(?:EOD|end of (?:the )?day|day'?s end)\b", English);
        var clocks = Regex.Matches(text, ClockPattern, English);
        if ((standard && daylight) || (today && tomorrow) || clocks.Count > 1 || (endOfDay && clocks.Count > 0))
            return "预告时间　原帖有多个日期、钟点或时区，见原文。";
        DateTime postedDate = TimeZoneInfo.ConvertTime(post.PostedAt, Pacific).Date;
        DateTime? date = today || tomorrow ? (DateTime?)postedDate.AddDays(tomorrow ? 1 : 0) : null;
        if (!ApplyCalendarDate(text, postedDate, ref date))
            return "预告时间　原文日期有歧义，见原文。";
        TimeSpan? fixedOffset = standard ? (TimeSpan?)TimeSpan.FromHours(-8) : daylight ? (TimeSpan?)TimeSpan.FromHours(-7) : null;
        string original = explicitPacific ? "原文时间（美国太平洋）　" : "原文时间（按美国太平洋时间解读）　";
        bool sourceDate = !date.HasValue && clocks.Count == 1 && post.ExpectedBy.HasValue;
        if (sourceDate)
            date = fixedOffset.HasValue ? post.ExpectedBy.Value.ToOffset(fixedOffset.Value).Date :
                TimeZoneInfo.ConvertTime(post.ExpectedBy.Value, Pacific).Date;
        if (!date.HasValue)
        {
            if (endOfDay) return "预告时间　原帖只提到 EOD（日终），日期需结合上下文，见原文。";
            if (clocks.Count > 0) return "预告时间　原帖给出钟点，日期待核对，见原文。";
            return SourceEstimate(post.ExpectedBy);
        }

        if (clocks.Count == 1)
        {
            Match clock = clocks[0];
            int hour = clock.Groups["noon"].Success ? 12 : int.Parse(clock.Groups["h"].Value, Invariant);
            int minute = clock.Groups["m"].Success ? int.Parse(clock.Groups["m"].Value, Invariant) : 0;
            if (clock.Groups["ap"].Success)
            {
                if (hour < 1 || hour > 12) return "预告时间　原帖钟点不明确，见原文。";
                hour = hour % 12 + (char.ToLowerInvariant(clock.Groups["ap"].Value[0]) == 'p' ? 12 : 0);
            }
            if (hour > 23 || minute > 59) return "预告时间　原帖钟点不明确，见原文。";
            DateTime wall = date.Value.AddHours(hour).AddMinutes(minute);
            if (!fixedOffset.HasValue && (Pacific.IsAmbiguousTime(wall) || Pacific.IsInvalidTime(wall)))
                return "预告时间　原帖钟点位于太平洋夏令时切换区间，见原文。";
            var instant = At(wall, fixedOffset);
            if (sourceDate && Math.Abs((instant - post.ExpectedBy.Value).TotalSeconds) >= 60)
                return SourceEstimate(post.ExpectedBy);
            string before = text.Substring(0, clock.Index);
            if (Regex.IsMatch(before, @"\b(?:after|not|from|between|earliest|until at least)\s*$", English))
                return "预告时间　原帖只给出了条件或起点，见原文。";
            string modifier = Regex.IsMatch(before, @"\b(?:around|about|approximately|roughly)\s*$|~\s*$", English) ? "约 " :
                Regex.IsMatch(before, @"\b(?:by|before|no later than)(?:\s+(?:today|tomorrow)(?:\s+at)?)?\s*$", English) ? "最晚 " : "";
            string literal = fixedOffset.HasValue ? wall.ToString("yyyy-MM-dd HH:mm", Invariant) + (standard ? " PST" : " PDT") : PacificTime(instant);
            return "预告时间　新加坡 " + modifier + SingaporeTime(instant) + Environment.NewLine +
                original + modifier + literal + (sourceDate ? "（日期取自来源估计）" : "");
        }

        DateTimeOffset start = At(date.Value, fixedOffset);
        DateTimeOffset end = At(date.Value.AddDays(1), fixedOffset);
        string day = date.Value.ToString("yyyy-MM-dd", Invariant);
        string zone = standard ? "PST" : daylight ? "PDT" : PacificZone(start);
        if (endOfDay)
            return "预告上界（按自然日结束折算）　新加坡 " + SingaporeTime(end) + " 前" +
                Environment.NewLine + original + day + " 当日结束 " + (fixedOffset.HasValue ? zone : PacificZone(end.AddTicks(-1)));
        return "预告日期范围　新加坡 " + SingaporeTime(start) + " 至 " + SingaporeTime(end) + " 前" +
            Environment.NewLine + original + day + " " + (fixedOffset.HasValue ? zone : "PT") + "（未指定钟点）";
    }

    private static bool ApplyCalendarDate(string text, DateTime postedDate, ref DateTime? date)
    {
        int? weekday = null;
        foreach (Match match in Regex.Matches(text, CalendarPattern, English))
        {
            if (match.Groups["weekday"].Success)
            {
                string abbrev = match.Value.Substring(0, 3);
                int day = Array.FindIndex(Invariant.DateTimeFormat.AbbreviatedDayNames,
                    name => name.Equals(abbrev, StringComparison.OrdinalIgnoreCase));
                if ((weekday.HasValue && weekday.Value != day) || day < 0) return false;
                weekday = day;
                continue;
            }
            DateTime candidate;
            if (match.Groups["iso"].Success)
            {
                if (!DateTime.TryParseExact(match.Value, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out candidate))
                    return false;
            }
            else
            {
                bool hasYear = match.Groups["year"].Success;
                string year = hasYear ? match.Groups["year"].Value : (date ?? postedDate).Year.ToString(Invariant);
                string spec = match.Groups["month"].Value.Substring(0, 3) + " " + match.Groups["day"].Value + " " + year;
                if (!DateTime.TryParseExact(spec, "MMM d yyyy", Invariant, DateTimeStyles.None, out candidate))
                    return false;
                if (!hasYear && !date.HasValue && candidate < postedDate)
                {
                    if (postedDate.Month != 12 || candidate.Month != 1) return false;
                    candidate = candidate.AddYears(1);
                }
            }
            if (date.HasValue && date.Value != candidate) return false;
            date = candidate;
        }
        if (!weekday.HasValue) return true;
        if (date.HasValue) return (int)date.Value.DayOfWeek == weekday.Value;
        if (Regex.IsMatch(text, @"\bnext\s+(?:mon|tue|wed|thu|fri|sat|sun)", English)) return false;
        date = postedDate.AddDays((7 + weekday.Value - (int)postedDate.DayOfWeek) % 7);
        return true;
    }

    private static string SourceEstimate(DateTimeOffset? estimate)
    {
        return estimate.HasValue
            ? "来源估计（原帖未给明确日期和时间）　新加坡 " + SingaporeTime(estimate.Value) +
              Environment.NewLine + "对应美国太平洋时间　" + PacificTime(estimate.Value)
            : "预告时间　原帖未给出可换算的日期和钟点。";
    }

    private static DateTimeOffset At(DateTime wall, TimeSpan? fixedOffset)
    {
        return new DateTimeOffset(wall, fixedOffset ?? Pacific.GetUtcOffset(wall));
    }

    private static string SingaporeTime(DateTimeOffset instant)
    {
        return instant.ToOffset(SingaporeOffset).ToString("yyyy-MM-dd HH:mm", Invariant) + " SGT";
    }

    private static string PacificTime(DateTimeOffset instant)
    {
        return TimeZoneInfo.ConvertTime(instant, Pacific).ToString("yyyy-MM-dd HH:mm", Invariant) + " " + PacificZone(instant);
    }

    private static string PacificZone(DateTimeOffset instant)
    {
        return Pacific.IsDaylightSavingTime(instant) ? "PDT" : "PST";
    }
}
