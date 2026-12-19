using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--check"))
        {
            Quotas.Check();
            TraySettings.Check();
            Tray.CheckTooltip();
            Console.WriteLine("Quota parser and settings checks passed.");
            return;
        }
        if (args.Contains("--live"))
        {
            var readings = Task.WhenAll(Enumerable.Range(0, Quotas.Names.Length).Select(Quotas.Fetch)).GetAwaiter().GetResult();
            for (int i = 0; i < readings.Length; i++)
            {
                var reading = readings[i];
                Console.WriteLine(Quotas.Names[i] + " | " + reading.Limits.Count + " quota windows | " + reading.Detail);
                foreach (var limit in reading.Limits)
                    Console.WriteLine("  " + limit.Name + "  " + limit.Remaining.ToString("0.#") + "% left  " + limit.Reset);
            }
            return;
        }
        bool first;
        using (var instance = new Mutex(true, @"Local\UsageShow.Tray", out first))
        {
            if (!first) return;
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var app = new Tray(TraySettings.Load(), args.Contains("--show")))
                Application.Run(app);
        }
    }
}

sealed class TraySettings
{
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsageShow", "settings.json");
    const string DefaultJson = "{\r\n  \"providers\": [\"codex\", \"zai\", \"muse\", \"antigravity\", \"cursor\", \"devin\"],\r\n  \"refreshMinutes\": 3\r\n}\r\n";
    public readonly int[] Providers;
    public readonly TimeSpan RefreshInterval;

    TraySettings(int[] providers, int minutes)
    {
        Providers = providers.Length > 0 ? providers : Enumerable.Range(0, Quotas.Names.Length).ToArray();
        RefreshInterval = TimeSpan.FromMinutes(minutes >= 1 && minutes <= 60 ? minutes : 3);
    }

    public bool RefreshDue(DateTimeOffset last, DateTimeOffset now)
    {
        return now < last || now - last >= RefreshInterval;
    }

    public static TraySettings Load()
    {
        try { if (File.Exists(FilePath)) return Parse(File.ReadAllText(FilePath)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return Parse(DefaultJson);
    }

    static TraySettings Parse(string json)
    {
        var data = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
        object raw;
        var ids = data != null && data.TryGetValue("providers", out raw) ? raw as object[] : null;
        var providers = (ids ?? new object[0]).OfType<string>()
            .Select(id => Array.FindIndex(Quotas.Ids, known => string.Equals(id, known, StringComparison.OrdinalIgnoreCase)))
            .Where(index => index >= 0).Distinct().ToArray();
        int minutes = data != null && data.TryGetValue("refreshMinutes", out raw) && raw is int ? (int)raw : 3;
        return new TraySettings(providers, minutes);
    }

    public static void Open()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            if (!File.Exists(FilePath))
            {
                using (var writer = new StreamWriter(new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write)))
                    writer.Write(DefaultJson);
            }
            Process.Start("notepad.exe", "\"" + FilePath + "\"");
        }
        catch (Exception)
        {
            MessageBox.Show("Could not open " + FilePath, "Usage Show", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public static void Check()
    {
        var custom = Parse(@"{""providers"":[""ZAI"",""codex"",""zai"",""unknown""],""refreshMinutes"":10}");
        var fallback = Parse(@"{""providers"":[],""refreshMinutes"":0}");
        var last = DateTimeOffset.UtcNow;
        if (custom.RefreshDue(last, last.AddMinutes(1)) || !custom.RefreshDue(last, last.AddMinutes(10)) ||
            !custom.RefreshDue(DateTimeOffset.MinValue, last) || !custom.RefreshDue(last, last.AddMinutes(-1)))
            throw new InvalidOperationException("Refresh interval check failed.");
        if (!custom.Providers.SequenceEqual(new[] { 1, 0 }) || custom.RefreshInterval.TotalMinutes != 10 ||
            fallback.Providers.Length != Quotas.Names.Length || fallback.RefreshInterval.TotalMinutes != 3)
            throw new InvalidOperationException("Tray settings check failed.");
    }
}

sealed class Tray : ApplicationContext
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

    readonly NotifyIcon icon;
    readonly Icon artwork;
    readonly ContextMenuStrip menu;
    readonly TraySettings settings;
    readonly QuotaWindow window;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 3000 };
    readonly Reading[] readings = new Reading[Quotas.Names.Length];
    DateTimeOffset nextReset = DateTimeOffset.MaxValue;
    bool refreshing;
    bool exiting;
    DateTimeOffset lastRefresh = DateTimeOffset.MinValue;

