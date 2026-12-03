using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeskBoxSensor
{
    /// <summary>
    /// Ultra-lightweight (~26 KB), zero-UI, zero-network universal AMD + Intel CPU temperature helper for DeskBox.
    /// - Embeds official signed PawnIO modules (AMDFamily17.bin + IntelMSR.bin).
    /// - On --install: if PawnIO is not yet installed on this PC, automatically runs bundled PawnIO_setup.exe -install -silent
    ///   inside the same single UAC prompt, then registers a silent startup Scheduled Task.
    /// - Publishes ONLY the scalar CPU temperature (°C) into read-only shared memory "Global\DeskBox_CpuTemp_SM1".
    /// </summary>
    internal static class Program
    {
        private const string SharedMemName = @"Global\DeskBox_CpuTemp_SM1";
        private const string MutexName = @"Global\DeskBoxSensor_SingleInstance_v1";
        private const string TaskName = "DeskBoxSensor";
        private const int Magic = 0x4442544D; // "DBTM"

        private const uint DEVICE_TYPE = 41394u << 16;
        private const uint IOCTL_LOAD_BINARY = DEVICE_TYPE | (0x821u << 2);
        private const uint IOCTL_EXECUTE_FN = DEVICE_TYPE | (0x841u << 2);
        private const int FN_NAME_LENGTH = 32;

        // AMD Zen (Family 17h / 19h / 1Ah) SMN thermal register
        private const uint F17H_M01H_THM_TCON_CUR_TMP = 0x00059800u;
        private const uint F17H_TEMP_RANGE_SEL_MASK = 0x80000u;
        private const uint F17H_TEMP_TJ_SEL_MASK = 0x30000u;

        // Intel Core MSR thermal registers
        private const uint MSR_TEMPERATURE_TARGET = 0x1A2u;
        private const uint IA32_PACKAGE_THERM_STATUS = 0x1B1u;
        private const uint IA32_THERM_STATUS = 0x19Cu;

        private const uint GENERIC_READ = 0x80000000u;
        private const uint GENERIC_WRITE = 0x40000000u;
        private const uint FILE_SHARE_READ = 1u;
        private const uint FILE_SHARE_WRITE = 2u;
        private const uint OPEN_EXISTING = 3u;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80u;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            int nInBufferSize,
            byte[] lpOutBuffer,
            int nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [STAThread]
        private static int Main(string[] args)
        {
            string mode = (args != null && args.Length > 0) ? (args[0] ?? "").Trim().ToLowerInvariant() : "";

            if (mode == "--install")
            {
                return InstallAndStartTask();
            }
            if (mode == "--uninstall")
            {
                return UninstallTask();
            }

            bool createdNew;
            using (Mutex single = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew) return 0;
                RunSensorLoop();
            }
            return 0;
        }

        private static bool IsPawnIoDeviceReady()
        {
            EnsurePawnIoServiceRunning();
            try
            {
                using (SafeFileHandle h = CreateFile(
                    @"\\?\GLOBALROOT\Device\PawnIO",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL,
                    IntPtr.Zero))
                {
                    return (h != null && !h.IsInvalid);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string FindBundledPawnIoSetup()
        {
            string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            string[] candidates = new string[]
            {
                Path.Combine(dir, "PawnIO_setup.exe"),
                Path.Combine(dir, @"components\PawnIO_setup.exe"),
                Path.Combine(dir, @"..\components\PawnIO_setup.exe")
            };
            foreach (string c in candidates)
            {
                try
                {
                    string full = Path.GetFullPath(c);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        private static int InstallAndStartTask()
        {
            try
            {
                // Auto-install bundled official PawnIO driver silently if not yet present on this PC
                if (!IsPawnIoDeviceReady())
                {
                    string pawnSetup = FindBundledPawnIoSetup();
                    if (!string.IsNullOrEmpty(pawnSetup))
                    {
                        RunHiddenProcess(pawnSetup, "-install -silent", 45000);
                        Thread.Sleep(500);
                    }
                }
                EnsurePawnIoServiceRunning();

                string exePath = Assembly.GetExecutingAssembly().Location;
                KillOtherInstances();

                string xmlPath = Path.Combine(Path.GetTempPath(), "DeskBoxSensor_Task.xml");
                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <RegistrationInfo><Description>DeskBox lightweight PawnIO CPU temperature reader</Description></RegistrationInfo>\r\n" +
                    "  <Triggers>\r\n" +
                    "    <BootTrigger><Enabled>true</Enabled></BootTrigger>\r\n" +
                    "    <LogonTrigger><Enabled>true</Enabled></LogonTrigger>\r\n" +
                    "  </Triggers>\r\n" +
                    "  <Principals>\r\n" +
                    "    <Principal id=\"Author\">\r\n" +
                    "      <UserId>S-1-5-18</UserId>\r\n" +
                    "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                    "    </Principal>\r\n" +
                    "  </Principals>\r\n" +
                    "  <Settings>\r\n" +
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                    "    <Priority>7</Priority>\r\n" +
                    "    <Hidden>true</Hidden>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions Context=\"Author\">\r\n" +
                    "    <Exec><Command>&quot;" + SecurityEscapeXml(exePath) + "&quot;</Command></Exec>\r\n" +
                    "  </Actions>\r\n" +
                    "</Task>\r\n";
                File.WriteAllText(xmlPath, xml, Encoding.Unicode);

                RunHiddenProcess("schtasks.exe", string.Format("/Create /TN \"{0}\" /XML \"{1}\" /F", TaskName, xmlPath), 15000);
                try { File.Delete(xmlPath); } catch { }
                RunHiddenProcess("schtasks.exe", string.Format("/Run /TN \"{0}\"", TaskName), 15000);
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        private static int UninstallTask()
        {
            try
            {
                RunHiddenProcess("schtasks.exe", string.Format("/End /TN \"{0}\"", TaskName), 10000);
                RunHiddenProcess("schtasks.exe", string.Format("/Delete /TN \"{0}\" /F", TaskName), 10000);
                KillOtherInstances();
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        private static void KillOtherInstances()
        {
            try
            {
                int myPid = Process.GetCurrentProcess().Id;
                Process[] procs = Process.GetProcessesByName("DeskBoxSensor");
                foreach (Process p in procs)
                {
                    if (p.Id != myPid)
                    {
                        try { p.Kill(); p.WaitForExit(1500); } catch { }
                    }
                }
            }
            catch { }
        }

        private static void RunHiddenProcess(string file, string args, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo(file, args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi))
            {
                if (p != null) p.WaitForExit(timeoutMs);
            }
        }

        private static string SecurityEscapeXml(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private static bool EnsurePawnIoServiceRunning()
        {
            try
            {
                using (ServiceController sc = new ServiceController("PawnIO"))
                {
                    if (sc.Status == ServiceControllerStatus.Running) return true;
                    if (sc.Status == ServiceControllerStatus.Stopped || sc.Status == ServiceControllerStatus.StopPending)
                    {
                        if (sc.Status == ServiceControllerStatus.StopPending)
                        {
                            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(4));
                        }
                        sc.Start();
                    }
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(6));
                    return sc.Status == ServiceControllerStatus.Running;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string DetectCpuVendor()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false))
                {
                    if (key != null)
                    {
                        return ((key.GetValue("VendorIdentifier") as string) ?? "").Trim();
                    }
                }
            }
            catch { }
            return "";
        }

        private static byte[] LoadEmbeddedModule(string fileName)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string[] names = asm.GetManifestResourceNames();
            foreach (string n in names)
            {
                if (n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    using (Stream st = asm.GetManifestResourceStream(n))
                    using (MemoryStream ms = new MemoryStream())
                    {
                        st.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
            }
            string sibling = Path.Combine(Path.GetDirectoryName(asm.Location) ?? "", fileName);
            if (File.Exists(sibling)) return File.ReadAllBytes(sibling);
            return null;
        }

        private static SafeFileHandle OpenAndLoadPawnIo(byte[] moduleBytes)
        {
            if (moduleBytes == null || moduleBytes.Length == 0) return null;
            EnsurePawnIoServiceRunning();

            SafeFileHandle h = CreateFile(
                @"\\?\GLOBALROOT\Device\PawnIO",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (h == null || h.IsInvalid) return null;

            uint bytesRet;
            if (!DeviceIoControl(h, IOCTL_LOAD_BINARY, moduleBytes, moduleBytes.Length, null, 0, out bytesRet, IntPtr.Zero))
            {
                h.Close();
                return null;
            }
            return h;
        }

        private static bool ExecutePawnSingleLong(SafeFileHandle handle, string fnName, long arg0, out long result)
        {
            result = 0;
            if (handle == null || handle.IsInvalid || handle.IsClosed) return false;

            byte[] inBuf = new byte[FN_NAME_LENGTH + sizeof(long)];
            byte[] fnBytes = Encoding.ASCII.GetBytes(fnName);
            Buffer.BlockCopy(fnBytes, 0, inBuf, 0, Math.Min(FN_NAME_LENGTH - 1, fnBytes.Length));
            byte[] offBytes = BitConverter.GetBytes(arg0);
            Buffer.BlockCopy(offBytes, 0, inBuf, FN_NAME_LENGTH, sizeof(long));

            byte[] outBuf = new byte[sizeof(long)];
            uint bytesRet;
            if (!DeviceIoControl(handle, IOCTL_EXECUTE_FN, inBuf, inBuf.Length, outBuf, outBuf.Length, out bytesRet, IntPtr.Zero))
            {
                return false;
            }
            if (bytesRet < sizeof(long)) return false;

            result = BitConverter.ToInt64(outBuf, 0);
            return true;
        }

        private static bool TryReadAmdTempC(SafeFileHandle handle, out double tempC)
        {
            tempC = 0;
            long rawLong;
            if (!ExecutePawnSingleLong(handle, "ioctl_read_smn", (long)F17H_M01H_THM_TCON_CUR_TMP, out rawLong))
            {
                return false;
            }

            uint raw = (uint)rawLong;
            if (raw == 0 || raw == 0xFFFFFFFFu) return false;

            bool tempOffsetFlag = (raw & F17H_TEMP_RANGE_SEL_MASK) != 0
                               || (raw & F17H_TEMP_TJ_SEL_MASK) == F17H_TEMP_TJ_SEL_MASK;
            double t = ((raw >> 21) * 125u) * 0.001;
            if (tempOffsetFlag) t -= 49.0;

            if (t <= 5.0 || t >= 120.0) return false;
            tempC = t;
            return true;
        }

        private static double ReadIntelTjMax(SafeFileHandle handle)
        {
            long raw;
            if (ExecutePawnSingleLong(handle, "ioctl_read_msr", (long)MSR_TEMPERATURE_TARGET, out raw))
            {
                uint eax = (uint)raw;
                uint tj = (eax >> 16) & 0xFFu;
                if (tj >= 60 && tj <= 125) return (double)tj;
            }
            return 100.0;
        }

        private static bool TryReadIntelTempC(SafeFileHandle handle, double tjMax, out double tempC)
        {
            tempC = 0;
            // Prefer package thermal status (0x1B1), fall back to core 0 thermal status (0x19C)
            uint[] msrs = new uint[] { IA32_PACKAGE_THERM_STATUS, IA32_THERM_STATUS };
            for (int i = 0; i < msrs.Length; i++)
            {
                long raw;
                if (ExecutePawnSingleLong(handle, "ioctl_read_msr", (long)msrs[i], out raw))
                {
                    uint eax = (uint)raw;
                    bool valid = (eax & 0x80000000u) != 0;
                    if (valid)
                    {
                        uint readout = (eax >> 16) & 0x7Fu;
                        double t = tjMax - readout;
                        if (t > 5.0 && t < 120.0)
                        {
                            tempC = t;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static MemoryMappedFile CreateReadableSharedMemory()
        {
            MemoryMappedFileSecurity sec = new MemoryMappedFileSecurity();
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                MemoryMappedFileRights.Read,
                AccessControlType.Allow));
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                MemoryMappedFileRights.FullControl,
                AccessControlType.Allow));
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                MemoryMappedFileRights.FullControl,
                AccessControlType.Allow));

            return MemoryMappedFile.CreateOrOpen(
                SharedMemName,
                64,
                MemoryMappedFileAccess.ReadWrite,
                MemoryMappedFileOptions.None,
                sec,
                HandleInheritability.None);
        }

        private static void RunSensorLoop()
        {
            string vendor = DetectCpuVendor();
            bool isIntel = vendor.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
            string modFile = isIntel ? "IntelMSR.bin" : "AMDFamily17.bin";
            byte[] modBytes = LoadEmbeddedModule(modFile);
            if (modBytes == null) return;

            using (MemoryMappedFile mmf = CreateReadableSharedMemory())
            using (MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, 32, MemoryMappedFileAccess.Write))
            {
                SafeFileHandle h = null;
                double intelTjMax = 100.0;
                int failCount = 0;

                while (true)
                {
                    try
                    {
                        if (h == null || h.IsInvalid || h.IsClosed)
                        {
                            h = OpenAndLoadPawnIo(modBytes);
                            if (h != null && isIntel)
                            {
                                intelTjMax = ReadIntelTjMax(h);
                            }
                        }

                        double tempC = 0;
                        bool ok = (h != null) && (isIntel
                            ? TryReadIntelTempC(h, intelTjMax, out tempC)
                            : TryReadAmdTempC(h, out tempC));

                        if (ok)
                        {
                            failCount = 0;
                            acc.Write(0, Magic);
                            acc.Write(4, DateTime.UtcNow.Ticks);
                            acc.Write(12, tempC);
                        }
                        else
                        {
                            failCount++;
                            if (failCount >= 5 && h != null)
                            {
                                try { h.Close(); } catch { }
                                h = null;
                                failCount = 0;
                            }
                        }
                    }
                    catch
                    {
                        if (h != null)
                        {
                            try { h.Close(); } catch { }
                            h = null;
                        }
                    }

                    Thread.Sleep(1000);
                }
            }
        }
    }
}
