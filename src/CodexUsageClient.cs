using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class CodexUsageSnapshot
{
    public CodexUsageSnapshot()
    {
        Windows = new CodexQuotaWindow[0];
        DailyUsage = new CodexDailyUsage[0];
    }

    public IReadOnlyList<CodexQuotaWindow> Windows { get; internal set; }
    public string PlanType { get; internal set; }
    public string AccountKey { get; internal set; }
    public string LimitsError { get; internal set; }
    public string TokensError { get; internal set; }
    public long? LifetimeTokens { get; internal set; }
    public long? PeakDailyTokens { get; internal set; }
    public IReadOnlyList<CodexDailyUsage> DailyUsage { get; internal set; }
    public DateTimeOffset UpdatedAt { get; internal set; }
}

internal sealed class CodexQuotaWindow
{
    public string LimitId { get; internal set; }
    public string LimitName { get; internal set; }
    public bool IsSecondary { get; internal set; }
    public int? UsedPercent { get; internal set; }
    public int? WindowDurationMins { get; internal set; }
    public DateTimeOffset? ResetsAt { get; internal set; }
}

[DataContract]
internal sealed class CodexDailyUsage
{
    [DataMember(Name = "startDate")]
    public string Date { get; internal set; }

    [DataMember(Name = "tokens")]
    public long? Tokens { get; internal set; }
}

internal static class CodexUsageClient
{
    private const int InitializeId = 0;
    private const int LimitsId = 1;
    private const int TokensId = 2;
    private const int SessionsId = 3;
    private const int QueryTimeoutMs = 15000;

    public static CodexUsageSnapshot Fetch(CancellationToken cancellation)
    {
        return Fetch(cancellation, null, true);
    }

