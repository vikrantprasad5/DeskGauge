using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;

namespace DeskGauge;

public record Fan(string Name, string Value);
public record Drive(string Name, double FreeGb, double TotalGb);
public record Usage(string Name, double Value);

/// <summary>One reading of everything. Null means "not available", never zero.</summary>
public record Sample
{
    public double? CpuLoad, CpuTemp, CpuWatts, CpuGhz;
    public double? GpuLoad, GpuTemp, GpuWatts, GpuGhz;
    public double RamUsedGb, RamTotalGb;
    public double? VramUsedGb, VramTotalGb;
    public double? NetDown, NetUp, DiskRead, DiskWrite; // bytes per second
    public IReadOnlyList<Fan> Fans = [];
    public IReadOnlyList<Drive> Drives = [];
    public IReadOnlyList<Usage> TopCpu = [], TopRam = []; // percent, GB
}

public sealed class Sensors : IDisposable
{
    const double GB = 1024d * 1024 * 1024;
    readonly IntPtr _query, _cpu, _diskRead, _diskWrite, _gpu;
    readonly bool _nvml;
    readonly Computer? _computer;
    readonly Dictionary<string, (long Down, long Up)> _net = [];
    Dictionary<(long Pid, long Created), long> _procTimes = [];
    long _netAt, _procAt;
    int _tick;
    IReadOnlyList<Drive> _drives = [];
    IReadOnlyList<Usage> _topCpu = [], _topRam = [];

