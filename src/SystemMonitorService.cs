using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DeskBox
{
    public class DiskMetric
    {
        public string Name;
        public double UsedGB;
        public double FreeGB;
        public double TotalGB;
        public double UsedPercent;
    }

    public class SystemSnapshot
    {
        public string CpuName;
        public double CpuPercent;
        public double CpuGhz;
        public bool HasCpuTemp;
        public double CpuTempC;

        public bool HasGpu;
        public string GpuName;
        public double GpuPercent;
        public bool HasGpuTemp;
        public double GpuTempC;
        public double GpuVramUsedGB;
        public double GpuVramTotalGB;
        public bool HasGpuFan;
        public int GpuFanPercent;
        public bool HasGpuFanRpm;
        public int GpuFanRpm;
        public bool HasGpuPower;
        public double GpuPowerWatts;

        public double RamPercent;
        public double RamUsedGB;
        public double RamTotalGB;

        public double NetDownBytesPerSec;
        public double NetUpBytesPerSec;
        public string ActiveNicName;

        public List<DiskMetric> Disks;
        public TimeSpan Uptime;

        public double[] CpuHistory;
        public double[] GpuHistory;
        public double[] NetDownHistory;
        public double[] NetUpHistory;
    }

    /// <summary>
    /// Ultra-lightweight native Windows hardware monitor (zero kernel drivers, zero UAC, zero child processes).
    /// Reads CPU via GetSystemTimes + CallNtPowerInformation, GPU via direct nvml.dll P/Invoke,
    /// RAM via GlobalMemoryStatusEx, Network via physical-only NIC delta, and Disks via DriveInfo.
    /// Automatically reads CPU temperature if HWiNFO64 shared memory is active.
    /// </summary>
    public class SystemMonitorService : IDisposable
    {
        private const int HistoryCapacity = 28;

        // Win32 CPU / Memory / Power / Uptime P/Invoke
        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
            public ulong ToUInt64() { return ((ulong)dwHighDateTime << 32) | dwLowDateTime; }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(
            int InformationLevel,
            IntPtr lpInputBuffer,
            uint nInputBufferSize,
            IntPtr lpOutputBuffer,
            uint nOutputBufferSize);

        // Dynamic NVML loader (works seamlessly on NVIDIA GPUs; degrades gracefully on AMD/Intel systems)
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlUtilization
        {
            public uint Gpu;
            public uint Memory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlMemory
        {
            public ulong Total;
            public ulong Free;
            public ulong Used;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInitDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdownDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetCountDelegate(out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetNameDelegate(IntPtr device, StringBuilder name, uint length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetUtilizationRatesDelegate(IntPtr device, out NvmlUtilization util);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, uint sensorType, out uint temp);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetMemoryInfoDelegate(IntPtr device, out NvmlMemory memory);
        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlFanSpeedInfo
        {
            public uint Version;
            public uint Fan;
            public uint Speed;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetFanSpeedDelegate(IntPtr device, out uint speed);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetFanSpeedRpmDelegate(IntPtr device, ref NvmlFanSpeedInfo fanSpeedInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr device, out uint powerMw);

        private IntPtr _nvmlModule = IntPtr.Zero;
        private bool _nvmlInitialized = false;
        private IntPtr _nvmlDevice = IntPtr.Zero;
        private NvmlShutdownDelegate _nvmlShutdown;
        private NvmlDeviceGetUtilizationRatesDelegate _nvmlGetUtil;
        private NvmlDeviceGetTemperatureDelegate _nvmlGetTemp;
        private NvmlDeviceGetMemoryInfoDelegate _nvmlGetMem;
        private NvmlDeviceGetFanSpeedDelegate _nvmlGetFan;
        private NvmlDeviceGetFanSpeedRpmDelegate _nvmlGetFanRpm;
        private NvmlDeviceGetPowerUsageDelegate _nvmlGetPower;

        // Cached static metadata
        private readonly string _cpuName;
        private readonly double _cpuBaseGhz;
        private string _gpuName = "";

        // Delta tracking for CPU and Network
        private bool _hasPrevCpu = false;
        private ulong _prevIdle = 0;
        private ulong _prevKernel = 0;
        private ulong _prevUser = 0;

        private bool _hasPrevNet = false;
        private long _prevNetRecv = 0;
        private long _prevNetSent = 0;
        private readonly Stopwatch _netWatch = new Stopwatch();
        private string _lastNicName = "";

        // Cached disks refreshed every 10 samples
        private int _diskTick = 0;
        private List<DiskMetric> _cachedDisks = new List<DiskMetric>();

        // Rolling history rings
        private readonly Queue<double> _cpuHist = new Queue<double>();
        private readonly Queue<double> _gpuHist = new Queue<double>();
        private readonly Queue<double> _netDownHist = new Queue<double>();
        private readonly Queue<double> _netUpHist = new Queue<double>();

        private static readonly string[] VirtualNicKeywords = new string[]
        {
            "meta", "clash", "mihomo", "sing-box", "tunnel", "wintun", "tap-", "utun",
            "tailscale", "zerotier", "vethernet", "hyper-v", "vmware", "virtualbox",
            "loopback", "npcap", "wireguard", "nordlynx", "radmin", "hamachi",
            "teredo", "isatap", "6to4", "wan miniport", "bluetooth", "virtual"
        };

        public SystemMonitorService()
        {
            _cpuName = ReadFriendlyCpuName();
            _cpuBaseGhz = ReadBaseCpuGhz();
            InitNvml();

            for (int i = 0; i < HistoryCapacity; i++)
            {
                _cpuHist.Enqueue(0);
                _gpuHist.Enqueue(0);
                _netDownHist.Enqueue(0);
                _netUpHist.Enqueue(0);
            }

            // Prime first baseline sample
            FILETIME idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                _prevIdle = idle.ToUInt64();
                _prevKernel = kernel.ToUInt64();
                _prevUser = user.ToUInt64();
                _hasPrevCpu = true;
            }
            SampleNetworkTotals(out _prevNetRecv, out _prevNetSent, out _lastNicName);
            _hasPrevNet = true;
            _netWatch.Start();
            RefreshDisks();
        }

        private void InitNvml()
        {
            try
            {
                string sysNvml = Path.Combine(Environment.SystemDirectory, "nvml.dll");
                if (File.Exists(sysNvml))
                {
                    _nvmlModule = LoadLibrary(sysNvml);
                }
                if (_nvmlModule == IntPtr.Zero)
                {
                    string altNvml = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        @"NVIDIA Corporation\NVSMI\nvml.dll");
                    if (File.Exists(altNvml))
                    {
                        _nvmlModule = LoadLibrary(altNvml);
                    }
                }
                if (_nvmlModule == IntPtr.Zero) return;

                NvmlInitDelegate initFn = GetNvmlProc<NvmlInitDelegate>("nvmlInit_v2");
                _nvmlShutdown = GetNvmlProc<NvmlShutdownDelegate>("nvmlShutdown");
                NvmlDeviceGetCountDelegate countFn = GetNvmlProc<NvmlDeviceGetCountDelegate>("nvmlDeviceGetCount_v2");
                NvmlDeviceGetHandleByIndexDelegate handleFn = GetNvmlProc<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2");
                NvmlDeviceGetNameDelegate nameFn = GetNvmlProc<NvmlDeviceGetNameDelegate>("nvmlDeviceGetName");
                _nvmlGetUtil = GetNvmlProc<NvmlDeviceGetUtilizationRatesDelegate>("nvmlDeviceGetUtilizationRates");
                _nvmlGetTemp = GetNvmlProc<NvmlDeviceGetTemperatureDelegate>("nvmlDeviceGetTemperature");
                _nvmlGetMem = GetNvmlProc<NvmlDeviceGetMemoryInfoDelegate>("nvmlDeviceGetMemoryInfo");
                _nvmlGetFan = GetNvmlProc<NvmlDeviceGetFanSpeedDelegate>("nvmlDeviceGetFanSpeed");
                _nvmlGetFanRpm = GetNvmlProc<NvmlDeviceGetFanSpeedRpmDelegate>("nvmlDeviceGetFanSpeedRPM");
                _nvmlGetPower = GetNvmlProc<NvmlDeviceGetPowerUsageDelegate>("nvmlDeviceGetPowerUsage");

                if (initFn == null || countFn == null || handleFn == null) return;
                if (initFn() != 0) return;
                _nvmlInitialized = true;

                uint count;
                if (countFn(out count) == 0 && count > 0)
                {
                    IntPtr dev;
                    if (handleFn(0, out dev) == 0 && dev != IntPtr.Zero)
                    {
                        _nvmlDevice = dev;
                        if (nameFn != null)
                        {
                            StringBuilder sb = new StringBuilder(128);
                            if (nameFn(_nvmlDevice, sb, 128) == 0)
                            {
                                _gpuName = CleanGpuName(sb.ToString());
                            }
                        }
                    }
                }
            }
            catch
            {
                _nvmlDevice = IntPtr.Zero;
            }
        }

        private T GetNvmlProc<T>(string name) where T : class
        {
            if (_nvmlModule == IntPtr.Zero) return null;
            IntPtr ptr = GetProcAddress(_nvmlModule, name);
            if (ptr == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(ptr, typeof(T)) as T;
        }

        public SystemSnapshot Sample()
        {
            SystemSnapshot s = new SystemSnapshot();
            s.CpuName = _cpuName;
            s.CpuPercent = SampleCpuPercent();
            s.CpuGhz = SampleCpuGhz();

            double hwCpuTemp;
            if (TryReadDeskBoxSensorTemp(out hwCpuTemp) || TryReadHWiNfoCpuTemp(out hwCpuTemp))
            {
                s.HasCpuTemp = true;
                s.CpuTempC = hwCpuTemp;
            }

            // GPU (NVML direct)
            if (_nvmlDevice != IntPtr.Zero)
            {
                s.HasGpu = true;
                s.GpuName = string.IsNullOrEmpty(_gpuName) ? "NVIDIA GPU" : _gpuName;

                if (_nvmlGetUtil != null)
                {
                    NvmlUtilization util;
                    if (_nvmlGetUtil(_nvmlDevice, out util) == 0)
                    {
                        s.GpuPercent = Math.Max(0, Math.Min(100, (double)util.Gpu));
                    }
                }
                if (_nvmlGetTemp != null)
                {
                    uint temp;
                    if (_nvmlGetTemp(_nvmlDevice, 0, out temp) == 0 && temp > 0 && temp < 130)
                    {
                        s.HasGpuTemp = true;
                        s.GpuTempC = temp;
                    }
                }
                if (_nvmlGetMem != null)
                {
                    NvmlMemory mem;
                    if (_nvmlGetMem(_nvmlDevice, out mem) == 0 && mem.Total > 0)
                    {
                        const double gb = 1024.0 * 1024.0 * 1024.0;
                        s.GpuVramUsedGB = mem.Used / gb;
                        s.GpuVramTotalGB = mem.Total / gb;
                    }
                }
                if (_nvmlGetFan != null)
                {
                    uint fan;
                    if (_nvmlGetFan(_nvmlDevice, out fan) == 0 && fan <= 100)
                    {
                        s.HasGpuFan = true;
                        s.GpuFanPercent = (int)fan;
                    }
                }
                if (_nvmlGetFanRpm != null)
                {
                    NvmlFanSpeedInfo fi = new NvmlFanSpeedInfo
                    {
                        Version = (1u << 24) | (uint)Marshal.SizeOf(typeof(NvmlFanSpeedInfo)),
                        Fan = 0,
                        Speed = 0
                    };
                    if (_nvmlGetFanRpm(_nvmlDevice, ref fi) == 0 && fi.Speed <= 12000)
                    {
                        s.HasGpuFanRpm = true;
                        s.GpuFanRpm = (int)fi.Speed;
                    }
                }
                if (_nvmlGetPower != null)
                {
                    uint mw;
                    if (_nvmlGetPower(_nvmlDevice, out mw) == 0 && mw > 0 && mw < 1500000)
                    {
                        s.HasGpuPower = true;
                        s.GpuPowerWatts = mw / 1000.0;
                    }
                }
            }

            // RAM
            SampleMemory(out s.RamPercent, out s.RamUsedGB, out s.RamTotalGB);

            // Network
            long curRecv, curSent;
            string nicName;
            SampleNetworkTotals(out curRecv, out curSent, out nicName);
            double elapsedSec = _netWatch.Elapsed.TotalSeconds;
            if (_hasPrevNet && elapsedSec >= 0.15)
            {
                long dRecv = curRecv - _prevNetRecv;
                long dSent = curSent - _prevNetSent;
                s.NetDownBytesPerSec = (dRecv > 0) ? (dRecv / elapsedSec) : 0;
                s.NetUpBytesPerSec = (dSent > 0) ? (dSent / elapsedSec) : 0;
            }
            _prevNetRecv = curRecv;
            _prevNetSent = curSent;
            _hasPrevNet = true;
            _netWatch.Restart();
            s.ActiveNicName = string.IsNullOrEmpty(nicName) ? _lastNicName : nicName;
            _lastNicName = s.ActiveNicName;

            // Disks (refresh every ~10 ticks)
            _diskTick++;
            if (_diskTick >= 10)
            {
                _diskTick = 0;
                RefreshDisks();
            }
            s.Disks = _cachedDisks;
            s.Uptime = TimeSpan.FromMilliseconds(GetTickCount64());

            // Update history queues
            PushHistory(_cpuHist, s.CpuPercent);
            PushHistory(_gpuHist, s.HasGpu ? s.GpuPercent : 0);
            PushHistory(_netDownHist, s.NetDownBytesPerSec);
            PushHistory(_netUpHist, s.NetUpBytesPerSec);

            s.CpuHistory = _cpuHist.ToArray();
            s.GpuHistory = _gpuHist.ToArray();
            s.NetDownHistory = _netDownHist.ToArray();
            s.NetUpHistory = _netUpHist.ToArray();

            return s;
        }

        private static void PushHistory(Queue<double> q, double val)
        {
            q.Enqueue(val);
            while (q.Count > HistoryCapacity) q.Dequeue();
        }

        private double SampleCpuPercent()
        {
            FILETIME idleFt, kernelFt, userFt;
            if (!GetSystemTimes(out idleFt, out kernelFt, out userFt)) return 0;

            ulong idle = idleFt.ToUInt64();
            ulong kernel = kernelFt.ToUInt64();
            ulong user = userFt.ToUInt64();

            double pct = 0;
            if (_hasPrevCpu)
            {
                ulong dIdle = idle - _prevIdle;
                ulong dKernel = kernel - _prevKernel;
                ulong dUser = user - _prevUser;
                ulong total = dKernel + dUser;
                if (total > 0 && total >= dIdle)
                {
                    pct = (double)(total - dIdle) * 100.0 / (double)total;
                }
            }

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return Math.Max(0, Math.Min(100, pct));
        }

        private double SampleCpuGhz()
        {
            try
            {
                int procCount = Math.Max(1, Environment.ProcessorCount);
                int structSize = Marshal.SizeOf(typeof(PROCESSOR_POWER_INFORMATION));
                int bufSize = structSize * procCount;
                IntPtr ptr = Marshal.AllocHGlobal(bufSize);
                try
                {
                    uint status = CallNtPowerInformation(11, IntPtr.Zero, 0, ptr, (uint)bufSize);
                    if (status == 0)
                    {
                        double sumMhz = 0;
                        int valid = 0;
                        for (int i = 0; i < procCount; i++)
                        {
                            IntPtr itemPtr = new IntPtr(ptr.ToInt64() + (long)i * structSize);
                            PROCESSOR_POWER_INFORMATION info = (PROCESSOR_POWER_INFORMATION)Marshal.PtrToStructure(
                                itemPtr, typeof(PROCESSOR_POWER_INFORMATION));
                            if (info.CurrentMhz > 200 && info.CurrentMhz < 9000)
                            {
                                sumMhz += info.CurrentMhz;
                                valid++;
                            }
                        }
                        if (valid > 0)
                        {
                            return (sumMhz / valid) / 1000.0;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
            catch { }
            return _cpuBaseGhz;
        }

        private static void SampleMemory(out double percent, out double usedGB, out double totalGB)
        {
            percent = 0;
            usedGB = 0;
            totalGB = 0;
            try
            {
                MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
                mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
                {
                    const double gb = 1024.0 * 1024.0 * 1024.0;
                    totalGB = mem.ullTotalPhys / gb;
                    usedGB = (mem.ullTotalPhys - mem.ullAvailPhys) / gb;
                    percent = (usedGB / totalGB) * 100.0;
                }
            }
            catch { }
        }

        private static void SampleNetworkTotals(out long totalRecv, out long totalSent, out string primaryNic)
        {
            totalRecv = 0;
            totalSent = 0;
            primaryNic = "";
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                List<NetworkInterface> physical = new List<NetworkInterface>();
                List<NetworkInterface> fallback = new List<NetworkInterface>();

                foreach (NetworkInterface ni in nics)
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    fallback.Add(ni);

                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string combo = ((ni.Name ?? "") + " " + (ni.Description ?? "")).ToLowerInvariant();
                    bool isVirtual = false;
                    for (int i = 0; i < VirtualNicKeywords.Length; i++)
                    {
                        if (combo.Contains(VirtualNicKeywords[i]))
                        {
                            isVirtual = true;
                            break;
                        }
                    }
                    if (!isVirtual)
                    {
                        physical.Add(ni);
                    }
                }

                List<NetworkInterface> targetList = (physical.Count > 0) ? physical : fallback;
                long bestTraffic = -1;
                foreach (NetworkInterface ni in targetList)
                {
                    try
                    {
                        IPv4InterfaceStatistics stats = ni.GetIPv4Statistics();
                        totalRecv += stats.BytesReceived;
                        totalSent += stats.BytesSent;
                        long sum = stats.BytesReceived + stats.BytesSent;
                        if (sum > bestTraffic)
                        {
                            bestTraffic = sum;
                            primaryNic = ni.Name ?? "";
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void RefreshDisks()
        {
            List<DiskMetric> list = new List<DiskMetric>();
            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                const double gb = 1024.0 * 1024.0 * 1024.0;
                foreach (DriveInfo d in drives)
                {
                    try
                    {
                        if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                        if (d.TotalSize <= 0) continue;
                        double total = d.TotalSize / gb;
                        double free = d.AvailableFreeSpace / gb;
                        double used = Math.Max(0, total - free);
                        DiskMetric m = new DiskMetric();
                        m.Name = d.Name.TrimEnd('\\');
                        m.TotalGB = total;
                        m.FreeGB = free;
                        m.UsedGB = used;
                        m.UsedPercent = (used / total) * 100.0;
                        list.Add(m);
                    }
                    catch { }
                }
            }
            catch { }
            _cachedDisks = list;
        }

        /// <summary>
        /// Reads CPU temperature published by DeskBox's optional lightweight PawnIO sensor helper
        /// (shared memory "Global\DeskBox_CpuTemp_SM1": [int32 magic 0x4442544D][int64 utcTicks][double tempC]).
        /// </summary>
        private static bool TryReadDeskBoxSensorTemp(out double tempC)
        {
            tempC = 0;
            try
            {
                using (MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(@"Global\DeskBox_CpuTemp_SM1", MemoryMappedFileRights.Read))
                using (MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, 24, MemoryMappedFileAccess.Read))
                {
                    int magic = acc.ReadInt32(0);
                    if (magic != 0x4442544D) return false; // "DBTM"
                    long ticks = acc.ReadInt64(4);
                    double val = acc.ReadDouble(12);
                    TimeSpan age = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
                    if (age.TotalSeconds <= 10.0 && val > 5.0 && val < 120.0)
                    {
                        tempC = val;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Zero-driver passive reader for HWiNFO64 Shared Memory (Global\HWiNFO_SENS_SM2).
        /// If user is running HWiNFO in the background, DeskBox seamlessly picks up real CPU package temp!
        /// </summary>
        private static bool TryReadHWiNfoCpuTemp(out double tempC)
        {
            tempC = 0;
            try
            {
                using (MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    uint sig = acc.ReadUInt32(0);
                    if (sig != 0x53695748) return false; // "HWiS"
                    uint offsetReading = acc.ReadUInt32(28);
                    uint sizeReading = acc.ReadUInt32(32);
                    uint numReading = acc.ReadUInt32(36);
                    if (numReading == 0 || numReading > 2048 || sizeReading < 280) return false;

                    byte[] labelBuf = new byte[128];
                    double fallbackTemp = 0;
                    for (uint i = 0; i < numReading; i++)
                    {
                        long pos = (long)offsetReading + (long)i * sizeReading;
                        int sensorType = acc.ReadInt32(pos); // 1 = SENSOR_TYPE_TEMP
                        if (sensorType != 1) continue;

                        acc.ReadArray(pos + 12, labelBuf, 0, 128);
                        string label = ReadNullTerminatedAscii(labelBuf);
                        double val = acc.ReadDouble(pos + 284);
                        if (val <= 5 || val >= 120) continue;

                        string lower = label.ToLowerInvariant();
                        if (lower.Contains("cpu (tctl/tdie)") || lower.Contains("cpu package") || lower.Contains("core max"))
                        {
                            tempC = val;
                            return true;
                        }
                        if (fallbackTemp == 0 && (lower.Contains("cpu") || lower.Contains("tdie") || lower.Contains("tctl")))
                        {
                            fallbackTemp = val;
                        }
                    }
                    if (fallbackTemp > 0)
                    {
                        tempC = fallbackTemp;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static string ReadNullTerminatedAscii(byte[] buf)
        {
            int len = 0;
            while (len < buf.Length && buf[len] != 0) len++;
            return Encoding.ASCII.GetString(buf, 0, len);
        }

        private static string ReadFriendlyCpuName()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false))
                {
                    if (key != null)
                    {
                        string raw = (key.GetValue("ProcessorNameString") as string) ?? "";
                        return CleanCpuName(raw);
                    }
                }
            }
            catch { }
            return "CPU";
        }

        private static double ReadBaseCpuGhz()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false))
                {
                    if (key != null)
                    {
                        object mhz = key.GetValue("~MHz");
                        if (mhz != null) return Convert.ToDouble(mhz) / 1000.0;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static string CleanCpuName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "CPU";
            string s = raw.Trim();
            string[] strip = new string[]
            {
                "(R)", "(TM)", "AMD ", "Intel ",
                "32-Core Processor", "24-Core Processor", "16-Core Processor",
                "12-Core Processor", "10-Core Processor", "8-Core Processor",
                "6-Core Processor", "4-Core Processor", "2-Core Processor",
                "Core ", "Processor", "CPU"
            };
            for (int i = 0; i < strip.Length; i++)
            {
                s = s.Replace(strip[i], " ");
            }
            int atIdx = s.IndexOf('@');
            if (atIdx > 0) s = s.Substring(0, atIdx);
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            s = s.Trim();
            return string.IsNullOrEmpty(s) ? "CPU" : s;
        }

        private static string CleanGpuName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "GPU";
            string s = raw.Trim();
            s = s.Replace("NVIDIA GeForce ", "").Replace("NVIDIA ", "").Replace("AMD Radeon ", "Radeon ");
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.Trim();
        }

        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec < 1024.0)
                return string.Format("{0:0} B/s", Math.Max(0, bytesPerSec));
            double kb = bytesPerSec / 1024.0;
            if (kb < 1024.0)
                return string.Format("{0:0.0} KB/s", kb);
            double mb = kb / 1024.0;
            if (mb < 100.0)
                return string.Format("{0:0.00} MB/s", mb);
            return string.Format("{0:0.0} MB/s", mb);
        }

        public static string FormatShortSpeed(double bytesPerSec)
        {
            if (bytesPerSec < 1024.0) return "0K";
            double kb = bytesPerSec / 1024.0;
            if (kb < 1024.0) return string.Format("{0:0}K", kb);
            return string.Format("{0:0.0}M", kb / 1024.0);
        }

        public void Dispose()
        {
            try
            {
                if (_nvmlInitialized && _nvmlShutdown != null)
                {
                    _nvmlShutdown();
                    _nvmlInitialized = false;
                }
            }
            catch { }
            try
            {
                if (_nvmlModule != IntPtr.Zero)
                {
                    FreeLibrary(_nvmlModule);
                    _nvmlModule = IntPtr.Zero;
                }
            }
            catch { }
        }
    }
}
