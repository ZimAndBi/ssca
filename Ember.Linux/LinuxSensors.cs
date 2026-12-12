using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;

namespace Ember;

/// Native Linux hardware sensor provider: /proc, /sys/class/hwmon, /sys/class/drm, RAPL, and libnvidia-ml.so.1.
public sealed class LinuxSensors : ISensorProvider
{
    public volatile Snapshot Current = Snapshot.Empty;
    Snapshot ISensorProvider.Current => Current;
    public volatile SensorInfo[] Raw = [];
    SensorInfo[] ISensorProvider.Raw => Raw;
    public volatile string LhmStatus = "running";
    string ISensorProvider.LhmStatus => LhmStatus;

    readonly Settings cfg;
    readonly AppWatch? apps;
    readonly Dictionary<string, float[]> rings = SensorCatalog.HistoryKeys.ToDictionary(k => k, _ => Enumerable.Repeat(float.NaN, Snapshot.HistoryLength).ToArray());
    readonly AutoResetEvent wake = new(false);
    Thread? thread;
    volatile bool stop;
    long seq;
    Dictionary<string, double> last = new();

    // CPU & RAPL delta state
    (ulong Busy, ulong Total)[] prevCpu = [];
    long prevRaplUj = -1;
    double prevRaplT;
    string? cpuName;

    // Network delta state
    string? netName;
    long lastRx, lastTx;
    double lastNetT, netPickAt;

    // NVML state
    bool nvmlTried, nvmlOk;
    readonly List<(IntPtr Handle, string Id, string Name)> nvmlGpus = new();

    public LinuxSensors(Settings cfg, AppWatch? apps = null)
    {
        this.cfg = cfg;
        this.apps = apps;
    }

    public void Start()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "Sensors", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    public void Reinit()
    {
        nvmlTried = false;
        wake.Set();
    }

    public void Dispose()
    {
        stop = true;
        wake.Set();
        thread?.Join(3000);
        if (nvmlOk) { try { Nvml.Shutdown(); } catch { } }
    }

    void Loop()
    {
        while (!stop)
        {
            double t0 = Clock.Now;
            if (SensorCatalog.Demo) { Current = Snapshot.Demo(t0); wake.WaitOne(1000); continue; }
            try { Sample(t0); }
            catch (Exception e) { Log.Error("sensors", e); }
            int ms = Math.Clamp(cfg.Interval, 250, 5000) - (int)((Clock.Now - t0) * 1000);
            wake.WaitOne(Math.Max(50, ms));
        }
    }

    void Sample(double now)
    {
        var s = new Snapshot { T = now, Interval = Math.Clamp(cfg.Interval, 250, 5000) / 1000.0 };
        var raw = new List<SensorInfo>();

        ReadCpu(s, now);
        ReadRam(s);
        ReadNet(s, now);
        if (seq % 10 == 0 || !last.ContainsKey("disk.total")) ReadDisk(s);
        else foreach (var k in new[] { "disk.total", "disk.free", "disk.used" }) if (last.TryGetValue(k, out var v)) s.V[k] = v;

        ReadHwmon(s, raw);
        ReadGpus(s, raw);
        ReadUptime(s);
        apps?.Merge(s);

        Raw = raw.ToArray();
        int slot = (int)(seq % Snapshot.HistoryLength);
        foreach (var (k, ring) in rings)
            ring[slot] = s.V.TryGetValue(k, out var v) ? (float)v : float.NaN;
        seq++;
        s.Seq = seq;
        foreach (var (k, ring) in rings)
        {
            var h = new float[Snapshot.HistoryLength];
            int start = (int)(seq % Snapshot.HistoryLength);
            Array.Copy(ring, start, h, 0, ring.Length - start);
            Array.Copy(ring, 0, h, ring.Length - start, start);
            s.H[k] = h;
        }
        last = s.V;
        Current = s;
    }

