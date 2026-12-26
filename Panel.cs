using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DeskGauge;

/// <summary>Draws the whole widget face. One element, repainted once per sample.</summary>
public sealed class Panel : FrameworkElement
{
    public const double W = 296;
    const double X = 22, Inner = W - 2 * X;
    const int LoadPoints = 60, TempPoints = 120, TempBucket = 5; // 1 minute of load, 10 minutes of temperature

    static readonly Brush Ink = B("#F2F5F8"), Muted = B("#C9D1DA"), Track = B("#26FFFFFF");
    static readonly Brush CpuBrush = B("#199E70"), GpuBrush = B("#9085E9");
    static readonly Brush Cool = B("#4C9BF0"), Warm = B("#FAB219"), Hot = B("#E5484D");
    static readonly Typeface Regular = new("Segoe UI"),
        Semi = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    sealed class Track60
    {
        public readonly List<double> Load = [], Temp = [];
        public double? Peak;
        int _n;

        public void Push(double? load, double? temp)
        {
            if (load is { } l) { Load.Add(l); if (Load.Count > LoadPoints) Load.RemoveAt(0); }
            if (temp is not { } t) return;
            Peak = Math.Max(Peak ?? t, t);
            // Keep the hottest reading of each 5 seconds, so short spikes still show.
            if (_n++ % TempBucket == 0) { Temp.Add(t); if (Temp.Count > TempPoints) Temp.RemoveAt(0); }
            else Temp[^1] = Math.Max(Temp[^1], t);
        }
    }

    readonly Track60 _cpu = new(), _gpu = new();
    readonly Settings _cfg;
    Sample? _s;
    public string CpuTempNote { get; set; } = "";

    public Panel(Settings cfg) { _cfg = cfg; Width = W; Refresh(); }

    public void Push(Sample s)
    {
        _s = s;
        _cpu.Push(s.CpuLoad, s.CpuTemp);
        _gpu.Push(s.GpuLoad, s.GpuTemp);
        Refresh();
    }

    /// <summary>Recomputes the height for the sections that are switched on, and repaints.</summary>
    public void Refresh() { Height = Layout(null); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        // Glass sheen across the top, and a fully hit-testable surface for dragging.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, Height));
        dc.DrawRectangle(new LinearGradientBrush(Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90), null, new Rect(0, 0, W, 84));
        if (_s is not null) Layout(dc);
    }

    /// <summary>One pass for both measuring (dc is null) and drawing, so they can never disagree.</summary>
    double Layout(DrawingContext? dc)
    {
        var s = _s ?? new Sample();
        double y = _cfg.ShowPower ? 152 : 134;
        if (dc is not null)
        {
            Gauge(dc, 78, "CPU", s.CpuLoad, s.CpuTemp, CpuTempNote, _cfg.CpuHotAt, s.CpuWatts, s.CpuGhz, CpuBrush, _cpu, y + 20);
            Gauge(dc, W - 78, "GPU", s.GpuLoad, s.GpuTemp, "unavailable", _cfg.GpuHotAt, s.GpuWatts, s.GpuGhz, GpuBrush, _gpu, y + 20);
        }
        y += 128;
        Bar(dc, ref y, "RAM", s.RamUsedGb, s.RamTotalGb, $"{s.RamUsedGb:0.0} / {s.RamTotalGb:0} GB");
        Bar(dc, ref y, "VRAM", s.VramUsedGb, s.VramTotalGb, $"{s.VramUsedGb:0.0} / {s.VramTotalGb:0} GB");

        if (_cfg.ShowNetwork)
        {
            Rule(dc, ref y);
            Row(dc, ref y, "Network", $"↓ {Speed(s.NetDown)}   ↑ {Speed(s.NetUp)}");
        }
        if (_cfg.ShowDisk)
        {
            Rule(dc, ref y);
            Row(dc, ref y, "Disk", $"Read {Speed(s.DiskRead)}   Write {Speed(s.DiskWrite)}");
            y += 4;
            foreach (var d in s.Drives)
            {
                bool low = d.FreeGb / d.TotalGb < 0.1;
                Bar(dc, ref y, d.Name, d.TotalGb - d.FreeGb, d.TotalGb, $"{(low ? "Low: " : "")}{Size(d.FreeGb)} free of {Size(d.TotalGb)}", low);
            }
        }
        if (_cfg.ShowFans)
        {
            Rule(dc, ref y);
            if (s.Fans.Count == 0) Row(dc, ref y, "Fans", "unavailable");
            for (int i = 0; i < s.Fans.Count; i += 2)
            {
                for (int k = i; dc is not null && k < Math.Min(i + 2, s.Fans.Count); k++) Cell(dc, k - i, y, $"{s.Fans[k].Name} fan", s.Fans[k].Value);
                y += 19;
            }
        }
        if (_cfg.ShowProcesses)
        {
            Rule(dc, ref y);
            if (dc is not null)
            {
                Text(dc, "Top CPU", X, y, 12, Muted, Semi, 0);
                Text(dc, "Top RAM", X + Inner / 2 + 7, y, 12, Muted, Semi, 0);
                for (int i = 0; i < s.TopCpu.Count; i++) Cell(dc, 0, y + 19 * (i + 1), s.TopCpu[i].Name, $"{s.TopCpu[i].Value:0}%");
                for (int i = 0; i < s.TopRam.Count; i++) Cell(dc, 1, y + 19 * (i + 1), s.TopRam[i].Name, $"{s.TopRam[i].Value:0.0} GB");
            }
            y += 76;
        }
        return y + 14;
    }

