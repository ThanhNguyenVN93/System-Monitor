using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace frm_sys_monitor
{
    internal static class VbsManager
    {
        public static bool IsSecureBootOn { get; private set; }
        public static bool IsVbsOn        { get; private set; }
        public static bool IsHvciOn       { get; private set; }

        /// <summary>True when any flag blocks LHM CPU sensors.</summary>
        public static bool IsSensorBlocked => IsVbsOn || IsHvciOn;

        public static void Detect()
        {
            IsSecureBootOn = CheckSecureBoot();
            bool ok = QueryDeviceGuard(out int status, out int[] running);
            IsVbsOn        = CheckVbs(ok, status);
            IsHvciOn       = CheckHvci(ok, running);
        }

        // ── Registry checks ───────────────────────────────────────────────
        private static bool CheckSecureBoot()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\SecureBoot\State"))
                    return key != null && key.GetValue("UEFISecureBootEnabled") is int v && v == 1;
            }
            catch { return false; }
        }

        // Registry only says "configured"; Win11 can run VBS with the key at 0/missing.
        // The WMI status (2 = running) reflects what is actually active right now.
        private static bool CheckVbs(bool wmiOk, int status)
        {
            if (wmiOk) return status == 2;
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\DeviceGuard"))
                    return key != null && key.GetValue("EnableVirtualizationBasedSecurity") is int v && v == 1;
            }
            catch { return false; }
        }

        private static bool QueryDeviceGuard(out int vbsStatus, out int[] servicesRunning)
        {
            vbsStatus = 0; servicesRunning = new int[0];
            try
            {
                using (var q = new System.Management.ManagementObjectSearcher(
                    @"root\Microsoft\Windows\DeviceGuard", "SELECT * FROM Win32_DeviceGuard"))
                using (var results = q.Get())
                foreach (System.Management.ManagementObject o in results)
                    using (o)
                    {
                        vbsStatus = Convert.ToInt32(o["VirtualizationBasedSecurityStatus"]);
                        if (o["SecurityServicesRunning"] is Array svc)
                        {
                            servicesRunning = new int[svc.Length];
                            for (int i = 0; i < svc.Length; i++)
                                servicesRunning[i] = Convert.ToInt32(svc.GetValue(i));
                        }
                        return true;
                    }
            }
            catch { }
            return false;
        }

        private static bool CheckHvci(bool wmiOk, int[] running)
        {
            if (wmiOk && Array.IndexOf(running, 2) >= 0) return true;
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity"))
                    return key != null && key.GetValue("Enabled") is int v && v == 1;
            }
            catch { return false; }
        }

        // ── Fix ───────────────────────────────────────────────────────────
        /// <summary>Disables VBS, HVCI and Hyper-V. Returns false + reason on failure.</summary>
        public static bool DisableAll(out string error)
        {
            error = null;
            try
            {
                // Disable VBS
                RunReg(@"add ""HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard"" /v EnableVirtualizationBasedSecurity /t REG_DWORD /d 0 /f");
                // Disable HVCI
                RunReg(@"add ""HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity"" /v Enabled /t REG_DWORD /d 0 /f");
                // Disable Hyper-V boot
                RunBcdedit("/set hypervisorlaunchtype off");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void RunReg(string args)     => Run(System.IO.Path.Combine(Environment.SystemDirectory, "reg.exe"), args);
        private static void RunBcdedit(string args) => Run(System.IO.Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), args);

        // Throws with the tool's own message when it fails, so the caller never reports
        // "disabled" for a change that didn't happen.
        private static void Run(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };
            using (var p = Process.Start(psi))
            {
                var stdoutTask = p.StandardOutput.ReadToEndAsync();   // drain both pipes so the child can't block
                string stderr  = p.StandardError.ReadToEnd();
                string stdout  = stdoutTask.Result;
                p.WaitForExit();
                if (p.ExitCode != 0)
                {
                    string msg = (stderr + " " + stdout).Trim();
                    throw new InvalidOperationException(
                        exe + " failed (exit " + p.ExitCode + ")" + (msg.Length > 0 ? ": " + msg : "."));
                }
            }
        }
    }
}
