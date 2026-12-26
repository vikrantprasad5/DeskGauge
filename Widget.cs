using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskGauge;

public class Settings
{
    public double? X { get; set; }
    public double? Y { get; set; }
    public double Opacity { get; set; } = 0.8;
    public bool Locked { get; set; }
    public bool OnTop { get; set; }
    public bool Alerts { get; set; } = true;
    public double CpuHotAt { get; set; } = 90;
    public double GpuHotAt { get; set; } = 83;
    public bool ShowPower { get; set; } = true;
    public bool ShowNetwork { get; set; } = true;
    public bool ShowDisk { get; set; } = true;
    public bool ShowFans { get; set; } = true;
    public bool ShowProcesses { get; set; } = true;

    static readonly string File = Path.Combine(AppContext.BaseDirectory, "settings.json");
    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    public void Save()
    {
        try { System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class Widget : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "DeskGauge";
    readonly Settings _cfg = Settings.Load();
    readonly Panel _panel;
    readonly HeatAlert _cpuAlert = new(), _gpuAlert = new();
    readonly System.Windows.Forms.NotifyIcon _tray;
    readonly CancellationTokenSource _stop = new();
    WinEventProc? _hook;
    IntPtr _hwnd;
    bool _restacking, _desktopRaised;

    public Widget(string title)
    {
        _panel = new Panel(_cfg);
        Title = title;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Transparent;
        Width = Panel.W; Height = _panel.Height;
        Content = _panel;

        WindowStartupLocation = WindowStartupLocation.Manual;
        var area = SystemParameters.WorkArea;
        Left = _cfg.X ?? area.Right - Width - 24;
        Top = _cfg.Y ?? area.Top + 24;
        // A monitor may have been unplugged since last time.
        var all = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!all.Contains(new Point(Left + Width / 2, Top + Height / 2))) { Left = area.Right - Width - 24; Top = area.Top + 24; }

        MouseLeftButtonDown += (_, _) =>
        {
            if (_cfg.Locked) return;
            DragMove();
            _cfg.X = Left; _cfg.Y = Top; _cfg.Save();
        };
        ContextMenu = BuildMenu();
        // Windows ties notifications to a tray icon; clicking it brings the widget out from behind other windows.
        _tray = new() { Text = "DeskGauge: click to keep on top", Icon = TrayIcon(), Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) SetOnTop(!_cfg.OnTop); };
        Closed += (_, _) => { _stop.Cancel(); _tray.Dispose(); };
    }

    void SetOnTop(bool on) { _cfg.OnTop = on; _cfg.Save(); Restack(); }

    void CheckHeat(Sample s)
    {
        var now = DateTime.Now;
        // Always track both, so switching alerts back on doesn't start from a stale state.
        bool cpu = _cpuAlert.Push(s.CpuTemp, _cfg.CpuHotAt, now), gpu = _gpuAlert.Push(s.GpuTemp, _cfg.GpuHotAt, now);
        if (!_cfg.Alerts || !(cpu || gpu)) return;
        string text = string.Join("\n", new[] { cpu ? $"CPU has stayed hot: {s.CpuTemp:0}°C now" : null, gpu ? $"GPU has stayed hot: {s.GpuTemp:0}°C now" : null }.Where(x => x is not null));
        _tray.ShowBalloonTip(10000, "High temperature", text, System.Windows.Forms.ToolTipIcon.Warning);
        // Windows can mute notifications during games, so make a sound as well.
        System.Media.SystemSounds.Exclamation.Play();
    }

    void FitHeight()
    {
        if (Math.Abs(Height - _panel.Height) < 0.5) return;
        Height = _panel.Height;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        var area = System.Windows.Forms.Screen.FromHandle(_hwnd).WorkingArea;
        if (Top + Height > area.Bottom / scale) Top = Math.Max(area.Top / scale, area.Bottom / scale - Height);
    }

