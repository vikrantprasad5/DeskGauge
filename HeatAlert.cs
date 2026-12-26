namespace DeskGauge;

/// <summary>Fires once when a temperature stays hot for 10 readings, then waits for it to cool before re-arming.</summary>
public sealed class HeatAlert
{
    const int Sustained = 10, CoolBy = 5;
    static readonly TimeSpan Quiet = TimeSpan.FromMinutes(5);
    int _hot;
    bool _armed = true;
    DateTime _last = DateTime.MinValue;

    public bool Push(double? temp, double hotAt, DateTime now)
    {
        if (temp is not { } t) { _hot = 0; return false; }
        if (t <= hotAt - CoolBy) _armed = true;
        _hot = t >= hotAt ? _hot + 1 : 0;
        if (!_armed || _hot < Sustained || now - _last < Quiet) return false;
        _armed = false; _last = now;
        return true;
    }

    /// <summary>Returns the failures; empty means all good.</summary>
    public static List<string> SelfTest()
    {
        var bad = new List<string>();
        var t0 = new DateTime(2026, 1, 1);
        int Run(HeatAlert a, int from, params (double? Temp, int Secs)[] steps)
        {
            int fired = 0, s = from;
            foreach (var (temp, secs) in steps) for (int i = 0; i < secs; i++) if (a.Push(temp, 90, t0.AddSeconds(s++))) fired++;
            return fired;
        }
        void Check(string name, int got, int want) { if (got != want) bad.Add($"{name}: fired {got}, expected {want}"); }
        Check("9 s spike", Run(new(), 0, (95, 9), (60, 5), (95, 9)), 0);
        Check("sustained", Run(new(), 0, (95, 600)), 1);
        Check("hovering at limit", Run(new(), 0, (91, 20), (88, 5), (91, 600)), 1);
        Check("cooled, but within 5 min", Run(new(), 0, (95, 20), (60, 20), (95, 20)), 1);
        Check("cooled, after 5 min", Run(new(), 0, (95, 20), (60, 400), (95, 20)), 2);
        Check("missing readings", Run(new(), 0, (null, 60), (95, 9), (null, 1), (95, 9)), 0);
        return bad;
    }
}