    void ReadCpu(Snapshot s, double now)
    {
        if (cpuName == null && File.Exists("/proc/cpuinfo"))
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name", StringComparison.Ordinal) || line.StartsWith("Model", StringComparison.Ordinal))
                {
                    int c = line.IndexOf(':');
                    if (c > 0) { cpuName = SensorCatalog.ShortName(line[(c + 1)..].Trim()); break; }
                }
            }
            cpuName ??= RuntimeInformation.ProcessArchitecture.ToString();
        }
        if (cpuName != null) s.S["cpu.name"] = cpuName;

        if (File.Exists("/proc/stat"))
        {
            var cur = new List<(ulong Busy, ulong Total)>();
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (!line.StartsWith("cpu", StringComparison.Ordinal)) break;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) continue;
                ulong user = ParseU(parts[1]), nice = ParseU(parts[2]), sys = ParseU(parts[3]), idle = ParseU(parts[4]);
                ulong iowait = parts.Length > 5 ? ParseU(parts[5]) : 0;
                ulong irq = parts.Length > 6 ? ParseU(parts[6]) : 0;
                ulong soft = parts.Length > 7 ? ParseU(parts[7]) : 0;
                ulong steal = parts.Length > 8 ? ParseU(parts[8]) : 0;
                ulong total = user + nice + sys + idle + iowait + irq + soft + steal;
                ulong busy = total - idle - iowait;
                cur.Add((busy, total));
            }
            if (prevCpu.Length == cur.Count && cur.Count > 0)
            {
                double maxThread = 0;
                for (int i = 0; i < cur.Count; i++)
                {
                    double dt = cur[i].Total - prevCpu[i].Total;
                    if (dt <= 0) continue;
                    double pct = Math.Clamp(100.0 * (cur[i].Busy - prevCpu[i].Busy) / dt, 0, 100);
                    if (i == 0) s.V["cpu.load"] = pct;
                    else { s.V[$"cpu.t{i}"] = pct; maxThread = Math.Max(maxThread, pct); }
                }
                if (cur.Count > 1) { s.V["cpu.threads"] = cur.Count - 1; s.V["cpu.loadmax"] = maxThread; }
            }
            prevCpu = cur.ToArray();
        }

        // CPU average frequency (MHz)
        double freqSum = 0; int freqCount = 0;
        const string cpuSys = "/sys/devices/system/cpu";
        if (Directory.Exists(cpuSys))
        {
            foreach (var d in Directory.EnumerateDirectories(cpuSys, "cpu[0-9]*"))
            {
                var p = Path.Combine(d, "cpufreq", "scaling_cur_freq");
                if (TryReadLong(p, out long khz) && khz > 0) { freqSum += khz / 1000.0; freqCount++; }
            }
        }
        if (freqCount > 0) s.V["cpu.clock"] = freqSum / freqCount;

        // CPU package power via RAPL
        const string rapl = "/sys/class/powercap/intel-rapl:0/energy_uj";
        if (TryReadLong(rapl, out long uj) && uj >= 0)
        {
            if (prevRaplUj >= 0 && now > prevRaplT && uj >= prevRaplUj)
                s.V["cpu.power"] = (uj - prevRaplUj) / 1e6 / (now - prevRaplT);
            prevRaplUj = uj;
            prevRaplT = now;
        }
    }

    static void ReadRam(Snapshot s)
    {
        if (!File.Exists("/proc/meminfo")) return;
        long totalKb = 0, availKb = 0;
        foreach (var line in File.ReadLines("/proc/meminfo"))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) totalKb = ParseKb(line);
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) availKb = ParseKb(line);
            if (totalKb > 0 && availKb > 0) break;
        }
        if (totalKb <= 0) return;
        const double GiB = 1024.0 * 1024.0;
        s.V["ram.total"] = totalKb / GiB;
        s.V["ram.free"] = availKb / GiB;
        s.V["ram.used"] = (totalKb - availKb) / GiB;
        s.V["ram.load"] = 100.0 * (totalKb - availKb) / totalKb;
    }

    void ReadNet(Snapshot s, double now)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces();
        NetworkInterface? ni = null;
        string want = cfg.Net;
        if (want != "auto") ni = all.FirstOrDefault(n => n.Name == want);
        else
        {
            if (netName != null && now < netPickAt) ni = all.FirstOrDefault(n => n.Name == netName && n.OperationalStatus == OperationalStatus.Up);
            if (ni == null)
            {
                ni = all.Where(n => n.OperationalStatus == OperationalStatus.Up && !IsVirtualNet(n)
                                    && n.GetIPProperties().GatewayAddresses.Count > 0)
                        .OrderByDescending(n => { var st = n.GetIPStatistics(); return st.BytesReceived + st.BytesSent; })
                        .FirstOrDefault()
                    ?? all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && !IsVirtualNet(n));
                netPickAt = now + 30;
            }
        }
        if (ni == null) return;
        var stats = ni.GetIPStatistics();
        long rx = stats.BytesReceived, tx = stats.BytesSent;
        if (ni.Name == netName && now > lastNetT)
        {
            double dt = now - lastNetT;
            s.V["net.down"] = Math.Max(0, (rx - lastRx) / dt);
            s.V["net.up"] = Math.Max(0, (tx - lastTx) / dt);
        }
        netName = ni.Name; lastRx = rx; lastTx = tx; lastNetT = now;
        s.S["net.name"] = ni.Name;
        var ip = ni.GetIPProperties().UnicastAddresses
            .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString();
        s.S["net.ip"] = ip ?? "--";
    }

    static bool IsVirtualNet(NetworkInterface n) =>
        n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
        || n.Name.StartsWith("docker", StringComparison.Ordinal) || n.Name.StartsWith("br-", StringComparison.Ordinal)
        || n.Name.StartsWith("veth", StringComparison.Ordinal) || n.Name.StartsWith("virbr", StringComparison.Ordinal)
        || n.Name.StartsWith("wg", StringComparison.Ordinal) || n.Name.StartsWith("tailscale", StringComparison.Ordinal);

    public static string[] NetworkNames() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => !IsVirtualNet(n))
            .Select(n => n.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    static void ReadDisk(Snapshot s)
    {
        try
        {
            var d = new DriveInfo("/");
            const double GiB = 1 << 30;
            s.V["disk.total"] = d.TotalSize / GiB;
            s.V["disk.free"] = d.AvailableFreeSpace / GiB;
            s.V["disk.used"] = 100.0 * (d.TotalSize - d.TotalFreeSpace) / d.TotalSize;
        }
        catch (Exception e) { Log.Error("disk", e); }
    }

    static void ReadUptime(Snapshot s)
    {
        if (File.Exists("/proc/uptime"))
        {
            var txt = File.ReadAllText("/proc/uptime").Split(' ')[0];
            if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            {
                s.S["sys.uptime"] = SensorCatalog.FormatUptime(TimeSpan.FromSeconds(sec));
                return;
            }
        }
        s.S["sys.uptime"] = SensorCatalog.FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    void ReadHwmon(Snapshot s, List<SensorInfo> raw)
    {
        const string hwRoot = "/sys/class/hwmon";
        double? cpuTemp = null, diskTemp = null;
        int diskCount = 0;

        if (Directory.Exists(hwRoot))
        {
            foreach (var hw in Directory.EnumerateDirectories(hwRoot).OrderBy(x => x, StringComparer.Ordinal))
            {
                var chip = TryReadStr(Path.Combine(hw, "name")) ?? Path.GetFileName(hw);
                foreach (var file in Directory.EnumerateFiles(hw, "*_input").OrderBy(x => x, StringComparer.Ordinal))
                {
                    var fname = Path.GetFileName(file);
                    var prefix = fname[..^6]; // e.g. temp1, fan1, power1
                    if (!TryReadLong(file, out long val)) continue;

                    string? label = TryReadStr(Path.Combine(hw, prefix + "_label")) ?? prefix;
                    string key = $"hwmon:{chip}/{prefix}";
                    double scaled; string unit;

                    if (prefix.StartsWith("temp", StringComparison.Ordinal)) { scaled = val / 1000.0; unit = "°C"; }
                    else if (prefix.StartsWith("fan", StringComparison.Ordinal)) { scaled = val; unit = "RPM"; }
                    else if (prefix.StartsWith("power", StringComparison.Ordinal)) { scaled = val / 1e6; unit = "W"; }
                    else if (prefix.StartsWith("in", StringComparison.Ordinal)) { scaled = val / 1000.0; unit = "V"; }
                    else if (prefix.StartsWith("freq", StringComparison.Ordinal)) { scaled = val / 1e6; unit = "MHz"; }
                    else continue;

                    s.V[key] = scaled;
                    raw.Add(new SensorInfo(key, $"{chip} · {label}", unit, "Hardware"));

                    if (unit == "°C" && scaled is > 0 and < 130)
                    {
                        if (chip is "k10temp" or "zenpower" or "coretemp" or "cpu_thermal")
                        {
                            if (label.Contains("Tctl", StringComparison.OrdinalIgnoreCase) || label.Contains("Tdie", StringComparison.OrdinalIgnoreCase)
                                || label.Contains("Package", StringComparison.OrdinalIgnoreCase) || cpuTemp == null)
                                cpuTemp = scaled;
                        }
                        else if (chip is "nvme" or "drivetemp")
                        {
                            diskCount++;
                            s.V[$"disk{diskCount}.temp"] = scaled;
                            if (diskTemp == null) { diskTemp = scaled; s.S["disk.name"] = chip; }
                        }
                    }
                    else if (unit == "W" && !s.V.ContainsKey("cpu.power") && chip is "amdgpu" == false && label.Contains("Package", StringComparison.OrdinalIgnoreCase))
                    {
                        s.V["cpu.power"] = scaled;
                    }
                }
            }
        }

        if (cpuTemp == null && Directory.Exists("/sys/class/thermal"))
        {
            foreach (var tz in Directory.EnumerateDirectories("/sys/class/thermal", "thermal_zone*"))
            {
                if (TryReadLong(Path.Combine(tz, "temp"), out long mc) && mc is > 0 and < 130000)
                {
                    cpuTemp = mc / 1000.0;
                    break;
                }
            }
        }

        if (cpuTemp != null) s.V["cpu.temp"] = cpuTemp.Value;
        if (diskTemp != null) s.V["disk.temp"] = diskTemp.Value;
    }

    void ReadGpus(Snapshot s, List<SensorInfo> raw)
    {
        var candidates = new List<(string Id, string Name, bool Discrete, Action Apply)>();

        // 1. NVIDIA via NVML
        if (!nvmlTried)
        {
            nvmlTried = true;
            try
            {
                if (Nvml.Init() == 0 && Nvml.DeviceGetCount(out uint count) == 0)
                {
                    nvmlOk = true;
                    for (uint i = 0; i < count; i++)
                        if (Nvml.DeviceGetHandleByIndex(i, out var h) == 0)
                            nvmlGpus.Add((h, $"nvml:{i}", Nvml.GetName(h) ?? $"NVIDIA GPU {i}"));
                }
            }
            catch { nvmlOk = false; }
        }
        if (nvmlOk)
        {
            foreach (var (h, id, name) in nvmlGpus)
            {
                s.S["gpuid:" + id] = name;
                candidates.Add((id, name, true, () => SampleNvml(h, name, s)));
            }
        }

        // 2. AMD / Intel via DRM sysfs
        const string drmRoot = "/sys/class/drm";
        if (Directory.Exists(drmRoot))
        {
            foreach (var card in Directory.EnumerateDirectories(drmRoot, "card[0-9]*").OrderBy(x => x, StringComparer.Ordinal))
            {
                if (Path.GetFileName(card).Contains('-')) continue;
                var dev = Path.Combine(card, "device");
                var vendor = TryReadStr(Path.Combine(dev, "vendor"));
                if (vendor is not ("0x1002" or "0x8086")) continue;
                var id = "drm:" + Path.GetFileName(card);
                var name = vendor == "0x1002" ? "AMD Radeon" : "Intel Graphics";
                s.S["gpuid:" + id] = name;
                bool discrete = File.Exists(Path.Combine(dev, "mem_info_vram_total")) && TryReadLong(Path.Combine(dev, "mem_info_vram_total"), out long vt) && vt > 2L << 30;
                candidates.Add((id, name, discrete, () => SampleDrm(dev, name, s)));
            }
        }

        if (candidates.Count == 0) return;
        var chosen = cfg.Gpu != "auto"
            ? candidates.FirstOrDefault(c => c.Id == cfg.Gpu)
            : default;
        if (chosen.Id == null)
            chosen = candidates.FirstOrDefault(c => c.Id.StartsWith("nvml:", StringComparison.Ordinal))
                is { Id: not null } nv ? nv
                : candidates.FirstOrDefault(c => c.Discrete) is { Id: not null } d ? d
                : candidates[0];
        chosen.Apply();
    }

    static void SampleNvml(IntPtr h, string name, Snapshot s)
    {
        s.S["gpu.name"] = SensorCatalog.ShortName(name);
        if (Nvml.DeviceGetUtilizationRates(h, out var util) == 0) s.V["gpu.load"] = util.Gpu;
        if (Nvml.DeviceGetTemperature(h, 0, out uint temp) == 0) s.V["gpu.temp"] = temp;
        if (Nvml.DeviceGetClockInfo(h, 0, out uint clk) == 0) s.V["gpu.clock"] = clk;
        if (Nvml.DeviceGetClockInfo(h, 2, out uint mclk) == 0) s.V["gpu.memclock"] = mclk;
        if (Nvml.DeviceGetPowerUsage(h, out uint mw) == 0) s.V["gpu.power"] = mw / 1000.0;
        if (Nvml.DeviceGetFanSpeed(h, out uint fan) == 0) s.V["gpu.fanpct"] = fan;
        if (Nvml.DeviceGetMemoryInfo(h, out var mem) == 0 && mem.Total > 0)
        {
            const double GiB = 1 << 30;
            s.V["gpu.vram.used"] = mem.Used / GiB;
            s.V["gpu.vram.total"] = mem.Total / GiB;
            s.V["gpu.vram"] = 100.0 * mem.Used / mem.Total;
        }
    }

    static void SampleDrm(string dev, string name, Snapshot s)
    {
        s.S["gpu.name"] = name;
        if (TryReadLong(Path.Combine(dev, "gpu_busy_percent"), out long busy)) s.V["gpu.load"] = busy;
        if (TryReadLong(Path.Combine(dev, "mem_info_vram_used"), out long vused)
            && TryReadLong(Path.Combine(dev, "mem_info_vram_total"), out long vtot) && vtot > 0)
        {
            const double GiB = 1 << 30;
            s.V["gpu.vram.used"] = vused / GiB;
            s.V["gpu.vram.total"] = vtot / GiB;
            s.V["gpu.vram"] = 100.0 * vused / vtot;
        }
        var hwDir = Path.Combine(dev, "hwmon");
        if (!Directory.Exists(hwDir)) return;
        var hm = Directory.EnumerateDirectories(hwDir).FirstOrDefault();
        if (hm == null) return;
        if (TryReadLong(Path.Combine(hm, "temp1_input"), out long t1)) s.V["gpu.temp"] = t1 / 1000.0;
        if (TryReadLong(Path.Combine(hm, "temp2_input"), out long t2)) s.V["gpu.hotspot"] = t2 / 1000.0;
        if (TryReadLong(Path.Combine(hm, "temp3_input"), out long t3)) s.V["gpu.memtemp"] = t3 / 1000.0;
        if (TryReadLong(Path.Combine(hm, "power1_average"), out long pw) || TryReadLong(Path.Combine(hm, "power1_input"), out pw)) s.V["gpu.power"] = pw / 1e6;
        if (TryReadLong(Path.Combine(hm, "fan1_input"), out long fan)) s.V["gpu.fan"] = fan;
        if (TryReadLong(Path.Combine(hm, "pwm1"), out long pwm)) s.V["gpu.fanpct"] = pwm * 100.0 / 255.0;
        if (TryReadLong(Path.Combine(hm, "freq1_input"), out long f1)) s.V["gpu.clock"] = f1 / 1e6;
        if (TryReadLong(Path.Combine(hm, "freq2_input"), out long f2)) s.V["gpu.memclock"] = f2 / 1e6;
    }

    static ulong ParseU(string s) => ulong.TryParse(s, out var v) ? v : 0;
    static long ParseKb(string line)
    {
        foreach (var tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (long.TryParse(tok, out long v)) return v;
        return 0;
    }
    static bool TryReadLong(string path, out long v)
    {
        v = 0;
        try { return File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out v); }
        catch { return false; }
    }
    static string? TryReadStr(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }

    static class Nvml
    {
        const string Lib = "libnvidia-ml.so.1";
        [StructLayout(LayoutKind.Sequential)] public struct Utilization { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)] public struct Memory { public ulong Total, Free, Used; }

        [DllImport(Lib, EntryPoint = "nvmlInit_v2")] public static extern int Init();
        [DllImport(Lib, EntryPoint = "nvmlShutdown")] public static extern int Shutdown();
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetCount_v2")] public static extern int DeviceGetCount(out uint count);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] public static extern int DeviceGetHandleByIndex(uint index, out IntPtr device);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetName")] static extern int DeviceGetName(IntPtr device, byte[] name, uint len);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetUtilizationRates")] public static extern int DeviceGetUtilizationRates(IntPtr device, out Utilization util);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetTemperature")] public static extern int DeviceGetTemperature(IntPtr device, int sensorType, out uint temp);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetClockInfo")] public static extern int DeviceGetClockInfo(IntPtr device, int type, out uint clock);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetPowerUsage")] public static extern int DeviceGetPowerUsage(IntPtr device, out uint milliWatts);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetFanSpeed")] public static extern int DeviceGetFanSpeed(IntPtr device, out uint speed);
        [DllImport(Lib, EntryPoint = "nvmlDeviceGetMemoryInfo")] public static extern int DeviceGetMemoryInfo(IntPtr device, out Memory mem);

        public static string? GetName(IntPtr h)
        {
            var buf = new byte[96];
            if (DeviceGetName(h, buf, (uint)buf.Length) != 0) return null;
            int n = Array.IndexOf(buf, (byte)0);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n < 0 ? buf.Length : n);
        }
    }
}