    internal static CodexUsageSnapshot Fetch(CancellationToken cancellation, string profile, bool includeTokens,
        bool identifyAccount = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var snapshot = new CodexUsageSnapshot();
        bool limitsReceived = false;
        bool tokensReceived = !includeTokens;
        bool sessionsReceived = !identifyAccount;
        string bucketAccountId = null;
        string identityError = null;
        AccountSession activeSession = null;

        try
        {
            var start = CreateStartInfo("app-server --listen stdio://", profile);
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.StandardOutputEncoding = Encoding.UTF8;
            start.StandardErrorEncoding = Encoding.UTF8;

            var deadline = Stopwatch.StartNew();
            using (var process = Process.Start(start))
            {
                try
                {
                    process.BeginErrorReadLine();
                    using (var input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), 1024, true))
                    {
                        input.AutoFlush = true;
                        // .NET Framework can write its own UTF-8 BOM while starting a redirected process.
                        // Finish that line before sending the first newline-delimited JSON request.
                        if (process.StandardInput.Encoding.GetPreamble().Length != 0)
                            input.WriteLine();
                        string capabilities = identifyAccount ? ",\"capabilities\":{\"experimentalApi\":true}" : "";
                        input.WriteLine("{\"method\":\"initialize\",\"id\":0,\"params\":{\"clientInfo\":{\"name\":\"codex_usage_viewer\",\"title\":\"Codex Usage Viewer\",\"version\":\"1.0.0\"}" + capabilities + "}}");

                        RpcHeader reply;
                        do
                        {
                            reply = Deserialize<RpcHeader>(ReadLine(process.StandardOutput, deadline, cancellation));
                        }
                        while (reply.Id != InitializeId);

                        if (reply.Error != null)
                            throw new InvalidOperationException("Codex CLI 初始化失败。");

                        input.WriteLine("{\"method\":\"initialized\"}");
                        input.WriteLine("{\"method\":\"account/rateLimits/read\",\"id\":1}");
                        if (includeTokens)
                            input.WriteLine("{\"method\":\"account/usage/read\",\"id\":2}");
                        if (identifyAccount)
                            input.WriteLine("{\"method\":\"accountSession/list\",\"id\":3,\"params\":{\"refreshWorkspaceMetadata\":false}}");

                        while (!limitsReceived || !tokensReceived || !sessionsReceived)
                        {
                            string line = ReadLine(process.StandardOutput, deadline, cancellation);
                            reply = Deserialize<RpcHeader>(line);
                            if (reply.Id == LimitsId && !limitsReceived)
                            {
                                snapshot.LimitsError = ApplyResult<LimitsResult>(line, reply.Error, result =>
                                {
                                    snapshot.Windows = ReadWindows(result);
                                    bucketAccountId = result.AccountId;
                                    RateLimits bucket;
                                    if (result.LimitsById != null && result.LimitsById.TryGetValue("codex", out bucket) && bucket != null)
                                        snapshot.PlanType = bucket.PlanType;
                                    if (snapshot.PlanType == null && result.Limits != null)
                                        snapshot.PlanType = result.Limits.PlanType;
                                });
                                limitsReceived = true;
                            }
                            else if (reply.Id == TokensId && !tokensReceived)
                            {
                                snapshot.TokensError = ApplyResult<TokensResult>(line, reply.Error, result =>
                                {
                                    var summary = result.Summary;
                                    snapshot.LifetimeTokens = summary == null ? null : summary.LifetimeTokens;
                                    snapshot.PeakDailyTokens = summary == null ? null : summary.PeakDailyTokens;
                                    snapshot.DailyUsage = result.Days ?? new CodexDailyUsage[0];
                                });
                                tokensReceived = true;
                            }
                            else if (reply.Id == SessionsId && !sessionsReceived)
                            {
                                identityError = ApplyResult<SessionList>(line, reply.Error, result =>
                                {
                                    if (result.Sessions != null && !string.IsNullOrEmpty(result.ActiveSessionId))
                                        activeSession = result.Sessions.FirstOrDefault(session =>
                                            session != null && session.SessionId == result.ActiveSessionId);
                                });
                                sessionsReceived = true;
                            }
                        }
                    }
                }
                finally
                {
                    CloseProcess(process);
                }
            }
        }
        catch (TimeoutException)
        {
            SetMissingErrors(snapshot, limitsReceived, tokensReceived, "等待 Codex 返回数据超时。");
        }
        catch (Win32Exception error)
        {
            SetMissingErrors(snapshot, limitsReceived, tokensReceived,
                "无法启动 Codex CLI（Windows 错误 " + error.NativeErrorCode.ToString(CultureInfo.InvariantCulture) + "）。");
        }
        catch (IOException)
        {
            SetMissingErrors(snapshot, limitsReceived, tokensReceived, "与 Codex CLI 的连接已断开。");
        }
        catch (SerializationException)
        {
            SetMissingErrors(snapshot, limitsReceived, tokensReceived, "Codex CLI 返回了无法读取的数据。");
        }
        catch (InvalidOperationException error)
        {
            SetMissingErrors(snapshot, limitsReceived, tokensReceived, error.Message);
        }

        cancellation.ThrowIfCancellationRequested();
        if (identifyAccount && snapshot.LimitsError == null)
        {
            if (identityError != null)
                snapshot.LimitsError = identityError;
            else if (activeSession == null || string.IsNullOrEmpty(activeSession.UserId) ||
                string.IsNullOrEmpty(bucketAccountId) || activeSession.WorkspaceId != bucketAccountId)
                snapshot.LimitsError = "无法核对 Codex 当前用户及工作区，此次采样不参与额度比较。";
            else
            {
                using (var sha = SHA256.Create())
                    snapshot.AccountKey = Convert.ToBase64String(sha.ComputeHash(
                        Encoding.UTF8.GetBytes(activeSession.UserId + "\0" + bucketAccountId)));
            }
        }
        snapshot.UpdatedAt = DateTimeOffset.Now;
        return snapshot;
    }

    internal static ProcessStartInfo CreateStartInfo(string command, string profile)
    {
        string executable = FindExecutable();
        if (executable == null)
            throw new InvalidOperationException("未找到 Codex CLI。请先安装 Codex 桌面版或 CLI。");

        string arguments = profile == null ? command : "-c cli_auth_credentials_store=auto " + command;
        var start = new ProcessStartInfo(executable, arguments) { UseShellExecute = false };
        if (profile != null)
        {
            start.EnvironmentVariables["CODEX_HOME"] = profile;
            start.EnvironmentVariables.Remove("CODEX_ACCESS_TOKEN");
            start.EnvironmentVariables.Remove("CODEX_API_KEY");
        }

        return start;
    }

    private static string FindExecutable()
    {
        string desktopBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenAI", "Codex", "bin");
        if (Directory.Exists(desktopBin))
        {
            var installed = new DirectoryInfo(desktopBin).EnumerateDirectories()
                .Select(directory => new FileInfo(Path.Combine(directory.FullName, "codex.exe")))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
            if (installed != null)
                return installed.FullName;

            string executable = Path.Combine(desktopBin, "codex.exe");
            if (File.Exists(executable))
                return executable;
        }

        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = entry.Trim().Trim('"');
            if (!Directory.Exists(directory) || Path.GetPathRoot(directory).Length < 3)
                continue;

            string executable = Path.Combine(directory, "codex.exe");
            if (File.Exists(executable))
                return executable;
        }

        string architecture = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
            Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
        string package;
        string target;
        switch (architecture)
        {
            case "AMD64":
                package = "codex-win32-x64";
                target = "x86_64-pc-windows-msvc";
                break;
            case "ARM64":
                package = "codex-win32-arm64";
                target = "aarch64-pc-windows-msvc";
                break;
            default:
                return null;
        }

        string npmExecutable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm", "node_modules", "@openai", "codex", "node_modules", "@openai", package,
            "vendor", target, "bin", "codex.exe");
        return File.Exists(npmExecutable) ? npmExecutable : null;
    }

    private static string ReadLine(StreamReader output, Stopwatch deadline, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        int remaining = QueryTimeoutMs - (int)deadline.ElapsedMilliseconds;
        if (remaining <= 0)
            throw new TimeoutException();

        var read = output.ReadLineAsync();
        if (Task.WaitAny(new Task[] { read }, remaining, cancellation) == -1)
            throw new TimeoutException();
        string line = read.GetAwaiter().GetResult();
        if (line == null)
            throw new EndOfStreamException();
        return line;
    }

    private static T Deserialize<T>(string line)
    {
        var serializer = new DataContractJsonSerializer(typeof(T),
            new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(line)))
            return (T)serializer.ReadObject(stream);
    }

    private static string ApplyResult<T>(string line, RpcError error, Action<T> apply) where T : class
    {
        if (error != null)
            return DescribeError(error);

        try
        {
            T result = Deserialize<RpcResult<T>>(line).Result;
            if (result == null)
                return "Codex CLI 未返回用量数据。";
            apply(result);
            return null;
        }
        catch (SerializationException)
        {
            return "Codex CLI 返回了无法读取的用量数据。";
        }
        catch (ArgumentOutOfRangeException)
        {
            return "Codex CLI 返回了无效的重置时间。";
        }
    }

    private static void CloseProcess(Process process)
    {
        process.StandardInput.Close();
        if (process.WaitForExit(500))
            return;

        try
        {
            process.Kill();
        }
        catch (InvalidOperationException)
        {
            if (!process.HasExited)
                throw;
        }

        process.WaitForExit(500);
    }

    private static string DescribeError(RpcError error)
    {
        if (error.Code == -32601)
            return "当前版本的 Codex CLI 不支持此查询。";
        if (!string.IsNullOrEmpty(error.Message) &&
            (error.Message.IndexOf("ChatGPT authentication", StringComparison.OrdinalIgnoreCase) >= 0 ||
                error.Message.IndexOf("not logged in", StringComparison.OrdinalIgnoreCase) >= 0))
            return "请先在 Codex 中使用 ChatGPT 账号登录。";

        return "Codex 查询失败（错误 " + error.Code.ToString(CultureInfo.InvariantCulture) + "）。";
    }

    private static void SetMissingErrors(CodexUsageSnapshot snapshot, bool limitsReceived, bool tokensReceived,
        string error)
    {
        if (!limitsReceived)
            snapshot.LimitsError = error;
        if (!tokensReceived)
            snapshot.TokensError = error;
    }

    private static IReadOnlyList<CodexQuotaWindow> ReadWindows(LimitsResult result)
    {
        var windows = new List<CodexQuotaWindow>();
        if (result.LimitsById != null)
        {
            foreach (var bucket in result.LimitsById.OrderBy(pair => pair.Key != "codex").ThenBy(pair => pair.Key, StringComparer.Ordinal))
                AddWindows(windows, bucket.Value, bucket.Key);
        }
        if (windows.Count == 0)
            AddWindows(windows, result.Limits, "codex");
        return windows;
    }

    private static void AddWindows(List<CodexQuotaWindow> windows, RateLimits limits, string fallbackId)
    {
        if (limits == null)
            return;

        string id = limits.Id ?? fallbackId;
        if (limits.Primary != null)
            windows.Add(ToWindow(id, limits.Name, limits.Primary, false));
        if (limits.Secondary != null)
            windows.Add(ToWindow(id, limits.Name, limits.Secondary, true));
    }

    private static CodexQuotaWindow ToWindow(string id, string name, RateWindow window, bool isSecondary)
    {
        return new CodexQuotaWindow
        {
            LimitId = id,
            LimitName = name,
            IsSecondary = isSecondary,
            UsedPercent = window.UsedPercent,
            WindowDurationMins = window.DurationMins,
            ResetsAt = window.ResetsAt.HasValue
                ? (DateTimeOffset?)DateTimeOffset.FromUnixTimeSeconds(window.ResetsAt.Value) : null
        };
    }

    [DataContract]
    private sealed class RpcHeader
    {
        [DataMember(Name = "id")] public int? Id { get; set; }
        [DataMember(Name = "error")] public RpcError Error { get; set; }
    }

    [DataContract]
    private sealed class RpcResult<T>
    {
        [DataMember(Name = "result")] public T Result { get; set; }
    }

    [DataContract]
    private sealed class RpcError
    {
        [DataMember(Name = "code")] public int Code { get; set; }
        [DataMember(Name = "message")] public string Message { get; set; }
    }

    [DataContract]
    private sealed class LimitsResult
    {
        [DataMember(Name = "accountId")] public string AccountId { get; set; }
        [DataMember(Name = "rateLimits")] public RateLimits Limits { get; set; }
        [DataMember(Name = "rateLimitsByLimitId")] public Dictionary<string, RateLimits> LimitsById { get; set; }
    }

    [DataContract]
    private sealed class SessionList
    {
        [DataMember(Name = "activeSessionId")] public string ActiveSessionId { get; set; }
        [DataMember(Name = "sessions")] public AccountSession[] Sessions { get; set; }
    }

    [DataContract]
    private sealed class AccountSession
    {
        [DataMember(Name = "sessionId")] public string SessionId { get; set; }
        [DataMember(Name = "userId")] public string UserId { get; set; }
        [DataMember(Name = "selectedWorkspaceAccountId")] public string WorkspaceId { get; set; }
    }

    [DataContract]
    private sealed class TokensResult
    {
        [DataMember(Name = "summary")] public TokenSummary Summary { get; set; }
        [DataMember(Name = "dailyUsageBuckets")] public CodexDailyUsage[] Days { get; set; }
    }

    [DataContract]
    private sealed class RateLimits
    {
        [DataMember(Name = "limitId")] public string Id { get; set; }
        [DataMember(Name = "limitName")] public string Name { get; set; }
        [DataMember(Name = "planType")] public string PlanType { get; set; }
        [DataMember(Name = "primary")] public RateWindow Primary { get; set; }
        [DataMember(Name = "secondary")] public RateWindow Secondary { get; set; }
    }

    [DataContract]
    private sealed class RateWindow
    {
        [DataMember(Name = "usedPercent")] public int? UsedPercent { get; set; }
        [DataMember(Name = "windowDurationMins")] public int? DurationMins { get; set; }
        [DataMember(Name = "resetsAt")] public long? ResetsAt { get; set; }
    }

    [DataContract]
    private sealed class TokenSummary
    {
        [DataMember(Name = "lifetimeTokens")] public long? LifetimeTokens { get; set; }
        [DataMember(Name = "peakDailyTokens")] public long? PeakDailyTokens { get; set; }
    }
}