    static System.Drawing.Icon TrayIcon()
    {
        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        using (var back = new System.Drawing.Pen(System.Drawing.Color.FromArgb(150, 150, 160), 5))
        using (var fore = new System.Drawing.Pen(System.Drawing.Color.FromArgb(25, 158, 112), 5))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.DrawArc(back, 4, 5, 24, 24, 135, 270);
            g.DrawArc(fore, 4, 5, 24, 24, 135, 170);
        }
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        var opacity = new MenuItem { Header = "Opacity" };
        foreach (var pct in new[] { 20, 40, 60, 80, 95 })
        {
            var item = new MenuItem { Header = $"{pct}%", Tag = pct / 100.0 };
            item.Click += (_, _) => { _cfg.Opacity = (double)item.Tag; _cfg.Save(); ApplyGlass(); };
            opacity.Items.Add(item);
        }
        var locked = new MenuItem { Header = "Lock position", IsCheckable = true };
        locked.Click += (_, _) => { _cfg.Locked = locked.IsChecked; _cfg.Save(); };
        var startup = new MenuItem { Header = "Start with Windows", IsCheckable = true };
        startup.Click += (_, _) =>
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (startup.IsChecked) k.SetValue(RunName, $"\"{Environment.ProcessPath}\""); else k.DeleteValue(RunName, false);
        };
        MenuItem Toggle(string text, Func<bool> get, Action<bool> set)
        {
            var item = new MenuItem { Header = text, IsCheckable = true };
            item.Click += (_, _) => { set(item.IsChecked); _cfg.Save(); _panel.Refresh(); FitHeight(); };
            menu.Opened += (_, _) => item.IsChecked = get();
            return item;
        }
        var show = new MenuItem { Header = "Show" };
        show.Items.Add(Toggle("Power and clocks", () => _cfg.ShowPower, v => _cfg.ShowPower = v));
        show.Items.Add(Toggle("Network", () => _cfg.ShowNetwork, v => _cfg.ShowNetwork = v));
        show.Items.Add(Toggle("Disk", () => _cfg.ShowDisk, v => _cfg.ShowDisk = v));
        show.Items.Add(Toggle("Fans", () => _cfg.ShowFans, v => _cfg.ShowFans = v));
        show.Items.Add(Toggle("Top processes", () => _cfg.ShowProcesses, v => _cfg.ShowProcesses = v));
        var onTop = Toggle("Keep on top", () => _cfg.OnTop, SetOnTop);
        var alerts = Toggle("Heat alerts", () => _cfg.Alerts, v => _cfg.Alerts = v);
        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) => Close();
        menu.Opened += (_, _) =>
        {
            foreach (MenuItem i in opacity.Items) i.IsChecked = Math.Abs((double)i.Tag - _cfg.Opacity) < 0.01;
            locked.IsChecked = _cfg.Locked;
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            startup.IsChecked = k?.GetValue(RunName) is not null;
        };
        foreach (var i in new object[] { show, opacity, new Separator(), onTop, locked, alerts, startup, new Separator(), exit }) menu.Items.Add(i);
        return menu;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = (HwndSource)PresentationSource.FromVisual(this);
        _hwnd = src.Handle;
        src.CompositionTarget.BackgroundColor = Colors.Transparent;
        src.AddHook(WndProc);

        // Tool window: no taskbar button, no Alt+Tab. No-activate: never steals focus.
        SetWindowLongPtr(_hwnd, -20, GetWindowLongPtr(_hwnd, -20) | 0x80 | 0x08000000);
        var m = new Margins { L = -1, R = -1, T = -1, B = -1 };
        DwmExtendFrameIntoClientArea(_hwnd, ref m);
        int round = 2; DwmSetWindowAttribute(_hwnd, 33, ref round, 4);
        ApplyGlass();

        _hook = (_, _, _, _, _, _, _) => Restack();
        SetWinEventHook(3, 3, 0, _hook, 0, 0, 0); // foreground changes
        Restack();
        _ = SampleLoop();
    }

    async Task SampleLoop()
    {
        try
        {
            // Hardware reads stay off the UI thread so a slow driver can't freeze the widget.
            using var sensors = await Task.Run(() => new Sensors());
            _panel.CpuTempNote = sensors.CpuTempNote;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var sample = await Task.Run(sensors.Read);
                _panel.Push(sample);
                FitHeight();
                CheckHeat(sample);
                Restack();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Real blur that, unlike the standard backdrop, stays on while the window is inactive.</summary>
    void ApplyGlass()
    {
        uint alpha = (uint)Math.Clamp(_cfg.Opacity * 255, 1, 255);
        var p = new Accent { State = 4, Color = alpha << 24 | 0x221A14 }; // AABBGGRR
        int size = Marshal.SizeOf<Accent>();
        IntPtr mem = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(p, mem, false);
            var d = new CompData { Attribute = 19, Data = mem, Size = size };
            SetWindowCompositionAttribute(_hwnd, ref d);
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    /// <summary>
    /// Sit directly above the desktop: behind every app, yet still visible after Win+D,
    /// which works by raising the desktop over everything else.
    /// </summary>
    void Restack()
    {
        if (_cfg.OnTop)
        {
            if (!IsTopmost(_hwnd)) Place(-1);
            return;
        }
        if (IsTopmost(_hwnd) && !_desktopRaised) Place(-2); // leave the always-on-top layer before finding our place below
        IntPtr prev = 0, desktop = 0;
        bool selfJustAbove = false;
        for (IntPtr w = GetTopWindow(0); w != 0; w = GetWindow(w, 2))
        {
            if (IsDesktop(w)) { desktop = w; break; }
            selfJustAbove = w == _hwnd;
            if (!selfJustAbove) prev = w;
        }
        _desktopRaised = desktop != 0 && IsTopmost(desktop);
        if (desktop == 0 || selfJustAbove) return;

        IntPtr after = IsTopmost(desktop) ? -1 : prev == 0 || IsTopmost(prev) ? (IsTopmost(_hwnd) ? -2 : 0) : prev;
        Place(after);
    }

    void Place(IntPtr after)
    {
        _restacking = true;
        SetWindowPos(_hwnd, after, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x200);
        _restacking = false;
    }

    static bool IsDesktop(IntPtr w)
    {
        if (!IsWindowVisible(w)) return false;
        var sb = new StringBuilder(32);
        GetClassName(w, sb, 32);
        return sb.ToString() is "Progman" or "WorkerW" && FindWindowEx(w, 0, "SHELLDLL_DefView", null) != 0;
    }

    static bool IsTopmost(IntPtr w) => (GetWindowLongPtr(w, -20) & 0x8) != 0;

    IntPtr WndProc(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
    {
        if (msg == 0x46 && !_restacking) // WM_WINDOWPOSCHANGING: clicks and drags must not raise us
        {
            var p = Marshal.PtrToStructure<WinPos>(lp);
            p.Flags |= 0x4;
            Marshal.StructureToPtr(p, lp, false);
        }
        return 0;
    }

    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [StructLayout(LayoutKind.Sequential)] struct Margins { public int L, R, T, B; }
    [StructLayout(LayoutKind.Sequential)] struct Accent { public int State, Flags; public uint Color; public int Anim; }
    [StructLayout(LayoutKind.Sequential)] struct CompData { public int Attribute; public IntPtr Data; public int Size; }
    [StructLayout(LayoutKind.Sequential)] struct WinPos { public IntPtr Hwnd, After; public int X, Y, Cx, Cy; public uint Flags; }
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref Margins m);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int size);
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref CompData d);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetWindowLongPtr(IntPtr h, int i, nint v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr p, IntPtr after, string cls, string? title);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint tid, uint flags);
}

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--snapshot", var path]) { Snapshot(path); return; }
        if (args is ["--selftest"])
        {
            var bad = HeatAlert.SelfTest();
            Console.WriteLine(bad.Count == 0 ? "heat alert: all checks passed" : string.Join("\n", bad));
            Environment.ExitCode = bad.Count;
            return;
        }
        if (args is ["--dump", var file]) { Dump(file); return; }
        if (args is ["--dev"]) { new Application().Run(new Widget("DeskGauge Dev")); return; } // beside the installed copy
        if (!args.Contains("--task") && !Sensors.IsAdmin && StartViaTask()) return;
        using var one = new Mutex(true, "DeskGauge.SingleInstance", out bool first);
        if (!first) return;
        new Application { ShutdownMode = ShutdownMode.OnMainWindowClose }.Run(new Widget("DeskGauge"));
    }

    /// <summary>
    /// CPU temperature needs admin rights. install.ps1 registers a task that already has them,
    /// so handing over to it avoids a Windows prompt on every start. False if there is no such task.
    /// </summary>
    static bool StartViaTask()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/run /tn DeskGauge") { CreateNoWindow = true, UseShellExecute = false });
            return p is not null && p.WaitForExit(5000) && p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
    /// <summary>Writes one reading and the raw sensor list, for troubleshooting.</summary>
    static void Dump(string path)
    {
        using var sensors = new Sensors();
        sensors.Read(); Thread.Sleep(1000); sensors.Read(); Thread.Sleep(1000);
        var s = sensors.Read();
        var o = new JsonSerializerOptions { IncludeFields = true, WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(path, JsonSerializer.Serialize(s, o) + "\n" + string.Join("\n", sensors.Describe()));
    }

    /// <summary>Renders the face with made-up values, to check states that are hard to reach.</summary>
    static void Snapshot(string path)
    {
        var p = new Panel(new Settings());
        for (int i = 0; i < 600; i++)
            p.Push(new Sample
            {
                CpuLoad = i == 599 ? 100 : 55 + 40 * Math.Sin(i / 6.0), CpuTemp = i == 599 ? 78 : 65 + 20 * Math.Sin(i / 60.0), CpuWatts = 181, CpuGhz = 5.3,
                GpuLoad = 40 + 35 * Math.Cos(i / 9.0), GpuTemp = 60 + 26 * i / 599.0, GpuWatts = 250, GpuGhz = 2.9,
                RamUsedGb = 27.4, RamTotalGb = 31.8, VramUsedGb = 11.1, VramTotalGb = 11.9,
                NetDown = 112.4e6, NetUp = 1.2e6, DiskRead = 3.4e9, DiskWrite = 250e6,
                Drives = [new("C:", 13.6, 237), new("D:", 1160, 1863)],
                Fans = [new("CPU", "1840 rpm"), new("Case 1", "1120 rpm"), new("GPU", "62%")],
                TopCpu = [new("VeryLongGameName-Win64-Shipping", 71), new("chrome", 6), new("Discord", 2)],
                TopRam = [new("VeryLongGameName-Win64-Shipping", 12.4), new("chrome", 3.1), new("explorer", 0.3)],
            });
        var root = new Border { Background = new SolidColorBrush(Color.FromRgb(20, 26, 34)), Child = p };
        root.Measure(new Size(Panel.W, p.Height)); root.Arrange(new Rect(0, 0, Panel.W, p.Height)); root.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)Panel.W * 2, (int)p.Height * 2, 192, 192, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path); enc.Save(f);
    }
}
