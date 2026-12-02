using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

internal static class QuotaCountdownCli
{
    private const string ExecArguments = "-a never exec --ignore-user-config --ignore-rules --ephemeral " +
        "--skip-git-repo-check --sandbox read-only --disable shell_tool --disable hooks --disable plugins " +
        "-c project_doc_max_bytes=0 -c web_search=disabled -c model_reasoning_effort=low " +
        "-c model_provider=openai -c openai_base_url=https://chatgpt.com/backend-api/codex " +
        "\"Reply with OK only. Do not use tools.\"";

    internal static int Run(QuotaSample previous, QuotaSample detected)
    {
        var fresh = QuotaResetDetection.Sample(CancellationToken.None);
        CheckBeforeSend(previous, detected, fresh);
        string directory = Path.Combine(Path.GetTempPath(), "CodexResetMonitor-" + Guid.NewGuid().ToString("N"));
        string work = Path.Combine(directory, "work");
        string script = Path.Combine(directory, "run.cmd");
        string result = Path.Combine(directory, "exit-code.txt");
        Directory.CreateDirectory(work);
        try
        {
            // conhost's exit code describes the window host. Capture the CLI's own code before cmd exits.
            File.WriteAllText(script, "@echo off\r\ntitle Codex\r\n\"%CODEX_RESET_MONITOR_CLI%\" " +
                ExecArguments + "\r\n>\"%~dp0exit-code.txt\" echo %errorlevel%\r\n", Encoding.ASCII);
            var start = CodexUsageClient.CreateStartInfo(ExecArguments, null);
            // Keep the model request on the ChatGPT subscription endpoint, including if login changes.
            start.EnvironmentVariables.Remove("OPENAI_API_KEY");
            start.EnvironmentVariables.Remove("CODEX_API_KEY");
            start.EnvironmentVariables.Remove("CODEX_ACCESS_TOKEN");
            start.EnvironmentVariables.Remove("OPENAI_BASE_URL");
            start.EnvironmentVariables.Remove("CODEX_THREAD_ID");
            start.EnvironmentVariables.Remove("CODEX_SESSION_ID");
            start.EnvironmentVariables.Remove("CODEX_APP_TOOLS_PIPE_PATH");
            start.EnvironmentVariables.Remove("ERRORLEVEL");
            start.EnvironmentVariables["CODEX_RESET_MONITOR_CLI"] = start.FileName;
            start.EnvironmentVariables["CODEX_RESET_MONITOR_SCRIPT"] = script;
            start.FileName = Path.Combine(Environment.SystemDirectory, "conhost.exe");
            start.Arguments = "\"" + Path.Combine(Environment.SystemDirectory, "cmd.exe") +
                "\" /d /v:off /s /c \"\"%CODEX_RESET_MONITOR_SCRIPT%\"\"";
            start.WorkingDirectory = work;
            start.WindowStyle = ProcessWindowStyle.Normal;
            start.CreateNoWindow = false;
            using (var child = Process.Start(start))
            {
                child.WaitForExit();
                int exitCode;
                if (!File.Exists(result) || !int.TryParse(File.ReadAllText(result).Trim(),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out exitCode))
                    throw new InvalidOperationException("CLI 窗口提前关闭或未返回退出码");
                return exitCode;
            }
        }
        finally
        {
            File.Delete(script);
            File.Delete(result);
            if (!Directory.EnumerateFileSystemEntries(work).Any()) Directory.Delete(work);
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
    }

    internal static void CheckBeforeSend(QuotaSample previous, QuotaSample detected, QuotaSample fresh)
    {
        if (fresh.Error != null)
            throw new InvalidOperationException("无法复核当前账号额度：" + fresh.Error);
        if (string.IsNullOrEmpty(detected.AccountKey) || detected.AccountKey != fresh.AccountKey ||
            detected.PlanType != fresh.PlanType)
            throw new InvalidOperationException("当前登录账号、工作区或套餐已变更，已跳过本次消息");

        // A different window can become full between the triggering poll and this final read.
        var triggeringBaseline = new QuotaSample
        {
            AccountKey = previous.AccountKey,
            PlanType = previous.PlanType,
            SampledAt = previous.SampledAt,
            Windows = previous.Windows.Where(old => detected.Windows.Any(window => window.UsedPercent == 0 &&
                window.LimitId == old.LimitId && window.IsSecondary == old.IsSecondary &&
                window.DurationMinutes == old.DurationMinutes)).ToList()
        };
        if (!QuotaFullDetection.ShouldSend(triggeringBaseline, fresh))
            throw new InvalidOperationException("刚回满的窗口已被使用、其他窗口受限或数据已变化，已跳过本次消息");
    }
}
