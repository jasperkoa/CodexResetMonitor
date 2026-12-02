using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class CodexResetMonitor : ApplicationContext
{
    private const string AppName = "Codex 额度监测";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "CodexResetMonitor";
    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), RunName, "state.json");
    private readonly CancellationTokenSource stopping = new CancellationTokenSource();
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private readonly ResetPopupQueue popups = new ResetPopupQueue();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly MonitorWindow commands;
    private readonly string sshHost = ResetAnnouncements.GetConfiguredSshHost();
    private ResetMonitorState state;
    private Form statusWindow;
    private RichTextBox statusText;
    private string quotaStatus, feedStatus;
    private bool readingQuota, readingFeed;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string mode = args.Length == 1 ? args[0] : "";
            if (args.Length > 1 || (args.Length == 1 && mode != "--stop" && mode != "--enable-ssh" && mode != "--enable-countdown"))
                throw new ArgumentException("支持的启动选项为 --stop、--enable-ssh 或 --enable-countdown。");
            if (mode == "--stop")
            {
                MonitorWindow.Send(MonitorWindow.Stop);
                return 0;
            }
            bool first;
            using (var mutex = new Mutex(true, @"Local\CodexResetMonitor", out first))
            {
                if (!first)
                {
                    int command = MonitorWindow.ShowStatus;
                    if (mode == "--enable-countdown") command = MonitorWindow.EnableCountdown;
                    if (mode == "--enable-ssh") command = MonitorWindow.EnableSsh;
                    MonitorWindow.Send(command);
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var monitor = new CodexResetMonitor(mode))
                    Application.Run(monitor);
            }
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private CodexResetMonitor(string mode)
    {
        state = ResetMonitorState.Load(StatePath);
        if (mode == "--enable-ssh")
            state.PreferSsh = true;
        if (mode == "--enable-countdown")
            state.SetCountdownEnabled(true);
        state.Save(StatePath);
        commands = new MonitorWindow(OpenStatus, ExitThread, () => SetCountdownEnabled(true), () => SetSshPreference(true));
        menu.Items.Add("监测状态与记录", null, (s, e) => OpenStatus());
        menu.Items.Add("立即检查", null, (s, e) => Check());
        menu.Items.Add(new ToolStripSeparator());
        var ssh = new ToolStripMenuItem("公告优先经 SSH 获取（Windows 备用）") {
            Enabled = sshHost != null,
            ToolTipText = "使用前请设置用户环境变量 " + ResetAnnouncements.SshHostVariable + " 并重启监测器。"
        };
        menu.Opening += (s, e) => ssh.Checked = sshHost != null && state.PreferSsh;
        ssh.Click += (s, e) => SetSshPreference(!state.PreferSsh);
        menu.Items.Add(ssh);
        var countdown = new ToolStripMenuItem("额度回满时发一条 Codex 消息");
        menu.Opening += (s, e) => countdown.Checked = state.CountdownEnabled;
        countdown.Click += (s, e) => SetCountdownEnabled(!state.CountdownEnabled);
        menu.Items.Add(countdown);
        var login = new ToolStripMenuItem("登录 Windows 时启动");
        menu.Opening += (s, e) => login.Checked = IsStartupEnabled();
        login.Click += (s, e) => ChangeOption(() => {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (IsStartupEnabled())
                    key.DeleteValue(RunName, false);
                else
                    key.SetValue(RunName, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
            }
        });
        menu.Items.Add(login);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出监测", null, (s, e) => ExitThread());
        tray.Icon = SystemIcons.Information;
        tray.Text = AppName;
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (s, e) => OpenStatus();
        tray.Visible = true;
        foreach (var notice in state.PendingForecasts)
            ShowForecast(notice);
        timer.Interval = 200;
        timer.Tick += (s, e) => { timer.Interval = 5 * 60 * 1000; Check(); };
        timer.Start();
    }

    private static bool IsStartupEnabled()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && String.Equals(key.GetValue(RunName) as string,
                "\"" + Application.ExecutablePath + "\"", StringComparison.OrdinalIgnoreCase);
    }

    private static void ChangeOption(Action action)
    {
        try { action(); }
        catch (Exception error) { MessageBox.Show(error.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void Commit(ResetMonitorState next)
    {
        next.Save(StatePath);
        state = next;
    }

    private void SetCountdownEnabled(bool enabled)
    {
        if (state.CountdownEnabled == enabled) return;
        ChangeOption(() => {
            var next = state.Next();
            next.SetCountdownEnabled(enabled);
            Commit(next);
            if (enabled && !readingQuota) ReadQuota();
            RefreshStatus();
        });
    }

    private void Check()
    {
        if (!readingQuota) ReadQuota();
        if (!readingFeed) ReadFeed();
        RefreshStatus();
    }

    private async void ReadQuota()
    {
        readingQuota = true;
        try
        {
            var sample = await Task.Run(() => QuotaResetDetection.Sample(stopping.Token));
            if (stopping.IsCancellationRequested) return;
            var notices = new List<ResetMonitorNotice>();
            if (sample.Error == null && state.Quota != null && state.Quota.Error == null)
            {
                var changes = QuotaResetDetection.Compare(state.Quota, sample);
                if (changes.Count > 0)
                {
                    string message = String.Join(Environment.NewLine, changes.Select(c =>
                        WindowLabel(c.LimitId, c.DurationMinutes, c.IsSecondary) + "剩余 " +
                        (100 - c.PreviousUsedPercent) + "% → " + (100 - c.CurrentUsedPercent) + "%"));
                    notices.Add(new ResetMonitorNotice { Time = sample.SampledAt, Title = "账号额度提前恢复", Message = message });
                }
            }
            var next = state.Next();
            var previousCountdown = next.CountdownBaseline;
            bool send = next.ObserveQuota(sample);
            Deliver(next, notices);
            quotaStatus = null;
            if (send) RunCountdown(previousCountdown, sample);
        }
        catch (OperationCanceledException) { if (!stopping.IsCancellationRequested) quotaStatus = "本轮查询取消。"; }
        catch (Exception error) { quotaStatus = "未完成检查：" + error.Message; }
        finally { readingQuota = false; RefreshStatus(); }
    }

    private async void RunCountdown(QuotaSample previous, QuotaSample sample)
    {
        string result;
        bool success = false;
        try
        {
            int code = await Task.Run(() => QuotaCountdownCli.Run(previous, sample));
            success = code == 0;
            result = success ? "CLI 已完成一条消息。预计刷新时间见上方最新额度。"
                : "CLI 退出码 " + code + "，未确认消息成功。本次满额不会自动补发。";
        }
        catch (Exception error)
        {
            result = "CLI 未确认发送成功：" + error.Message + "。本次满额不会自动补发。";
        }
        if (stopping.IsCancellationRequested || state.CountdownAttemptAt != sample.SampledAt) return;
        try
        {
            var next = state.Next();
            next.CountdownResult = result;
            Commit(next);
            if (!success) popups.Enqueue("满额消息未确认", result, null);
            if (success && !readingQuota) ReadQuota();
        }
        catch (Exception error) { quotaStatus = "保存满额消息结果失败：" + error.Message; }
        RefreshStatus();
    }

    private void SetSshPreference(bool enabled)
    {
        if (enabled == state.PreferSsh) return;
        ChangeOption(() => {
            var next = state.Next();
            next.PreferSsh = enabled;
            Commit(next);
            if (!readingFeed) ReadFeed();
        });
    }

    private async void ReadFeed()
    {
        readingFeed = true;
        bool preferSsh = state.PreferSsh;
        try
        {
            var result = await Task.Run(() => ResetAnnouncements.Fetch(stopping.Token, preferSsh ? sshHost : null));
            if (stopping.IsCancellationRequested || state.PreferSsh != preferSsh) return;
            var next = state.Next();
            var now = DateTimeOffset.UtcNow;
            var notices = new List<ResetMonitorNotice>();
            next.ForecastCheckedAt = now.ToUnixTimeSeconds();
            if (result.Error == null)
            {
                notices = next.NewForecasts(result.Announcements, now);
                var latest = result.Announcements.OrderByDescending(a => a.PostedAt).FirstOrDefault();
                next.ForecastStatus = result.Source + " · " + (latest == null ? "当前无待执行预告" :
                    "待执行预告" + Environment.NewLine + latest.DisplayMessage() + Environment.NewLine + latest.Url);
            }
            else next.ForecastStatus = "本轮未取得最新公告：" + result.Error;
            Deliver(next, notices);
            feedStatus = null;
        }
        catch (OperationCanceledException) { if (!stopping.IsCancellationRequested) feedStatus = "本轮查询取消。"; }
        catch (Exception error) { feedStatus = "未完成检查：" + error.Message; }
        finally
        {
            readingFeed = false;
            RefreshStatus();
            if (!stopping.IsCancellationRequested && state.PreferSsh != preferSsh) ReadFeed();
        }
    }

    private void Deliver(ResetMonitorState next, List<ResetMonitorNotice> notices)
    {
        next.Record(notices, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Commit(next);
        foreach (var notice in notices)
        {
            if (notice.PostId != null) ShowForecast(notice);
            else popups.Enqueue(notice.Title, notice.DisplayMessage(), notice.Url);
        }
    }

    private void ShowForecast(ResetMonitorNotice notice)
    {
        popups.EnqueueForecast(notice.Title, notice.DisplayMessage(), notice.Url, () => {
            var next = state.Next();
            next.AcknowledgeForecast(notice.PostId);
            try { Commit(next); }
            catch (Exception error)
            {
                MessageBox.Show("确认未保存，请再点一次「我知道了」。" + Environment.NewLine + error.Message,
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            RefreshStatus();
            return true;
        });
    }

    private static string WindowLabel(string id, int? duration, bool secondary)
    {
        string label;
        switch (duration)
        {
            case 300: label = "5 小时额度"; break;
            case 10080: label = "周额度"; break;
            default: label = duration.HasValue ? duration + " 分钟额度" : (secondary ? "次额度" : "主额度"); break;
        }
        return String.IsNullOrEmpty(id) || id == "codex" ? label : id + " " + label;
    }

    private static string LocalTime(long time)
    {
        return DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime().ToString("MM-dd HH:mm:ss");
    }

    private void OpenStatus()
    {
        if (statusWindow == null || statusWindow.IsDisposed)
        {
            statusWindow = new Form {
                Text = AppName, Icon = tray.Icon, StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(590, 400), MinimumSize = new Size(430, 270),
                AutoScaleMode = AutoScaleMode.Dpi
            };
            statusText = new RichTextBox { ReadOnly = true, Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None, BackColor = SystemColors.Window, ScrollBars = RichTextBoxScrollBars.Vertical,
                Font = SystemFonts.MessageBoxFont };
            statusText.LinkClicked += (s, e) => {
                Uri link;
                if (Uri.TryCreate(e.LinkText, UriKind.Absolute, out link) && link.Scheme == Uri.UriSchemeHttps &&
                    (link.Host == "x.com" || link.Host == "codex-resets.com"))
                    ChangeOption(() => { using (Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })) { } });
            };
            statusWindow.Padding = new Padding(16);
            statusWindow.BackColor = SystemColors.Window;
            statusWindow.Controls.Add(statusText);
        }
        RefreshStatus();
        statusWindow.Show();
        if (statusWindow.WindowState == FormWindowState.Minimized) statusWindow.WindowState = FormWindowState.Normal;
        statusWindow.Activate();
    }

    private void RefreshStatus()
    {
        if (stopping.IsCancellationRequested || statusWindow == null || statusWindow.IsDisposed) return;
        var view = new StringBuilder();
        var quota = state.Quota;
        view.AppendLine("当前 Codex 账号" + (readingQuota ? " · 检查中" : ""));
        if (quota != null) view.AppendLine("上次采样 " + LocalTime(quota.SampledAt));
        if (quotaStatus != null || quota == null || quota.Error != null)
            view.AppendLine(quotaStatus ?? (quota == null ? "等待首次采样" : quota.Error));
        else
        {
            if (quota.Windows.Count == 0) view.AppendLine("此次查询没有返回额度窗口。");
            foreach (var window in quota.Windows)
                view.AppendLine(WindowLabel(window.LimitId, window.DurationMinutes, window.IsSecondary) +
                    (window.UsedPercent.HasValue ? "剩余 " + (100 - window.UsedPercent.Value) + "%" : "用量未返回") +
                    (window.ResetsAt.HasValue ? "　预计刷新 " + LocalTime(window.ResetsAt.Value) : ""));
        }
        view.AppendLine("满额自动发消息　" + (state.CountdownEnabled ? "开启" : "关闭"));
        if (state.CountdownAttemptAt > 0)
            view.AppendLine("上次满额触发 " + LocalTime(state.CountdownAttemptAt) + "　" + state.CountdownResult);
        view.AppendLine().AppendLine("Tibo 重置预告" + (readingFeed ? " · 检查中" : ""));
        int unread = state.PendingForecasts.Count();
        if (unread > 0) view.AppendLine("待确认预告　" + unread + " 条");
        if (state.ForecastCheckedAt > 0) view.AppendLine("上次检查 " + LocalTime(state.ForecastCheckedAt));
        view.AppendLine(feedStatus ?? state.ForecastStatus ?? "等待首次检查");
        view.AppendLine("公告来源　https://codex-resets.com/");
        view.AppendLine().AppendLine("最近提醒");
        if (state.History.Count == 0) view.AppendLine("暂无提醒");
        foreach (var n in state.History.OrderByDescending(n => n.Time).Take(20))
        {
            view.AppendLine(n.PostId == null ? LocalTime(n.Time) + "　" + n.Title : n.Title).AppendLine(n.DisplayMessage());
            if (n.Url != null) view.AppendLine(n.Url);
        }
        statusText.Text = view.ToString();
    }

    protected override void ExitThreadCore()
    {
        stopping.Cancel();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stopping.Cancel();
            timer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            popups.Dispose();
            if (statusWindow != null) statusWindow.Dispose();
            commands.DestroyHandle();
        }
        base.Dispose(disposing);
    }

    private sealed class MonitorWindow : NativeWindow
    {
        internal const int ShowStatus = 0x8001, Stop = 0x8002, EnableCountdown = 0x8003, EnableSsh = 0x8004;
        private const string Caption = "CodexResetMonitor.Command";
        private readonly Action show, stop, enableCountdown, enableSsh;

        internal MonitorWindow(Action show, Action stop, Action enableCountdown, Action enableSsh)
        {
            this.show = show;
            this.stop = stop;
            this.enableCountdown = enableCountdown;
            this.enableSsh = enableSsh;
            CreateHandle(new CreateParams { Caption = Caption });
        }

        internal static void Send(int message)
        {
            var handle = FindWindow(null, Caption);
            if (handle != IntPtr.Zero) PostMessage(handle, message, IntPtr.Zero, IntPtr.Zero);
        }

        protected override void WndProc(ref Message msg)
        {
            if (msg.Msg == ShowStatus) show();
            else if (msg.Msg == Stop) stop();
            else if (msg.Msg == EnableCountdown) enableCountdown();
            else if (msg.Msg == EnableSsh) enableSsh();
            else base.WndProc(ref msg);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string caption);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr handle, int msg, IntPtr wParam, IntPtr lParam);
    }
}
