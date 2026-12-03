using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DeskBox
{
    public enum FanProfileMode
    {
        Unknown = 0,
        Silent = 1,
        Balanced = 2,
        Turbo = 3
    }

    public class FanControlStatus
    {
        public bool IsInstalled;
        public bool IsRunning;
        public FanProfileMode ActiveMode;
        public string ActiveConfigName;
    }

    public struct FanSpeedReadout
    {
        public bool HasCpuRpm;
        public int CpuRpm;
        public bool HasCaseRpm;
        public int CaseRpm;
        public bool HasGpuRpm;
        public int GpuRpm;
    }

    /// <summary>
    /// Lightweight zero-UAC bridge to FanControl (asInvoker IPC via FanControl.exe -c <config>).
    /// Auto-detects FanControl installation, reads active profile from Configurations\CACHE using mtime caching,
    /// hot-switches Silent / Balanced / Turbo profiles on a background thread without popping up windows,
    /// and computes calibrated real-time fan RPMs (combining direct NVML GPU RPM + FanControl's measured calibration tables).
    /// </summary>
    public static class FanControlBridge
    {
        private sealed class CurvePoint
        {
            public double X;
            public double Y;
        }

        private sealed class ParsedChannel
        {
            public bool UsesGpuTemp;
            public double StepUp = 4.0;
            public double StepDown = 3.0;
            public List<CurvePoint> CurvePoints = new List<CurvePoint>();
            public List<CurvePoint> Calibration = new List<CurvePoint>();
            public bool HasSmoothed;
            public double CurrentPct;
        }

        private static readonly object SwitchLock = new object();
        private static string _cachedExePath = null;
        private static DateTime _lastExeProbeUtc = DateTime.MinValue;

        private static DateTime _lastCacheWriteUtc = DateTime.MinValue;
        private static string _cachedConfigFile = "";
        private static DateTime _lastProcCheckUtc = DateTime.MinValue;
        private static bool _cachedRunning = false;
        private static FanProfileMode _pendingMode = FanProfileMode.Unknown;
        private static DateTime _pendingUntilUtc = DateTime.MinValue;

        // Cached active profile curves + hardware calibration tables
        private static string _loadedCfgPath = "";
        private static DateTime _loadedCfgWriteUtc = DateTime.MinValue;
        private static ParsedChannel _cpuChan = null;
        private static ParsedChannel _caseChan = null;
        private static ParsedChannel _gpuChan = null;
        private static DateTime _lastEvalUtc = DateTime.MinValue;

        public static string FindFanControlExe()
        {
            if (_cachedExePath != null && File.Exists(_cachedExePath))
                return _cachedExePath;

            if ((DateTime.UtcNow - _lastExeProbeUtc).TotalSeconds < 10.0)
                return _cachedExePath;

            _lastExeProbeUtc = DateTime.UtcNow;

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string[] candidates = new string[]
            {
                Path.Combine(localApp, @"Programs\FanControl\FanControl.exe"),
                Path.Combine(progFiles, @"FanControl\FanControl.exe"),
                @"C:\FanControl\FanControl.exe"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    _cachedExePath = candidates[i];
                    return _cachedExePath;
                }
            }

            try
            {
                Process[] procs = Process.GetProcessesByName("FanControl");
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        string p = procs[i].MainModule.FileName;
                        if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        {
                            _cachedExePath = p;
                            return _cachedExePath;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { procs[i].Dispose(); } catch { }
                    }
                }
            }
            catch { }

            return null;
        }

        public static FanControlStatus GetStatus()
        {
            FanControlStatus st = new FanControlStatus();
            string exe = FindFanControlExe();
            if (string.IsNullOrEmpty(exe))
            {
                st.IsInstalled = false;
                return st;
            }

            st.IsInstalled = true;
            if ((DateTime.UtcNow - _lastProcCheckUtc).TotalSeconds >= 4.0)
            {
                _lastProcCheckUtc = DateTime.UtcNow;
                try
                {
                    Process[] procs = Process.GetProcessesByName("FanControl");
                    _cachedRunning = procs.Length > 0;
                    for (int i = 0; i < procs.Length; i++)
                    {
                        try { procs[i].Dispose(); } catch { }
                    }
                }
                catch
                {
                    _cachedRunning = false;
                }
            }
            st.IsRunning = _cachedRunning;

            if (_pendingMode != FanProfileMode.Unknown && DateTime.UtcNow < _pendingUntilUtc)
            {
                st.ActiveMode = _pendingMode;
                st.ActiveConfigName = GetConfigFileName(_pendingMode);
                return st;
            }

            string cfgDir = Path.Combine(Path.GetDirectoryName(exe), "Configurations");
            string cachePath = Path.Combine(cfgDir, "CACHE");
            if (File.Exists(cachePath))
            {
                try
                {
                    DateTime wt = File.GetLastWriteTimeUtc(cachePath);
                    if (wt != _lastCacheWriteUtc)
                    {
                        string raw = File.ReadAllText(cachePath);
                        Match m = Regex.Match(raw, "\"CurrentConfigFileName\"\\s*:\\s*\"([^\"]+)\"");
                        if (m.Success)
                        {
                            _cachedConfigFile = m.Groups[1].Value;
                            _lastCacheWriteUtc = wt;
                        }
                    }
                }
                catch { }
            }

            st.ActiveConfigName = _cachedConfigFile;
            st.ActiveMode = ParseModeFromConfig(_cachedConfigFile);
            return st;
        }

        public static FanSpeedReadout EvaluateSpeeds(SystemSnapshot snap, FanControlStatus st)
        {
            FanSpeedReadout r = new FanSpeedReadout();
            if (snap == null) return r;

            // 1. GPU RPM: prefer 100% real hardware NVML tachometer RPM when available
            if (snap.HasGpuFanRpm)
            {
                r.HasGpuRpm = true;
                r.GpuRpm = snap.GpuFanRpm;
            }

            if (st == null || !st.IsInstalled) return r;

            string exe = FindFanControlExe();
            if (string.IsNullOrEmpty(exe)) return r;
            string cfgName = string.IsNullOrEmpty(st.ActiveConfigName) ? "userConfig.json" : st.ActiveConfigName;
            string cfgPath = Path.Combine(Path.Combine(Path.GetDirectoryName(exe), "Configurations"), cfgName);
            EnsureProfileParsed(cfgPath);

            DateTime now = DateTime.UtcNow;
            double dt = (_lastEvalUtc == DateTime.MinValue) ? 1.0 : Math.Max(0.2, Math.Min(3.0, (now - _lastEvalUtc).TotalSeconds));
            _lastEvalUtc = now;

            if (_cpuChan != null)
            {
                double temp = _cpuChan.UsesGpuTemp ? (snap.HasGpuTemp ? snap.GpuTempC : 48.0) : (snap.HasCpuTemp ? snap.CpuTempC : 48.0);
                int rpm = EvalChannelRpm(_cpuChan, temp, dt);
                if (rpm >= 0) { r.HasCpuRpm = true; r.CpuRpm = rpm; }
            }
            if (_caseChan != null)
            {
                double temp = _caseChan.UsesGpuTemp ? (snap.HasGpuTemp ? snap.GpuTempC : 48.0) : (snap.HasCpuTemp ? snap.CpuTempC : 48.0);
                int rpm = EvalChannelRpm(_caseChan, temp, dt);
                if (rpm >= 0) { r.HasCaseRpm = true; r.CaseRpm = rpm; }
            }
            if (!r.HasGpuRpm && _gpuChan != null)
            {
                double pct = snap.HasGpuFan ? (double)snap.GpuFanPercent : Interpolate(_gpuChan.CurvePoints, snap.HasGpuTemp ? snap.GpuTempC : 48.0);
                int rpm = (int)Math.Round(Interpolate(_gpuChan.Calibration, pct));
                if (rpm >= 0) { r.HasGpuRpm = true; r.GpuRpm = rpm; }
            }

            return r;
        }

        private static int EvalChannelRpm(ParsedChannel ch, double tempC, double dtSec)
        {
            if (ch.CurvePoints.Count == 0 || ch.Calibration.Count == 0) return -1;
            double targetPct = Interpolate(ch.CurvePoints, tempC);
            if (!ch.HasSmoothed)
            {
                ch.CurrentPct = targetPct;
                ch.HasSmoothed = true;
            }
            else
            {
                double diff = targetPct - ch.CurrentPct;
                double maxDelta = (diff >= 0 ? ch.StepUp : ch.StepDown) * dtSec;
                if (Math.Abs(diff) <= maxDelta) ch.CurrentPct = targetPct;
                else ch.CurrentPct += Math.Sign(diff) * maxDelta;
            }
            return (int)Math.Round(Interpolate(ch.Calibration, ch.CurrentPct));
        }

        private static double Interpolate(List<CurvePoint> pts, double x)
        {
            if (pts == null || pts.Count == 0) return 0;
            if (x <= pts[0].X) return pts[0].Y;
            int last = pts.Count - 1;
            if (x >= pts[last].X) return pts[last].Y;
            for (int i = 0; i < last; i++)
            {
                if (x >= pts[i].X && x <= pts[i + 1].X)
                {
                    double dx = pts[i + 1].X - pts[i].X;
                    if (dx <= 0.0001) return pts[i + 1].Y;
                    double t = (x - pts[i].X) / dx;
                    return pts[i].Y + t * (pts[i + 1].Y - pts[i].Y);
                }
            }
            return pts[last].Y;
        }

        private static void EnsureProfileParsed(string cfgPath)
        {
            if (!File.Exists(cfgPath)) return;
            try
            {
                DateTime wt = File.GetLastWriteTimeUtc(cfgPath);
                if (string.Equals(cfgPath, _loadedCfgPath, StringComparison.OrdinalIgnoreCase) && wt == _loadedCfgWriteUtc)
                    return;

                string raw = File.ReadAllText(cfgPath, Encoding.UTF8);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 8 * 1024 * 1024;
                Dictionary<string, object> root = ser.DeserializeObject(raw) as Dictionary<string, object>;
                if (root == null || !root.ContainsKey("FanControl")) return;
                Dictionary<string, object> fc = root["FanControl"] as Dictionary<string, object>;
                if (fc == null) return;

                // Map curve name -> (points, usesGpuTemp)
                Dictionary<string, List<CurvePoint>> curvePtsMap = new Dictionary<string, List<CurvePoint>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, bool> curveGpuMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                object curvesObj;
                if (fc.TryGetValue("FanCurves", out curvesObj) && curvesObj is object[])
                {
                    foreach (object co in (object[])curvesObj)
                    {
                        Dictionary<string, object> cd = co as Dictionary<string, object>;
                        if (cd == null) continue;
                        string name = cd.ContainsKey("Name") && cd["Name"] != null ? cd["Name"].ToString() : "";
                        if (string.IsNullOrEmpty(name)) continue;

                        bool usesGpu = false;
                        if (cd.ContainsKey("SelectedTempSource") && cd["SelectedTempSource"] is Dictionary<string, object>)
                        {
                            Dictionary<string, object> ts = (Dictionary<string, object>)cd["SelectedTempSource"];
                            string id = ts.ContainsKey("Identifier") && ts["Identifier"] != null ? ts["Identifier"].ToString().ToLowerInvariant() : "";
                            if (id.Contains("nvapi") || id.Contains("gpu") || id.Contains("adlx")) usesGpu = true;
                        }

                        List<CurvePoint> pts = new List<CurvePoint>();
                        if (cd.ContainsKey("Points") && cd["Points"] is object[])
                        {
                            foreach (object po in (object[])cd["Points"])
                            {
                                if (po == null) continue;
                                string[] seg = po.ToString().Split(',');
                                double px, py;
                                if (seg.Length >= 2 &&
                                    double.TryParse(seg[0], NumberStyles.Float, CultureInfo.InvariantCulture, out px) &&
                                    double.TryParse(seg[1], NumberStyles.Float, CultureInfo.InvariantCulture, out py))
                                {
                                    pts.Add(new CurvePoint { X = px, Y = py });
                                }
                            }
                            pts.Sort(delegate(CurvePoint a, CurvePoint b) { return a.X.CompareTo(b.X); });
                        }
                        curvePtsMap[name] = pts;
                        curveGpuMap[name] = usesGpu;
                    }
                }

                // Preserve existing smoothed percentages across profile switches for butter-smooth visual ramp!
                double prevCpuPct = (_cpuChan != null && _cpuChan.HasSmoothed) ? _cpuChan.CurrentPct : -1;
                double prevCasePct = (_caseChan != null && _caseChan.HasSmoothed) ? _caseChan.CurrentPct : -1;
                double prevGpuPct = (_gpuChan != null && _gpuChan.HasSmoothed) ? _gpuChan.CurrentPct : -1;

                ParsedChannel newCpu = null;
                ParsedChannel newCase = null;
                ParsedChannel newGpu = null;

                object ctrlsObj;
                if (fc.TryGetValue("Controls", out ctrlsObj) && ctrlsObj is object[])
                {
                    foreach (object ko in (object[])ctrlsObj)
                    {
                        Dictionary<string, object> kd = ko as Dictionary<string, object>;
                        if (kd == null) continue;
                        bool hidden = kd.ContainsKey("IsHidden") && Convert.ToBoolean(kd["IsHidden"]);
                        bool enabled = kd.ContainsKey("Enable") && Convert.ToBoolean(kd["Enable"]);
                        if (hidden || !enabled) continue;

                        string nick = kd.ContainsKey("NickName") && kd["NickName"] != null ? kd["NickName"].ToString() : "";
                        string ident = kd.ContainsKey("Identifier") && kd["Identifier"] != null ? kd["Identifier"].ToString().ToLowerInvariant() : "";
                        string curveName = "";
                        if (kd.ContainsKey("SelectedFanCurve") && kd["SelectedFanCurve"] is Dictionary<string, object>)
                        {
                            Dictionary<string, object> sc = (Dictionary<string, object>)kd["SelectedFanCurve"];
                            if (sc.ContainsKey("Name") && sc["Name"] != null) curveName = sc["Name"].ToString();
                        }
                        if (string.IsNullOrEmpty(curveName) || !curvePtsMap.ContainsKey(curveName)) continue;

                        ParsedChannel ch = new ParsedChannel();
                        ch.CurvePoints = curvePtsMap[curveName];
                        ch.UsesGpuTemp = curveGpuMap[curveName];
                        if (kd.ContainsKey("SelectedCommandStepUp") && kd["SelectedCommandStepUp"] != null)
                            ch.StepUp = Math.Max(1.0, Convert.ToDouble(kd["SelectedCommandStepUp"]));
                        if (kd.ContainsKey("SelectedCommandStepDown") && kd["SelectedCommandStepDown"] != null)
                            ch.StepDown = Math.Max(1.0, Convert.ToDouble(kd["SelectedCommandStepDown"]));

                        if (kd.ContainsKey("Calibration") && kd["Calibration"] is object[])
                        {
                            foreach (object calRow in (object[])kd["Calibration"])
                            {
                                object[] arr = calRow as object[];
                                if (arr != null && arr.Length >= 2)
                                {
                                    ch.Calibration.Add(new CurvePoint
                                    {
                                        X = Convert.ToDouble(arr[0]),
                                        Y = Convert.ToDouble(arr[1])
                                    });
                                }
                            }
                            ch.Calibration.Sort(delegate(CurvePoint a, CurvePoint b) { return a.X.CompareTo(b.X); });
                        }
                        if (ch.Calibration.Count == 0) continue;

                        bool isGpuCtrl = ident.Contains("nvapi") || ident.Contains("gpu") || ident.Contains("adlx") || nick.IndexOf("4060", StringComparison.OrdinalIgnoreCase) >= 0 || nick.IndexOf("显卡", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (isGpuCtrl)
                        {
                            if (prevGpuPct >= 0) { ch.CurrentPct = prevGpuPct; ch.HasSmoothed = true; }
                            newGpu = ch;
                        }
                        else if (newCpu == null && (nick.IndexOf("cpu", StringComparison.OrdinalIgnoreCase) >= 0 || !ch.UsesGpuTemp))
                        {
                            if (prevCpuPct >= 0) { ch.CurrentPct = prevCpuPct; ch.HasSmoothed = true; }
                            newCpu = ch;
                        }
                        else if (newCase == null)
                        {
                            if (prevCasePct >= 0) { ch.CurrentPct = prevCasePct; ch.HasSmoothed = true; }
                            newCase = ch;
                        }
                    }
                }

                _cpuChan = newCpu;
                _caseChan = newCase;
                _gpuChan = newGpu;
                _loadedCfgPath = cfgPath;
                _loadedCfgWriteUtc = wt;
            }
            catch { }
        }

        public static FanProfileMode ParseModeFromConfig(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return FanProfileMode.Silent;
            string low = fileName.ToLowerInvariant();
            if (low.Contains("turbo") || low.Contains("game") || low.Contains("perf")) return FanProfileMode.Turbo;
            if (low.Contains("balanced") || low.Contains("normal")) return FanProfileMode.Balanced;
            return FanProfileMode.Silent;
        }

        public static string GetConfigFileName(FanProfileMode mode)
        {
            switch (mode)
            {
                case FanProfileMode.Balanced: return "balanced.json";
                case FanProfileMode.Turbo: return "turbo.json";
                default: return "userConfig.json";
            }
        }

        public static bool SwitchModeAsync(FanProfileMode mode, Action<bool> onCompleted)
        {
            string exe = FindFanControlExe();
            if (string.IsNullOrEmpty(exe))
            {
                if (onCompleted != null) onCompleted(false);
                return false;
            }

            string workDir = Path.GetDirectoryName(exe);
            string targetFile = GetConfigFileName(mode);
            string fullCfg = Path.Combine(Path.Combine(workDir, "Configurations"), targetFile);
            if (!File.Exists(fullCfg))
            {
                targetFile = "userConfig.json";
            }

            _pendingMode = mode;
            _pendingUntilUtc = DateTime.UtcNow.AddSeconds(4.0);

            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                lock (SwitchLock)
                {
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo();
                        psi.FileName = exe;
                        psi.Arguments = "-c \"" + targetFile + "\"";
                        psi.WorkingDirectory = workDir;
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        psi.WindowStyle = ProcessWindowStyle.Hidden;
                        using (Process p = Process.Start(psi))
                        {
                            if (p != null)
                            {
                                p.WaitForExit(6000);
                                ok = true;
                            }
                        }
                        _lastCacheWriteUtc = DateTime.MinValue;
                    }
                    catch
                    {
                        ok = false;
                    }
                }
                if (onCompleted != null) onCompleted(ok);
            });

            return true;
        }

        public static void OpenMainWindow()
        {
            string exe = FindFanControlExe();
            if (string.IsNullOrEmpty(exe)) return;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch { }
        }
    }
}