    public Tray(TraySettings settings, bool show)
    {
        this.settings = settings;
        window = new QuotaWindow(settings.Providers);
        artwork = MakeIcon();
        menu = new ContextMenuStrip();
        menu.Items.Add("Show limits", null, (sender, e) => Show());
        menu.Items.Add("Refresh", null, (sender, e) => Show(true));
        menu.Items.Add("Edit settings", null, (sender, e) => TraySettings.Open());
        menu.Items.Add("Exit", null, (sender, e) => ExitThread());
        icon = new NotifyIcon { Icon = artwork, Text = "Usage Show", ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (sender, e) => { if (e.Button == MouseButtons.Left) Show(); };
        icon.MouseMove += (sender, e) =>
        {
            if (!exiting && DateTimeOffset.Now >= nextReset) UpdateTooltip();
        };
        window.RefreshRequested += (sender, e) => Refresh();
        timer.Tick += (sender, e) => { if (window.Visible) RefreshIfDue(); };
        window.VisibleChanged += (sender, e) => timer.Enabled = window.Visible && !exiting;
        if (show) Show();
    }

    void Show(bool forceRefresh = false)
    {
        if (exiting) return;
        window.Open();
        if (forceRefresh) Refresh();
        else RefreshIfDue();
    }

    void RefreshIfDue()
    {
        if (settings.RefreshDue(lastRefresh, DateTimeOffset.Now)) Refresh();
        else window.UpdateStatus(lastRefresh, refreshing);
    }

    async void Refresh()
    {
        if (refreshing || exiting) return;
        refreshing = true;
        window.UpdateStatus(lastRefresh, true);
        await Task.WhenAll(settings.Providers.Select(UpdateProvider));
        if (exiting) return;
        lastRefresh = DateTimeOffset.Now;
        refreshing = false;
        window.UpdateStatus(lastRefresh, false);
        UpdateTooltip();
    }

    void UpdateTooltip()
    {
        var now = DateTimeOffset.Now;
        var names = new[] { "Codex", "GLM", "Muse", "AG", "Cursor", "Devin" };
        nextReset = DateTimeOffset.MaxValue;
        var summary = new List<string>();
        foreach (var index in settings.Providers)
        {
            DateTimeOffset reset;
            summary.Add(names[index] + " " + TooltipValue(readings[index], now, out reset));
            if (reset < nextReset) nextReset = reset;
        }
        icon.Text = string.Join("\n", summary);
    }

    static string TooltipValue(Reading reading, DateTimeOffset now, out DateTimeOffset reset)
    {
        reset = DateTimeOffset.MaxValue;
        double? lowest = null;
        foreach (var limit in reading.Limits)
        {
            if (limit.Reset.HasValue)
            {
                if (limit.Reset.Value <= now) continue;
                if (limit.Reset.Value < reset) reset = limit.Reset.Value;
            }
            if (!lowest.HasValue || limit.Remaining < lowest.Value) lowest = limit.Remaining;
        }
        return lowest.HasValue ? lowest.Value.ToString("0") + "%" : "—";
    }

    public static void CheckTooltip()
    {
        var now = DateTimeOffset.UtcNow;
        var first = now.AddMinutes(1);
        var second = now.AddMinutes(5);
        var reading = new Reading();
        reading.Add("Weekly", 80, second);
        reading.Add("Daily", 5, first);
        DateTimeOffset reset;
        if (TooltipValue(reading, now, out reset) != "5%" || reset != first ||
            TooltipValue(reading, first, out reset) != "80%" || reset != second ||
            TooltipValue(reading, second, out reset) != "—" || reset != DateTimeOffset.MaxValue)
            throw new InvalidOperationException("Expired tooltip limit.");
        reading.Add("Monthly", 0, null);
        if (TooltipValue(reading, second, out reset) != "0%" || reset != DateTimeOffset.MaxValue)
            throw new InvalidOperationException("Missing undated tooltip limit.");
    }

    async Task UpdateProvider(int index)
    {
        var reading = await Quotas.Fetch(index);
        if (exiting) return;
        readings[index] = reading;
        window.SetReading(index, reading);
    }

    protected override void ExitThreadCore()
    {
        exiting = true;
        timer.Stop();
        icon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            icon.Dispose();
            menu.Dispose();
            window.Dispose();
            artwork.Dispose();
        }
        base.Dispose(disposing);
    }

