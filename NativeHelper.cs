using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace HypeBoost
{
    public class ProcLaunchInfo
    {
        public string ExecutablePath { get; set; }
        public string Arguments { get; set; }
    }

    public static class NativeHelper
    {
        // ---- Tick count & Memoria fisica ----
        [DllImport("kernel32.dll")]
        public static extern ulong GetTickCount64();

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        struct MEMORYSTATUSEX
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
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        public static ulong GetAvailablePhysicalMemoryBytes()
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            return GlobalMemoryStatusEx(ref status) ? status.ullAvailPhys : 0;
        }

        // ---- Power Plan (powrprof.dll) ----
        [DllImport("powrprof.dll")]
        static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

        [DllImport("powrprof.dll")]
        static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

        public static readonly Guid UltimatePerformanceGuid = new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61");
        public static readonly Guid HighPerformanceGuid = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        public static Guid GetActivePowerPlanGuid()
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
                    return (Guid)Marshal.PtrToStructure(ptr, typeof(Guid));
            }
            catch { }
            finally
            {
                if (ptr != IntPtr.Zero) LocalFree(ptr);
            }
            return Guid.Empty;
        }

        public static bool SetPowerPlan(Guid schemeGuid)
        {
            if (schemeGuid == Guid.Empty) return false;
            try
            {
                var g = schemeGuid;
                return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
            }
            catch { return false; }
        }

        public static bool TryActivateGamingPowerPlan(out Guid previousGuid, out string planName)
        {
            previousGuid = GetActivePowerPlanGuid();
            planName = "";
            if (previousGuid == UltimatePerformanceGuid || previousGuid == HighPerformanceGuid)
                return false;

            if (SetPowerPlan(UltimatePerformanceGuid))
            {
                planName = "Prestazioni Eccellenti (Ultimate)";
                return true;
            }
            if (SetPowerPlan(HighPerformanceGuid))
            {
                planName = "Prestazioni Elevate";
                return true;
            }
            return false;
        }

        // ---- Rilancio de-elevato tramite token della shell (explorer.exe) ----
        [DllImport("user32.dll")]
        static extern IntPtr GetShellWindow();

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int ImpersonationLevel,
            int TokenType,
            out IntPtr phNewToken);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CreateProcessWithTokenW(
            IntPtr hToken,
            uint dwLogonFlags,
            string lpApplicationName,
            string lpCommandLine,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint TOKEN_DUPLICATE = 0x0002;
        const uint TOKEN_QUERY = 0x0008;
        const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
        const uint TOKEN_ADJUST_DEFAULT = 0x0080;
        const uint TOKEN_ADJUST_SESSIONID = 0x0100;
        const int SecurityImpersonation = 2;
        const int TokenPrimary = 1;
        const uint LOGON_WITH_PROFILE = 0x00000001;
        const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

        public static void LaunchAsNormalUser(string path, string args, string workingDir, out bool deElevated)
        {
            deElevated = false;
            string dir = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir)
                ? workingDir
                : Path.GetDirectoryName(path);
            string cmdLine = "\"" + path + "\"" + (string.IsNullOrWhiteSpace(args) ? "" : " " + args);

            IntPtr shellProcess = IntPtr.Zero;
            IntPtr shellToken = IntPtr.Zero;
            IntPtr primaryToken = IntPtr.Zero;
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();

            try
            {
                IntPtr shellWnd = GetShellWindow();
                if (shellWnd != IntPtr.Zero)
                {
                    uint shellPid;
                    GetWindowThreadProcessId(shellWnd, out shellPid);
                    if (shellPid != 0)
                    {
                        shellProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
                        if (shellProcess != IntPtr.Zero &&
                            OpenProcessToken(shellProcess, TOKEN_DUPLICATE | TOKEN_QUERY, out shellToken))
                        {
                            uint access = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
                            if (DuplicateTokenEx(shellToken, access, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
                            {
                                var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)), lpDesktop = @"winsta0\default" };
                                if (CreateProcessWithTokenW(primaryToken, LOGON_WITH_PROFILE, null, cmdLine, CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, dir, ref si, out pi))
                                {
                                    deElevated = true;
                                    return;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
                if (shellToken != IntPtr.Zero) CloseHandle(shellToken);
                if (shellProcess != IntPtr.Zero) CloseHandle(shellProcess);
            }

            // Fallback se la shell non e' disponibile (es. sessione senza explorer)
            var psi = new ProcessStartInfo(path)
            {
                Arguments = args ?? "",
                WorkingDirectory = dir ?? "",
                UseShellExecute = true
            };
            using (Process.Start(psi)) { }
        }

        // ---- CommandLine via WMI (singola query prima del boost) ----
        public static Dictionary<int, ProcLaunchInfo> GetProcessCommandLines()
        {
            var map = new Dictionary<int, ProcLaunchInfo>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine, ExecutablePath FROM Win32_Process"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in results)
                    {
                        using (obj)
                        {
                            object pidObj = obj["ProcessId"];
                            if (pidObj == null) continue;
                            int pid = Convert.ToInt32(pidObj);
                            string exe = obj["ExecutablePath"] as string;
                            string cmd = obj["CommandLine"] as string;
                            map[pid] = new ProcLaunchInfo
                            {
                                ExecutablePath = exe,
                                Arguments = SplitCommandLine(cmd, exe)
                            };
                        }
                    }
                }
            }
            catch { }
            return map;
        }

        public static string SplitCommandLine(string cmdLine, string exePath)
        {
            if (string.IsNullOrWhiteSpace(cmdLine)) return "";
            string trimmed = cmdLine.Trim();
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int endQuote = trimmed.IndexOf('"', 1);
                if (endQuote > 0 && endQuote + 1 < trimmed.Length)
                    return trimmed.Substring(endQuote + 1).Trim();
                return "";
            }
            if (!string.IsNullOrWhiteSpace(exePath) &&
                trimmed.StartsWith(exePath, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Length > exePath.Length ? trimmed.Substring(exePath.Length).Trim() : "";
            }
            int firstSpace = trimmed.IndexOf(' ');
            return firstSpace > 0 && firstSpace + 1 < trimmed.Length ? trimmed.Substring(firstSpace + 1).Trim() : "";
        }
    }
}
