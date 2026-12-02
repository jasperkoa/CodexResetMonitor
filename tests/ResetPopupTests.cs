using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal static class ResetPopupTests
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devmode, uint flags,
        uint access, IntPtr security);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    private static ResetPopup Find(string title)
    {
        return Application.OpenForms.OfType<ResetPopup>().SingleOrDefault(form => form.Text == title);
    }

    private static void Confirm(ResetPopup popup)
    {
        var link = popup.Controls.OfType<LinkLabel>().Single(control => control.Text == "我知道了");
        typeof(LinkLabel).GetMethod("OnLinkClicked", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(link, new object[] { new LinkLabelLinkClickedEventArgs(link.Links[0]) });
        Application.DoEvents();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Run()
    {
        using (var queue = new ResetPopupQueue())
        {
            bool canSave = false;
            int attempts = 0;
            queue.EnqueueForecast("Forecast 1", "Test forecast", "https://x.com/thsottiaux/status/1", () => {
                attempts++;
                return canSave;
            });
            queue.EnqueueForecast("Forecast 2", "Pending forecast", null, () => {
                throw new InvalidOperationException("Disposing confirmed an unread forecast.");
            });
            queue.Enqueue("Quota", "Quota recovered", null);
            var first = Find("Forecast 1");
            var quota = Find("Quota");
            Check(first != null && quota != null && first.TopMost, "Both channels must be visible.");
            Check(!first.Bounds.IntersectsWith(quota.Bounds), "Popup bounds overlap.");
            first.Close();
            Check(first.Visible && attempts == 0, "A generic close dismissed the forecast.");
            Confirm(first);
            Check(first.Visible && attempts == 1 && Find("Forecast 2") == null, "Failed save dismissed forecast.");

            var elapsed = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
            while ((elapsed.ElapsedMilliseconds < 21000 || Find("Quota") != null) && elapsed.ElapsedMilliseconds < 27000);
            Check(Find("Quota") == null && first.Visible && attempts == 1, "Incorrect automatic dismissal.");
            canSave = true;
            Confirm(first);
            Check(Find("Forecast 1") == null && Find("Forecast 2") != null && attempts == 2,
                "Successful acknowledgement must advance exactly one forecast.");
        }
    }

    private static void RunOnTestDesktop()
    {
        // Never switch the user's input desktop or show a window there, even if setup fails.
        IntPtr desktop = CreateDesktop("CodexResetPopupTest-" + Guid.NewGuid().ToString("N"), IntPtr.Zero,
            IntPtr.Zero, 0, 0x01ff, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        try
        {
            Exception failure = null;
            var thread = new Thread(() => {
                try
                {
                    if (!SetThreadDesktop(desktop)) throw new Win32Exception();
                    Run();
                }
                catch (Exception error) { failure = error; }
            });
            thread.Start();
            thread.Join();
            if (failure != null) throw new InvalidOperationException("Popup test failed (" +
                failure.GetType().Name + "): " + failure.Message);
        }
        finally { CloseDesktop(desktop); }
    }

    public static int Main()
    {
        try { RunOnTestDesktop(); }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
        Console.WriteLine("Forecast acknowledgement and independent notification lifetime passed.");
        return 0;
    }
}