    void Gauge(DrawingContext dc, double cx, string name, double? load, double? temp, string note, double hotAt,
               double? watts, double? ghz, Brush color, Track60 hist, double y)
    {
        const double cy = 74, r = 48;
        Arc(dc, cx, cy, r, 1, Track);
        if (load is > 0.5) Arc(dc, cx, cy, r, load.Value / 100, color);
        Text(dc, name, cx, cy - 31, 12, Muted, Semi, 0.5);
        Text(dc, load is { } l ? $"{l:0}%" : "–", cx, cy - 17, 27, Ink, Semi, 0.5);

        // Temperature: colour plus a word, so state never depends on colour alone.
        const double ty = 131;
        if (temp is { } t)
        {
            var (brush, word) = t >= hotAt ? (Hot, "Hot") : t >= hotAt - 14 ? (Warm, "Warm") : (Cool, "Cool");
            var a = F($"{t:0}°C", 16, Ink, Semi);
            var b = F(word, 12, Muted, Regular);
            double x = cx - (14 + a.Width + 6 + b.Width) / 2;
            dc.DrawEllipse(brush, null, new Point(x + 4, ty + 11), 4.5, 4.5);
            dc.DrawText(a, new Point(x + 14, ty));
            dc.DrawText(b, new Point(x + 20 + a.Width, ty + 4));
        }
        else Text(dc, $"Temp {note}", cx, ty + 3, 12, Muted, Regular, 0.5);

        if (_cfg.ShowPower)
        {
            var parts = new[] { watts is { } w ? $"{w:0} W" : null, ghz is { } g ? $"{g:0.0} GHz" : null }.Where(p => p is not null);
            Text(dc, string.Join("  ·  ", parts), cx, ty + 22, 12, Muted, Regular, 0.5);
        }

        // Load and temperature get their own graphs: they have different scales.
        Spark(dc, new Rect(cx - 56, y, 112, 30), color, hist.Load, LoadPoints, 0, 100);
        Spark(dc, new Rect(cx - 56, y + 42, 112, 30), Muted, hist.Temp, TempPoints, 25, 100);
        if (hist.Peak is { } peak) Text(dc, $"10 min  ·  peak {peak:0}°C", cx, y + 75, 11, Muted, Regular, 0.5);
    }

