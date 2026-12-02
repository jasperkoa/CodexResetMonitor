using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

internal sealed class ResetPopupQueue : IDisposable
{
    private readonly PopupQueue notifications = new PopupQueue();
    private readonly PopupQueue forecasts = new PopupQueue();

    internal void Enqueue(string title, string message, string url)
    {
        notifications.Enqueue(() => new ResetPopup(title, message, url, null));
    }

    internal void EnqueueForecast(string title, string message, string url, Func<bool> acknowledge)
    {
        forecasts.Enqueue(() => new ResetPopup(title, message, url, acknowledge));
    }

    public void Dispose()
    {
        forecasts.Dispose();
        notifications.Dispose();
    }

    private sealed class PopupQueue : IDisposable
    {
        private readonly Queue<Func<ResetPopup>> pending = new Queue<Func<ResetPopup>>();
        private ResetPopup active;

        internal void Enqueue(Func<ResetPopup> create)
        {
            pending.Enqueue(create);
            if (active == null) ShowNext();
        }

        private void ShowNext()
        {
            if (pending.Count == 0) return;
            active = pending.Dequeue()();
            active.FormClosed += PopupClosed;
            active.Show();
        }

        private void PopupClosed(object sender, FormClosedEventArgs e)
        {
            active = null;
            if (e.CloseReason == CloseReason.UserClosing) ShowNext();
        }

        public void Dispose()
        {
            pending.Clear();
            if (active == null) return;
            active.FormClosed -= PopupClosed;
            active.Dispose();
            active = null;
        }
    }
}

internal sealed class ResetPopup : Form
{
    private readonly Timer lifetime;
    private readonly Func<bool> acknowledge;
    private bool acknowledged;
    private readonly Label heading;
    private readonly Label body;
    private readonly LinkLabel close;
    private readonly LinkLabel source;
    private readonly Panel accent;
    private readonly Font headingFont;

    internal ResetPopup(string title, string message, string url, Func<bool> acknowledge)
    {
        this.acknowledge = acknowledge;
        Text = title;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        Font = SystemFonts.MessageBoxFont;
        headingFont = new Font(Font.FontFamily, Font.Size + 1, FontStyle.Bold);

        heading = new Label { Text = title, Font = headingFont, AutoEllipsis = true, UseMnemonic = false };
        body = new Label { Text = message, AutoEllipsis = true, UseMnemonic = false };
        close = MakeLink(acknowledge == null ? "关闭" : "我知道了");
        close.LinkClicked += delegate
        {
            if (acknowledge != null)
            {
                acknowledged = acknowledge();
                if (!acknowledged) return;
            }
            Close();
        };
        accent = new Panel { BackColor = SystemColors.Highlight };
        Controls.AddRange(new Control[] { heading, body, close, accent });

        Uri link;
        if (Uri.TryCreate(url, UriKind.Absolute, out link) && link.Scheme == Uri.UriSchemeHttps &&
            (link.Host == "x.com" || link.Host == "twitter.com"))
        {
            source = MakeLink("查看 Tibo 原帖");
            source.LinkClicked += delegate
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })) { }
                }
                catch (Win32Exception)
                {
                    source.Text = "无法打开默认浏览器";
                }
            };
            Controls.Add(source);
        }

        if (acknowledge == null)
        {
            lifetime = new Timer { Interval = 20000 };
            lifetime.Tick += delegate { Close(); };
        }
        Location = Screen.FromPoint(Cursor.Position).WorkingArea.Location;
    }

    private static LinkLabel MakeLink(string caption)
    {
        return new LinkLabel { Text = caption, LinkColor = SystemColors.HotTrack, TabStop = false,
            LinkBehavior = LinkBehavior.HoverUnderline, UseMnemonic = false };
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromPoint(Location).WorkingArea;
        using (var graphics = CreateGraphics())
        {
            // The handle already belongs to the target monitor, so measurements use its DPI.
            float scale = graphics.DpiX / 96f;
            int pad = (int)Math.Round(16 * scale);
            int gap = pad / 2;
            int width = Math.Min((int)Math.Round(400 * scale), area.Width - 2 * gap);
            int textWidth = width - 2 * pad;
            var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            int closeWidth = TextRenderer.MeasureText(graphics, close.Text, Font).Width;
            int headingWidth = textWidth - closeWidth - gap;
            int headingHeight = TextRenderer.MeasureText(graphics, heading.Text, headingFont,
                new Size(headingWidth, int.MaxValue), flags).Height + 2;
            int linkHeight = TextRenderer.MeasureText(graphics, close.Text, Font).Height + 2;

            heading.SetBounds(pad, pad, headingWidth, headingHeight);
            close.SetBounds(width - pad - closeWidth, pad, closeWidth, linkHeight);
            int bodyTop = Math.Max(heading.Bottom, close.Bottom) + gap;
            int footer = pad + (source == null ? 0 : gap + linkHeight);
            int available = Math.Max(linkHeight, area.Height / 2 - 2 * gap - bodyTop - footer);
            int bodyHeight = Math.Min(available, TextRenderer.MeasureText(graphics, body.Text, Font,
                new Size(textWidth, int.MaxValue), flags).Height + 2);
            body.SetBounds(pad, bodyTop, textWidth, bodyHeight);
            int bottom = body.Bottom;
            if (source != null)
            {
                source.SetBounds(pad, bottom + gap, textWidth, linkHeight);
                bottom = source.Bottom;
            }

            ClientSize = new Size(width, bottom + pad);
            accent.SetBounds(0, 0, Math.Max(2, pad / 4), Height);
            int top = acknowledge == null ? area.Bottom - Height - gap : area.Top + gap;
            Location = new Point(area.Right - Width - gap, top);
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            const int wsExNoActivate = 0x08000000, wsExToolWindow = 0x80;
            var parameters = base.CreateParams;
            parameters.ExStyle |= wsExNoActivate | wsExToolWindow;
            return parameters;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (lifetime != null) lifetime.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (acknowledge != null && !acknowledged && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        ControlPaint.DrawBorder(e.Graphics, ClientRectangle, SystemColors.ControlDark, ButtonBorderStyle.Solid);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (lifetime != null) lifetime.Dispose();
            headingFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
