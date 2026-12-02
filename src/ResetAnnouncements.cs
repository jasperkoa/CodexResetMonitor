using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class ResetAnnouncement
{
    public string PostId { get; internal set; }
    public string Text { get; internal set; }
    public string Url { get; internal set; }
    public DateTimeOffset PostedAt { get; internal set; }
    public DateTimeOffset? ExpectedBy { get; internal set; }

    internal string DisplayMessage()
    {
        return ResetForecastTime.Describe(this) + Environment.NewLine +
            "发帖时间　" + ResetForecastTime.Posted(PostedAt) + Environment.NewLine + "Tibo 原文　" + Text;
    }
}

internal sealed class ResetAnnouncementResult
{
    public IReadOnlyList<ResetAnnouncement> Announcements { get; internal set; }
    public string Source { get; internal set; }
    public DateTimeOffset? SourceUpdatedAt { get; internal set; }
    public string Error { get; internal set; }

    public ResetAnnouncementResult()
    {
        Announcements = new ResetAnnouncement[0];
    }
}

internal static class ResetAnnouncements
{
    private const string Endpoint = "https://codex-resets.com/api/v1/status";
    private const RegexOptions English = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal const string SshHostVariable = "CODEX_RESET_SSH_HOST";

    internal static string GetConfiguredSshHost()
    {
        return ParseSshHost(Environment.GetEnvironmentVariable(SshHostVariable, EnvironmentVariableTarget.User));
    }