    static void Arc(DrawingContext dc, double cx, double cy, double r, double frac, Brush b)
    {
        // 270 degree dial, opening at the bottom.
        double a0 = 135 * Math.PI / 180, a1 = a0 + 270 * Math.PI / 180 * Math.Clamp(frac, 0, 1);
        Point P(double a) => new(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(P(a0), false, false);
            c.ArcTo(P(a1), new Size(r, r), 0, a1 - a0 > Math.PI, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, new Pen(b, 8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
    }

    /// <summary>History on a fixed scale, newest at the right edge.</summary>
    static void Spark(DrawingContext dc, Rect box, Brush color, List<double> h, int capacity, double min, double max)
    {
        dc.DrawLine(new Pen(Track, 1), box.BottomLeft, box.BottomRight);
        if (h.Count < 2) return;
        double step = box.Width / (capacity - 1);
        Point P(int i) => new(box.Right - (h.Count - 1 - i) * step, box.Bottom - Math.Clamp((h[i] - min) / (max - min), 0, 1) * box.Height);
        StreamGeometry Path(bool fill)
        {
            var g = new StreamGeometry();
            using var c = g.Open();
            c.BeginFigure(fill ? new Point(P(0).X, box.Bottom) : P(0), fill, fill);
            for (int i = 0; i < h.Count; i++) c.LineTo(P(i), !fill, true);
            if (fill) c.LineTo(new Point(box.Right, box.Bottom), false, false);
            return g;
        }
        dc.PushOpacity(0.18); dc.DrawGeometry(color, null, Path(true)); dc.Pop();
        dc.DrawGeometry(null, new Pen(color, 1.8) { LineJoin = PenLineJoin.Round }, Path(false));
    }

    void Bar(DrawingContext? dc, ref double y, string name, double? used, double? total, string value, bool warn = false)
    {
        if (dc is not null)
        {
            bool ok = used is not null && total is > 0;
            Text(dc, name, X, y, 12, Muted, Semi, 0);
            Text(dc, ok ? value : "unavailable", X + Inner, y, 12, Ink, warn ? Semi : Regular, 1);
            dc.DrawRoundedRectangle(Track, null, new Rect(X, y + 19, Inner, 6), 3, 3);
            if (ok) dc.DrawRoundedRectangle(warn ? Warm : Muted, null, new Rect(X, y + 19, Math.Max(6, Inner * Math.Min(1, used!.Value / total!.Value)), 6), 3, 3);
        }
        y += 34;
    }

    void Row(DrawingContext? dc, ref double y, string name, string value)
    {
        if (dc is not null) { Text(dc, name, X, y, 12, Muted, Semi, 0); Text(dc, value, X + Inner, y, 12, Ink, Regular, 1); }
        y += 19;
    }

    static void Rule(DrawingContext? dc, ref double y)
    {
        dc?.DrawRectangle(Track, null, new Rect(X, y + 1, Inner, 1));
        y += 9;
    }

    /// <summary>Name and value in the left (0) or right (1) half; long names are shortened with "…".</summary>
    void Cell(DrawingContext dc, int col, double y, string name, string value)
    {
        double w = Inner / 2 - 7, x = X + col * (Inner / 2 + 7);
        var v = F(value, 12, Ink, Regular);
        var n = F(name, 12, Muted, Regular);
        n.MaxTextWidth = w - v.Width - 6; n.MaxLineCount = 1; n.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(n, new Point(x, y));
        dc.DrawText(v, new Point(x + w - v.Width, y));
    }

    static string Speed(double? bytes) => bytes switch
    {
        null => "–",
        < 1000 * 1000 => $"{bytes / 1000:0} KB/s",
        < 100e6 => $"{bytes / 1e6:0.0} MB/s",
        < 1e9 => $"{bytes / 1e6:0} MB/s",
        _ => $"{bytes / 1e9:0.0} GB/s",
    };

    static string Size(double gb) => gb >= 1000 ? $"{gb / 1024:0.0} TB" : gb < 100 ? $"{gb:0.0} GB" : $"{gb:0} GB";

    void Text(DrawingContext dc, string s, double x, double y, double size, Brush b, Typeface f, double align)
    {
        var t = F(s, size, b, f);
        dc.DrawText(t, new Point(x - t.Width * align, y));
    }

    FormattedText F(string s, double size, Brush b, Typeface f) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    static Brush B(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
}
