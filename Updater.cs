using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace frm_sys_monitor
{
    // Checks GitHub Releases for a newer build and swaps the running exe in place.
    // Nothing is downloaded or executed without the user's confirmation (see Form1).
    internal static class Updater
    {
        private const string Repo      = "ThanhNguyenVN93/System-Monitor";
        private const string ExeAsset  = "SystemMonitor.exe";
        private const string ShaAsset  = "SystemMonitor.exe.sha256";

        public static Version CurrentVersion =>
            System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;

        private static WebClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var wc = new WebClient { Encoding = Encoding.UTF8 };
            wc.Headers[HttpRequestHeader.UserAgent] = "SystemMonitor-Updater";
            return wc;
        }

        // Returns null when the latest release has no usable exe + checksum asset.
        public static ReleaseInfo CheckLatest()
        {
            string json;
            using (var wc = CreateClient())
            {
                wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                json = wc.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");
            }
            return ReleaseLogic.Parse(json, ExeAsset, ShaAsset);
        }

        public static bool IsNewer(ReleaseInfo r) => ReleaseLogic.IsNewer(CurrentVersion, r.Version);

        // Follows redirects manually so every hop is re-validated against trusted GitHub HTTPS hosts.
        private static HttpWebResponse OpenTrustedResponse(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Uri current = new Uri(url, UriKind.Absolute);
            for (int redirects = 0; redirects < 6; redirects++)
            {
                if (!ReleaseLogic.IsTrustedGitHubUrl(current.AbsoluteUri))
                    throw new InvalidDataException("Update URL is not a trusted GitHub HTTPS address.");

                var req = (HttpWebRequest)WebRequest.Create(current);
                req.UserAgent = "SystemMonitor-Updater";
                req.AllowAutoRedirect = false;

                HttpWebResponse resp = (HttpWebResponse)req.GetResponse();
                try
                {
                    int code = (int)resp.StatusCode;
                    if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                    {
                        string loc = resp.Headers[HttpResponseHeader.Location];
                        if (string.IsNullOrEmpty(loc) || !Uri.TryCreate(current, loc, out current))
                            throw new InvalidDataException("Update redirect target is invalid.");
                        resp.Close();
                        resp = null;
                        continue;
                    }
                    var result = resp;
                    resp = null;
                    return result;
                }
                finally { resp?.Close(); }
            }
            throw new InvalidDataException("Too many update redirects.");
        }

        // Downloads into the admin-only runtime directory and verifies the published SHA-256.
        // It must not go next to the exe: that folder may be user-writable (Desktop, Downloads),
        // and a non-admin process could swap the verified file before the elevated swap script
        // moves it into place.
        // Note: the checksum comes from the same release, so it guards against corrupted or
        // truncated downloads, not against a compromised GitHub account (the exe is unsigned).
        // Returns the path of the verified file; throws on any failure (file is deleted).
        public static string Download(ReleaseInfo r)
        {
            if (!ReleaseLogic.IsTrustedGitHubUrl(r.ExeUrl) || !ReleaseLogic.IsTrustedGitHubUrl(r.ShaUrl))
                throw new InvalidDataException("Update URL is not a trusted GitHub HTTPS address.");
            string target = Path.Combine(RuntimeDir.Ensure(), "update.exe.new");
            try
            {
                string expected;
                using (var resp = OpenTrustedResponse(r.ShaUrl))
                using (var stream = resp.GetResponseStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    expected = ReleaseLogic.ExtractSha256(reader.ReadToEnd());

                if (expected == null) throw new InvalidDataException("Checksum file is invalid.");

                using (var resp = OpenTrustedResponse(r.ExeUrl))
                using (var stream = resp.GetResponseStream())
                using (var fs = File.Create(target))
                    stream.CopyTo(fs);

                using (var fs = File.OpenRead(target))
                using (var sha = SHA256.Create())
                {
                    string actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Downloaded file failed the SHA-256 check.");
                }
                return target;
            }
            catch
            {
                try { File.Delete(target); } catch { }
                throw;
            }
        }

        private static FileStream _exeLock;

        // Removes the previous version left behind by the last update. Errors are ignored.
        public static void CleanupOldBackup()
        {
            try
            {
                string old = System.Windows.Forms.Application.ExecutablePath + ".old";
                if (!File.Exists(old)) return;
                var attrs = File.GetAttributes(old);
                if ((attrs & FileAttributes.ReparsePoint) == 0 && (attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(old, attrs & ~FileAttributes.ReadOnly);
                File.Delete(old);
            }
            catch { }
        }

        // The running exe is locked, so a small script waits for this process to exit,
        // moves the new file over it and relaunches. The caller must exit right after.
        // The script runs elevated, so it lives in the admin-only runtime directory, not %TEMP%,
        // which the non-elevated user could write to between creation and execution.
        public static void ApplyAndRestart(string newFile)
        {
            string runtimeDir = RuntimeDir.Ensure();
            string rawExe = System.Windows.Forms.Application.ExecutablePath;
            string rawOld = rawExe + ".old";
            if (Directory.Exists(rawOld))
                throw new IOException("Backup path is a directory: " + rawOld);
            CleanupOldBackup();

            string exe    = ReleaseLogic.EscapeForBatch(rawExe);
            newFile       = ReleaseLogic.EscapeForBatch(newFile);
            string chcp   = ReleaseLogic.EscapeForBatch(Path.Combine(Environment.SystemDirectory, "chcp.com"));
            string ping   = ReleaseLogic.EscapeForBatch(Path.Combine(Environment.SystemDirectory, "ping.exe"));
            string icacls = ReleaseLogic.EscapeForBatch(Path.Combine(Environment.SystemDirectory, "icacls.exe"));
            string bat    = Path.Combine(runtimeDir, "update_" + Guid.NewGuid().ToString("N") + ".cmd");

            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal DisableDelayedExpansion");
            sb.AppendLine("\"" + chcp + "\" 65001 >nul");
            sb.AppendLine("set n=0");
            sb.AppendLine(":wait");
            sb.AppendLine("set /a n+=1");
            sb.AppendLine("if %n% gtr 30 goto fail");
            sb.AppendLine("if exist \"" + exe + ".old\\\" goto fail");
            sb.AppendLine("move /y \"" + exe + "\" \"" + exe + ".old\" >nul 2>&1");
            sb.AppendLine("if errorlevel 1 (\"" + ping + "\" 127.0.0.1 -n 2 >nul & goto wait)");
            sb.AppendLine("move /y \"" + newFile + "\" \"" + exe + "\" >nul 2>&1");
            sb.AppendLine("if errorlevel 1 goto restore");
            sb.AppendLine("\"" + icacls + "\" \"" + exe + "\" /reset >nul 2>&1");
            sb.AppendLine("start \"\" \"" + exe + "\"");
            sb.AppendLine("(goto) 2>nul & del \"%~f0\"");
            sb.AppendLine(":restore");
            sb.AppendLine("move /y \"" + exe + ".old\" \"" + exe + "\" >nul 2>&1");
            sb.AppendLine(":fail");
            sb.AppendLine("del \"" + newFile + "\" >nul 2>&1");
            // The exe couldn't be replaced (still locked, folder not writable): bring the old
            // version back instead of leaving the user with no HUD after an automatic update.
            sb.AppendLine("start \"\" \"" + exe + "\"");
            sb.AppendLine("(goto) 2>nul & del \"%~f0\"");

            try
            {
                File.WriteAllText(bat, sb.ToString(), new UTF8Encoding(false));

                // Windows allows renaming a running exe, so hold a non-delete-sharing handle
                // until exit; otherwise :wait moves and relaunches before shutdown completes.
                try
                {
                    _exeLock?.Dispose();
                    _exeLock = new FileStream(rawExe, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                catch { _exeLock = null; }

                using (Process.Start(new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/v:off /c \"\"" + bat + "\"\"")
                {
                    WorkingDirectory = runtimeDir,
                    CreateNoWindow   = true,
                    UseShellExecute  = false,
                    WindowStyle      = ProcessWindowStyle.Hidden,
                })) { }
            }
            catch
            {
                try { _exeLock?.Dispose(); } catch { }
                _exeLock = null;
                try { if (File.Exists(bat)) File.Delete(bat); } catch { }
                throw;
            }
        }
    }
}