    internal static string ParseSshHost(string value)
    {
        return value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,252}\z") ? value : null;
    }

    public static ResetAnnouncementResult Fetch(CancellationToken cancellation, string sshHost)
    {
        return Fetch(cancellation, sshHost != null, token => ReadFromSsh(token, sshHost), ReadDirect);
    }

    internal static ResetAnnouncementResult Fetch(CancellationToken cancellation, bool preferSsh,
        Func<CancellationToken, string> readFromSsh, Func<CancellationToken, string> readFromWindows)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!preferSsh)
            return ReadSource(readFromWindows, "Codex Resets（Windows 本机）", cancellation);

        var remote = ReadSource(readFromSsh, "Codex Resets（经 SSH）", cancellation);
        if (remote.Error == null)
            return remote;

        cancellation.ThrowIfCancellationRequested();
        var local = ReadSource(readFromWindows, "Codex Resets（Windows 备用）", cancellation);
        if (local.Error != null)
            local.Error = remote.Error + "；" + local.Error;
        return local;
    }

    private static ResetAnnouncementResult ReadSource(Func<CancellationToken, string> read, string source, CancellationToken cancellation)
    {
        string error;
        try
        {
            string json = read(cancellation);
            cancellation.ThrowIfCancellationRequested();
            var result = Parse(json, DateTimeOffset.UtcNow);
            result.Source = source;
            return result;
        }
        catch (WebException e)
        {
            cancellation.ThrowIfCancellationRequested();
            error = e.Status.ToString();
            var response = e.Response as HttpWebResponse;
            if (response != null)
            {
                error = "HTTP " + (int)response.StatusCode;
                response.Dispose();
            }
        }
        catch (InvalidDataException e) { error = e.Message; }
        catch (IOException) { error = "读取公告中断"; }
        catch (SerializationException) { error = "公告数据格式异常"; }
        catch (Win32Exception e) { error = "启动 SSH 失败（Windows " + e.NativeErrorCode + "）"; }
        catch (TimeoutException) { error = "读取超时"; }
        return new ResetAnnouncementResult { Source = source, Error = source + " " + error };
    }

    internal static string ReadDirect(CancellationToken cancellation)
    {
        var request = (HttpWebRequest)WebRequest.Create(Endpoint);
        request.UserAgent = "CodexResetMonitor/1.0";
        request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
        request.Timeout = 4500;
        request.ReadWriteTimeout = 4500;
        // Desktop .NET Framework applications can inherit legacy TLS defaults.
        if ((int)ServicePointManager.SecurityProtocol != 0)
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        using (cancellation.Register(request.Abort))
        using (var response = request.GetResponse())
        using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            return reader.ReadToEnd();
    }

    private static string ReadFromSsh(CancellationToken cancellation, string host)
    {
        cancellation.ThrowIfCancellationRequested();
        const string options = "-n -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=4 " +
            "-o ClearAllForwardings=yes -o ForwardAgent=no -o ForwardX11=no ";
        string machineSystem = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ? "Sysnative" : "System32";
        string ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), machineSystem, @"OpenSSH\ssh.exe");
        if (!File.Exists(ssh))
            ssh = Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ??
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"OpenSSH\ssh.exe");
        var start = new ProcessStartInfo(ssh, options + host + " curl -fsS --max-time 8 --max-filesize 262144 " + Endpoint)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using (var process = Process.Start(start))
        {
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEndAsync();
            try
            {
                var elapsed = Stopwatch.StartNew();
                while (!process.WaitForExit(150))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (elapsed.ElapsedMilliseconds > 14000)
                        throw new TimeoutException();
                }
                cancellation.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                    throw new InvalidDataException("SSH 或公告请求失败（退出码 " + process.ExitCode + "）");
                return output.GetAwaiter().GetResult();
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(); }
                    catch (InvalidOperationException) { if (!process.HasExited) throw; }
                    process.WaitForExit(1000);
                }
            }
        }
    }

    internal static ResetAnnouncementResult Parse(string json, DateTimeOffset now)
    {
        StatusResponse status;
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            status = (StatusResponse)new DataContractJsonSerializer(typeof(StatusResponse)).ReadObject(stream);
        DateTimeOffset generatedAt;
        if (status == null || status.Data == null || status.Meta == null || !TryTime(status.Meta.GeneratedAt, out generatedAt))
            throw new InvalidDataException("公告接口缺少更新时间或状态");
        if (generatedAt < now.AddMinutes(-15) || generatedAt > now.AddMinutes(5))
            throw new InvalidDataException("公告数据已过期或时间异常");

        var result = new ResetAnnouncementResult { SourceUpdatedAt = generatedAt };
        var post = status.Data.Scheduled;
        if (post == null || post.Status != "scheduled" || post.ResetType != "regular")
            return result;
        if (post.Source == null || post.Source.Type != "x_post" ||
            !string.Equals(post.Source.Author, "thsottiaux", StringComparison.OrdinalIgnoreCase))
            return result;

        DateTimeOffset postedAt;
        string id = post.Id;
        if (id == null || !Regex.IsMatch(id, @"\A[0-9]{1,20}\z") || !TryTime(post.AnnouncedAt, out postedAt) ||
            !string.Equals(post.Source.Url, "https://x.com/thsottiaux/status/" + id, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(post.Text) || postedAt > generatedAt.AddMinutes(1))
            throw new InvalidDataException("公告缺少可核对的 Tibo 原帖或发布时间");
        if (!IsUpcoming(post.Text))
            return result;

        DateTimeOffset expectedBy;
        result.Announcements = new[] { new ResetAnnouncement
        {
            PostId = id, Text = post.Text, Url = post.Source.Url, PostedAt = postedAt,
            ExpectedBy = TryTime(post.ScheduledFor, out expectedBy) ? (DateTimeOffset?)expectedBy : null
        } };
        return result;
    }

    private static bool TryTime(string text, out DateTimeOffset value)
    {
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    internal static bool IsUpcoming(string text)
    {
        // The API classifies the scheduled slot. Check the author's own clauses as well:
        // one post may confirm the previous reset and announce a second one.
        string own = Regex.Replace(text, "(?m)^\\s*>[^\\n]*|[\"“][^\"”]*[\"”]|(?<!\\w)['‘][^'’\\n]+['’](?!\\w)|https?://\\S+", " ");
        own = own.Replace('’', '\'');
        if (Regex.IsMatch(own, @"^\s*RT\s+@|\b(cancel(?:led|ed|ling|ing)?|called off|postponed indefinitely|scrap(?:ped|ping)|decided against it|never ?mind|just kidding|no (?:global )?reset|won't (?:be (?:a |any )?)?reset|not (?:going to |to )?reset)\b", English))
            return false;
        const string timing = @"\b(today|tomorrow|tonight|soon|later|eod|next (?:hour|week|day)|this (?:evening|week|afternoon)|(?:at|around|by|in) \d+(?::\d{2})?\s*(?:am|pm)?|(?:\d{1,2}(?::\d{2})?\s*(?:am|pm)|noon)\s+(?:PT|PST|PDT)|on (?:mon|tues|wednes|thurs|fri|satur|sun)day)\b";
        foreach (Match clause in Regex.Matches(own, @"[^.!?;\r\n]+[.!?;]?"))
        {
            string sentence = clause.Value.Trim();
            if (sentence.EndsWith("?") || Regex.IsMatch(sentence,
                @"\b(banked|bank|credit|maybe|might|perhaps|could|if|whether|rumou?r|hoping|hope|wish|guess|would|said|quoted?|asked|yesterday|last week|previously|didn't|won't|not)\b", English))
                continue;
            if (Regex.IsMatch(sentence,
                @"\b(?:we|i)(?:'ll| will| are going to|'re going to| am going to|'m going to)\s+(?:also\s+)?(?:reset\b|(?:do|issue|give|grant)\b.{0,36}\breset\b)|\b(?:limits?|usage|quotas?)\s+will\s+(?:be\s+)?(?:fully\s+)?reset\b|\breset\s+(?:is scheduled|will (?:happen|land|roll out))\b", English))
                return true;
            if (Regex.IsMatch(own, @"\breset\b", English) &&
                Regex.IsMatch(sentence, @"\banother one will (?:come|land|happen)\b", English))
                return true;
            if ((Regex.IsMatch(sentence, timing, English) || ResetForecastTime.HasCalendarDate(sentence)) &&
                Regex.IsMatch(sentence, @"\breset(?:ting)?\b", English) &&
                !Regex.IsMatch(sentence, @"\b(was|were|had|have|has|already|done|completed?|finished|propagated|happened|landed|earlier|took|all reset|just reset|after (?:the|a) reset)\b|'ve reset", English))
                return true;
        }
        return false;
    }

    [DataContract]
    private sealed class StatusResponse
    {
        [DataMember(Name = "meta", IsRequired = true)] public Metadata Meta { get; set; }
        [DataMember(Name = "data", IsRequired = true)] public StatusData Data { get; set; }
    }
    [DataContract]
    private sealed class Metadata
    {
        [DataMember(Name = "generated_at", IsRequired = true)] public string GeneratedAt { get; set; }
    }
    [DataContract]
    private sealed class StatusData
    {
        [DataMember(Name = "scheduled_reset", IsRequired = true)] public ScheduledPost Scheduled { get; set; }
    }
    [DataContract]
    private sealed class ScheduledPost
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "status")] public string Status { get; set; }
        [DataMember(Name = "reset_type")] public string ResetType { get; set; }
        [DataMember(Name = "announced_at")] public string AnnouncedAt { get; set; }
        [DataMember(Name = "scheduled_for")] public string ScheduledFor { get; set; }
        [DataMember(Name = "text")] public string Text { get; set; }
        [DataMember(Name = "source")] public PostSource Source { get; set; }
    }
    [DataContract]
    private sealed class PostSource
    {
        [DataMember(Name = "type")] public string Type { get; set; }
        [DataMember(Name = "author")] public string Author { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; }
    }
}