    public static bool IsAdmin { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public string CpuTempNote { get; } = "";

    public Sensors()
    {
        if (PdhOpenQuery(null, 0, out _query) == 0)
        {
            // "% Processor Utility" is the counter Task Manager shows.
            _cpu = Counter(@"\Processor Information(_Total)\% Processor Utility");
            _diskRead = Counter(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            _diskWrite = Counter(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            PdhCollectQueryData(_query);
        }

        try { _nvml = nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _gpu) == 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }

        // CPU temperature, power and fan speeds live in protected registers: they need PawnIO and admin rights.
        if (!LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled) CpuTempNote = "needs driver";
        else if (!IsAdmin) CpuTempNote = "needs admin";
        else
        {
            try { _computer = new Computer { IsCpuEnabled = true, IsMotherboardEnabled = true }; _computer.Open(); }
            catch (Exception) { _computer = null; CpuTempNote = "unavailable"; }
        }
    }

    IntPtr Counter(string path) => PdhAddEnglishCounter(_query, path, 0, out var c) == 0 ? c : 0;

    static double? Value(IntPtr counter) =>
        counter != 0 && PdhGetFormattedCounterValue(counter, 0x200, 0, out var v) == 0 ? v.Value : null;

    public Sample Read()
    {
        var s = new Sample();
        if (_query != 0) PdhCollectQueryData(_query);
        if (Value(_cpu) is { } load) s.CpuLoad = Math.Clamp(load, 0, 100);
        s.DiskRead = Value(_diskRead);
        s.DiskWrite = Value(_diskWrite);

        var fans = new List<Fan>();
        ReadHardware(s, fans);
        ReadGpu(s, fans);
        s.Fans = fans;

        var ms = new MemStatus { Length = (uint)Marshal.SizeOf<MemStatus>() };
        GlobalMemoryStatusEx(ref ms);
        s.RamUsedGb = (ms.Total - ms.Avail) / GB;
        s.RamTotalGb = ms.Total / GB;

        ReadNetwork(s);
        if (_tick % 10 == 0) _drives = ReadDrives();
        if (_tick % 2 == 0) ReadProcesses();
        _tick++;
        s.Drives = _drives; s.TopCpu = _topCpu; s.TopRam = _topRam;
        return s;
    }

    void ReadGpu(Sample s, List<Fan> fans)
    {
        if (!_nvml) return;
        if (nvmlDeviceGetUtilizationRates(_gpu, out var u) == 0) s.GpuLoad = u.Gpu;
        if (nvmlDeviceGetTemperature(_gpu, 0, out uint t) == 0) s.GpuTemp = t;
        if (nvmlDeviceGetPowerUsage(_gpu, out uint mw) == 0) s.GpuWatts = mw / 1000d;
        if (nvmlDeviceGetClockInfo(_gpu, 0, out uint mhz) == 0) s.GpuGhz = mhz / 1000d;
        if (nvmlDeviceGetFanSpeed(_gpu, out uint pct) == 0) fans.Add(new("GPU", pct == 0 ? "Off" : $"{pct}%"));
        var m = new NvMem { Version = (uint)Marshal.SizeOf<NvMem>() | 2u << 24 }; // v2 leaves out driver-reserved memory, like nvidia-smi
        if (nvmlDeviceGetMemoryInfo_v2(_gpu, ref m) == 0) { s.VramUsedGb = m.Used / GB; s.VramTotalGb = m.Total / GB; }
    }

    void ReadHardware(Sample s, List<Fan> fans)
    {
        if (_computer is null) return;
        try
        {
            foreach (var hw in _computer.Hardware) { hw.Update(); foreach (var sub in hw.SubHardware) sub.Update(); }

            var cpu = _computer.Hardware.Where(h => h.HardwareType == HardwareType.Cpu).SelectMany(h => h.Sensors).Where(x => x.Value is > 0).ToList();
            var temps = cpu.Where(x => x.SensorType == SensorType.Temperature && !x.Name.Contains("Distance")).ToList();
            s.CpuTemp = (temps.FirstOrDefault(x => x.Name.Contains("Package")) ?? temps.MaxBy(x => x.Value))?.Value;
            s.CpuWatts = cpu.FirstOrDefault(x => x.SensorType == SensorType.Power && x.Name.Contains("Package"))?.Value;
            // Fastest core, since idle cores would drag an average down.
            s.CpuGhz = cpu.Where(x => x.SensorType == SensorType.Clock && x.Name.Contains("Core")).Max(x => x.Value) / 1000d;

            // Headers with nothing plugged in read zero, so they are left out.
            foreach (var f in _computer.Hardware.SelectMany(h => h.SubHardware).SelectMany(h => h.Sensors)
                         .Where(x => x.SensorType == SensorType.Fan && x.Value is > 0))
                fans.Add(new(f.Name.Replace(" Fan", "").Replace("System", "Case").Replace("#", ""), $"{f.Value:0} rpm"));
        }
        catch (Exception) { /* a sensor glitch shows as "unavailable" for one second */ }
    }

    void ReadNetwork(Sample s)
    {
        long now = Environment.TickCount64;
        double secs = (now - _netAt) / 1000d;
        (double Down, double Up)? best = null;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            long down, up;
            try { var st = n.GetIPStatistics(); down = st.BytesReceived; up = st.BytesSent; }
            catch (NetworkInformationException) { continue; }
            if (_net.TryGetValue(n.Id, out var old) && _netAt != 0 && secs > 0)
            {
                var rate = (Down: Math.Max(0, down - old.Down) / secs, Up: Math.Max(0, up - old.Up) / secs);
                // Busiest adapter only: virtual and VPN adapters repeat the same traffic, so a sum would double count.
                if (best is null || rate.Down + rate.Up > best.Value.Down + best.Value.Up) best = rate;
            }
            _net[n.Id] = (down, up);
        }
        _netAt = now;
        s.NetDown = best?.Down; s.NetUp = best?.Up;
    }

    static List<Drive> ReadDrives()
    {
        var list = new List<Drive>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try { if (d.DriveType == DriveType.Fixed && d.IsReady) list.Add(new(d.Name[..2], d.AvailableFreeSpace / GB, d.TotalSize / GB)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    /// <summary>Every process in one system call, grouped by program name.</summary>
    unsafe void ReadProcesses()
    {
        int size = 1 << 20;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            IntPtr mem = Marshal.AllocHGlobal(size);
            try
            {
                uint status = NtQuerySystemInformation(5, mem, size, out int needed);
                if (status == 0xC0000004) { size = Math.Max(size * 2, needed + 65536); continue; }
                if (status != 0) return;

                long now = Environment.TickCount64;
                double budget = (now - _procAt) * 10000d * Environment.ProcessorCount; // in 100 ns units
                var times = new Dictionary<(long, long), long>();
                var cpu = new Dictionary<string, double>();
                var ram = new Dictionary<string, double>();
                for (byte* p = (byte*)mem; ; p += *(uint*)p)
                {
                    long pid = *(long*)(p + 80);
                    string name = *(IntPtr*)(p + 64) == 0 ? "" : new string(*(char**)(p + 64), 0, *(ushort*)(p + 56) / 2);
                    if (pid != 0 && name is not ("" or "Memory Compression"))
                    {
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                        var key = (pid, *(long*)(p + 32));
                        long used = *(long*)(p + 40) + *(long*)(p + 48);
                        times[key] = used;
                        if (_procTimes.TryGetValue(key, out long before)) cpu[name] = cpu.GetValueOrDefault(name) + (used - before) / budget * 100;
                        ram[name] = ram.GetValueOrDefault(name) + *(long*)(p + 8) / GB; // private working set, as in Task Manager
                    }
                    if (*(uint*)p == 0) break;
                }
                _procTimes = times; _procAt = now;
                _topCpu = Top(cpu); _topRam = Top(ram);
                return;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
    }

    static List<Usage> Top(Dictionary<string, double> d) =>
        d.OrderByDescending(x => x.Value).Take(3).Select(x => new Usage(x.Key, x.Value)).ToList();

    /// <summary>Everything the hardware library can see, for troubleshooting.</summary>
    public IEnumerable<string> Describe()
    {
        yield return $"admin={IsAdmin} note='{CpuTempNote}' nvml={_nvml}";
        foreach (var hw in _computer?.Hardware ?? [])
            foreach (var h in hw.SubHardware.Prepend(hw))
            {
                yield return $"[{h.HardwareType}] {h.Name}";
                foreach (var x in h.Sensors.Where(x => x.SensorType is SensorType.Fan or SensorType.Power or SensorType.Clock or SensorType.Temperature))
                    yield return $"  {x.SensorType} | {x.Name} | {x.Value}";
            }
    }

    public void Dispose()
    {
        if (_query != 0) PdhCloseQuery(_query);
        if (_nvml) nvmlShutdown();
        _computer?.Close();
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)] struct PdhValue { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Value; }
    [StructLayout(LayoutKind.Sequential)] struct NvUtil { public uint Gpu, Mem; }
    [StructLayout(LayoutKind.Sequential)] struct NvMem { public uint Version; public ulong Total, Reserved, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] struct MemStatus { public uint Length, Load; public ulong Total, Avail, PT, PA, VT, VA, VE; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")] static extern uint PdhOpenQuery(string? src, IntPtr user, out IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")] static extern uint PdhAddEnglishCounter(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr q);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr c, uint fmt, IntPtr type, out PdhValue v);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr q);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStatus m);
    [DllImport("ntdll.dll")] static extern uint NtQuerySystemInformation(int cls, IntPtr buf, int len, out int needed);
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlShutdown();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr d);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr d, int kind, out uint t);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr d, out NvUtil u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr d, out uint milliwatts);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetClockInfo(IntPtr d, int kind, out uint mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeed(IntPtr d, out uint percent);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo_v2(IntPtr d, ref NvMem m);
}