    static Icon MakeIcon()
    {
        using (var bitmap = new Bitmap(32, 32))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(Color.FromArgb(140, 235, 192)))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.FillEllipse(Brushes.Black, 1, 1, 30, 30);
            graphics.FillRectangle(brush, 7, 17, 4, 6);
            graphics.FillRectangle(brush, 14, 12, 4, 11);
            graphics.FillRectangle(brush, 21, 8, 4, 15);
            var handle = bitmap.GetHicon();
            try { using (var borrowed = Icon.FromHandle(handle)) return (Icon)borrowed.Clone(); }
            finally { DestroyIcon(handle); }
        }
    }
}

sealed class QuotaWindow : Form
{
    readonly Color surface, ink, muted, accent, track;
    readonly Font heading = new Font("Segoe UI", 11, FontStyle.Bold);
    readonly Font strong = new Font("Segoe UI", 9, FontStyle.Bold);
    readonly Font small = new Font("Segoe UI", 9);
    readonly Panel viewport = new Panel { AutoScroll = true, Dock = DockStyle.Fill };
    readonly TableLayoutPanel header = new TableLayoutPanel { ColumnCount = 3, Height = 34, Dock = DockStyle.Top };
    readonly TableLayoutPanel summary = new TableLayoutPanel { ColumnCount = 3, Height = 157, Dock = DockStyle.Top };
    readonly TableLayoutPanel details = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Top };
    readonly Reading[] readings = new Reading[Quotas.Names.Length];
    readonly Label[,] captions = new Label[Quotas.Names.Length, 2];
    readonly Label[,] values = new Label[Quotas.Names.Length, 2];
    readonly Panel[,] meters = new Panel[Quotas.Names.Length, 2];
    readonly Button[] providers = new Button[Quotas.Names.Length];
    readonly int[] enabled;
    readonly Label status;
    readonly Label title;
    readonly Button refresh;
    readonly Button back;
    Rectangle workArea;
    Point anchor;
    int selected = -1;
    public event EventHandler RefreshRequested;

    public QuotaWindow(int[] enabled)
    {
        this.enabled = enabled;
        bool dark = !SystemInformation.HighContrast && Equals(Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1), 0);
        surface = dark ? Color.FromArgb(30, 32, 40) : SystemColors.Window;
        ink = dark ? Color.FromArgb(242, 244, 250) : SystemColors.WindowText;
        muted = dark ? Color.FromArgb(175, 184, 201) : SystemColors.WindowText;
        accent = SystemInformation.HighContrast ? SystemColors.Highlight :
            dark ? Color.FromArgb(129, 227, 184) : Color.FromArgb(24, 113, 81);
        track = dark ? Color.FromArgb(61, 68, 82) : SystemColors.ControlDark;
        var buttonSurface = dark ? Color.FromArgb(44, 49, 60) : SystemColors.Control;

        SuspendLayout();
        Text = "Usage Show";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = surface;
        ForeColor = ink;
        Font = small;
        KeyPreview = true;
        Padding = new Padding(11, 8, 11, 8);
        ClientSize = new Size(306, 228);

        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        back = MakeButton("‹", buttonSurface);
        back.AccessibleName = "Back to all providers";
        back.Width = 27;
        back.Visible = false;
        back.Click += (sender, e) => ShowSummary();
        title = new Label { Text = "Agent limits", AutoEllipsis = true, Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft, Font = heading, Margin = new Padding(2, 0, 0, 0) };
        refresh = MakeButton("Refresh", buttonSurface);
        refresh.Width = 63;
        refresh.Click += (sender, e) => { if (RefreshRequested != null) RefreshRequested(this, EventArgs.Empty); };
        header.Controls.Add(back, 0, 0);
        header.Controls.Add(title, 1, 0);
        header.Controls.Add(refresh, 2, 0);

        summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
        summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
        summary.Height = 42 * enabled.Length;
        for (int row = 0; row < enabled.Length; row++)
        {
            int index = enabled[row];
            int provider = index;
            summary.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / enabled.Length));
            var button = MakeButton(Quotas.Names[index] + "  ›", buttonSurface);
            button.Font = strong;
            button.AccessibleName = Quotas.Names[index] + " quota details";
            button.TextAlign = ContentAlignment.MiddleLeft;
            button.Padding = new Padding(4, 0, 0, 0);
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(0, 2, 5, 4);
            button.Click += (sender, e) => ShowDetails(provider);
            providers[index] = button;
            summary.Controls.Add(button, 0, row);
            for (int column = 0; column < 2; column++)
                summary.Controls.Add(CreateMeter(index, column), column + 1, row);
        }

        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.Visible = false;
        viewport.Controls.Add(details);
        viewport.Controls.Add(summary);
        status = new Label { ForeColor = muted, Dock = DockStyle.Bottom, Height = 20,
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(2, 0, 0, 0) };
        Controls.Add(viewport);
        Controls.Add(status);
        Controls.Add(header);
        ResumeLayout();

        SetStyle(ControlStyles.ResizeRedraw, true);
        Deactivate += (sender, e) => Hide();
        KeyDown += (sender, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            if (selected >= 0) ShowSummary();
            else Hide();
            e.Handled = true;
        };
        foreach (int index in enabled) UpdateSummary(index);
    }

    Button MakeButton(string text, Color background)
    {
        var button = new Button { Text = text, Height = 26, FlatStyle = FlatStyle.Flat, BackColor = background,
            ForeColor = ink, Anchor = AnchorStyles.None, Margin = new Padding(0),
            AccessibleRole = AccessibleRole.PushButton };
        button.FlatAppearance.BorderSize = SystemInformation.HighContrast ? 1 : 0;
        return button;
    }

    Panel CreateMeter(int index, int column)
    {
        var cell = new Panel { Dock = DockStyle.Fill, Margin = new Padding(5, 1, 5, 4) };
        var caption = new Label { Dock = DockStyle.Top, Height = 15, TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = muted, AutoEllipsis = true };
        var value = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = strong };
        var meter = new Panel { Dock = DockStyle.Bottom, Height = 3, BackColor = track };
        meter.Paint += (sender, e) =>
        {
            var limit = meter.Tag as Limit;
            if (limit == null) return;
            using (var fill = new SolidBrush(accent))
                e.Graphics.FillRectangle(fill, 0, 0, (float)(meter.Width * limit.Remaining / 100), meter.Height);
        };
        cell.Controls.Add(value);
        cell.Controls.Add(caption);
        cell.Controls.Add(meter);
        captions[index, column] = caption;
        values[index, column] = value;
        meters[index, column] = meter;
        return cell;
    }

    public void Open()
    {
        if (!Visible)
        {
            selected = -1;
            back.Visible = false;
            title.Text = "Agent limits";
            summary.Visible = true;
            details.Visible = false;
            anchor = Cursor.Position;
            workArea = Screen.FromPoint(anchor).WorkingArea;
            Fit();
            Show();
            Fit();
            providers[enabled[0]].Select();
        }
        Activate();
    }

    void Fit()
    {
        if (workArea.IsEmpty) return;
        int x = Math.Max(workArea.Left + 4, Math.Min(anchor.X - Width / 2, workArea.Right - Width - 4));
        int chrome = Height - viewport.Height;
        int content = selected < 0 ? summary.Height : Math.Max(Font.Height * 3, details.PreferredSize.Height + 8);
        Height = Math.Min(workArea.Height - 12, chrome + content);
        int y = anchor.Y < workArea.Top ? workArea.Top + 6 :
            Math.Max(workArea.Top + 4, Math.Min(anchor.Y - Height - 8, workArea.Bottom - Height - 8));
        Location = new Point(x, y);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (ClientSize.Width <= 14 || ClientSize.Height <= 14) return;
        int diameter = Math.Max(2, Padding.Left);
        using (var path = new GraphicsPath())
        {
            int right = ClientSize.Width - diameter;
            int bottom = ClientSize.Height - diameter;
            path.AddArc(0, 0, diameter, diameter, 180, 90);
            path.AddArc(right, 0, diameter, diameter, 270, 90);
            path.AddArc(right, bottom, diameter, diameter, 0, 90);
            path.AddArc(0, bottom, diameter, diameter, 90, 90);
            path.CloseFigure();
            var previous = Region;
            Region = new Region(path);
            if (previous != null) previous.Dispose();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var bounds = ClientRectangle;
        ControlPaint.DrawBorder(e.Graphics, bounds, track, ButtonBorderStyle.Solid);
    }

    public void UpdateStatus(DateTimeOffset last, bool refreshing)
    {
        refresh.Enabled = !refreshing;
        status.Text = refreshing ? "Checking limits…" :
            last == DateTimeOffset.MinValue ? "" : "Updated " + last.ToLocalTime().ToString("t");
        foreach (int index in enabled) UpdateSummary(index);
        foreach (var row in details.Controls.OfType<TableLayoutPanel>())
            foreach (var label in row.Controls.OfType<Label>())
            {
                var limit = label.Tag as Limit;
                if (limit != null) label.Text = LimitText(limit);
            }
    }

    public void SetReading(int index, Reading reading)
    {
        readings[index] = reading;
        UpdateSummary(index);
        if (selected == index) RenderDetails();
    }

    void UpdateSummary(int index)
    {
        var reading = readings[index];
        var limits = SummaryLimits(reading);
        for (int column = 0; column < 2; column++)
        {
            var limit = column < limits.Length ? limits[column] : null;
            var value = values[index, column];
            captions[index, column].Text = limit == null ? "" : SummaryLabel(limit);
            value.Text = limit != null ? limit.Remaining.ToString("0") + "%" :
                column != 0 || limits.Length > 0 ? "" :
                reading == null ? "Checking…" : reading.Limits.Count == 0 ? "No data" : "Resetting";
            value.ForeColor = limit == null || (reading != null && reading.Cached) ? muted : ink;
            value.AccessibleName = limit == null ? value.Text :
                Quotas.Names[index] + " " + limit.Name + " remaining: " +
                (reading.Cached ? "Last reported " : "") + LimitText(limit);
            var meter = meters[index, column];
            meter.Tag = limit;
            meter.Visible = limit != null;
            meter.Invalidate();
        }
    }

    static string SummaryLabel(Limit limit)
    {
        if (limit.SummaryName != null) return limit.SummaryName;
        int separator = limit.Name.LastIndexOf(" · ", StringComparison.Ordinal);
        return separator < 0 ? limit.Name : limit.Name.Substring(separator + 3);
    }

    static Limit[] SummaryLimits(Reading reading)
    {
        if (reading == null) return new Limit[0];
        var now = DateTimeOffset.Now;
        return reading.Limits
            .Where(limit => !limit.Reset.HasValue || limit.Reset > now)
            .GroupBy(SummaryLabel)
            .Select(group => group.OrderBy(limit => limit.Remaining).First())
            .OrderBy(limit => SummaryLabel(limit) == "5-hour" || SummaryLabel(limit) == "Daily" ? 0 :
                SummaryLabel(limit) == "Weekly" ? 1 : 2)
            .Take(2).ToArray();
    }

    void ShowDetails(int index)
    {
        selected = index;
        title.Text = Quotas.Names[index];
        back.Visible = true;
        summary.Visible = false;
        details.Visible = true;
        RenderDetails();
        back.Select();
    }

    void ShowSummary()
    {
        int previous = selected;
        selected = -1;
        title.Text = "Agent limits";
        back.Visible = false;
        details.Visible = false;
        summary.Visible = true;
        viewport.AutoScrollPosition = Point.Empty;
        Fit();
        if (previous >= 0) providers[previous].Select();
    }

    void RenderDetails()
    {
        var reading = readings[selected];
        details.SuspendLayout();
        while (details.Controls.Count > 0) details.Controls[0].Dispose();
        details.RowCount = 0;
        details.RowStyles.Clear();
        string detail = reading == null ? "Checking…" : reading.Detail;
        if (!string.IsNullOrEmpty(detail))
            details.Controls.Add(new Label { Text = detail, AutoSize = true, ForeColor = muted,
                MaximumSize = new Size(Math.Max(150, viewport.Width - SystemInformation.VerticalScrollBarWidth - 8), 0),
                Margin = new Padding(2, 8, 2, 5) }, 0, details.RowCount++);
        if (reading != null)
            foreach (var limit in reading.Limits)
            {
                var row = new TableLayoutPanel { ColumnCount = 2, AutoSize = true,
                    Dock = DockStyle.Top, Margin = new Padding(2, 5, 2, 3) };
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                row.Controls.Add(new Label { Text = limit.Name, AutoSize = true,
                    MaximumSize = new Size(Math.Max(78, viewport.Width / 2 - 12), 0) }, 0, 0);
                row.Controls.Add(new Label { Text = LimitText(limit), Tag = limit, AutoSize = true,
                    ForeColor = muted, Anchor = AnchorStyles.Right | AnchorStyles.Top }, 1, 0);
                details.Controls.Add(row, 0, details.RowCount++);
            }
        details.ResumeLayout(true);
        Fit();
    }

    static string LimitText(Limit limit)
    {
        if (!limit.Reset.HasValue) return limit.Remaining.ToString("0.#") + "% left";
        var remaining = limit.Reset.Value - DateTimeOffset.Now;
        if (remaining <= TimeSpan.Zero) return "Awaiting refresh";
        string time;
        if (remaining.TotalDays >= 1) time = (int)remaining.TotalDays + "d " + remaining.Hours + "h";
        else if (remaining.TotalHours >= 1) time = (int)remaining.TotalHours + "h " + remaining.Minutes + "m";
        else time = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)) + "m";
        return limit.Remaining.ToString("0.#") + "% left · " + time;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            heading.Dispose();
            strong.Dispose();
            small.Dispose();
        }
    }
}
