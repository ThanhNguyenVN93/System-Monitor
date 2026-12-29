using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

// Pure logic with no WinForms / LibreHardwareMonitor dependency, so the test project can
// compile this file directly.
namespace frm_sys_monitor
{
    // Picks the most meaningful CPU temperature among the sensors LHM exposes.
    internal sealed class CpuTempPicker
    {
        public static readonly string[] Priority =
        {
            "CPU Package",          // Intel/AMD package sensor (most accurate)
            "Core (Max)",           // Intel Gen 12+ LHM naming (has parentheses)
            "Core Max",             // alternate naming without parentheses
            "Core Average",
            "CPU Tdie", "Tctl/Tdie", "CPU Die", "CPU", "Temperature"
        };

        private int _rank = int.MaxValue;
        public int? Value { get; private set; }

        public static int Rank(string name)
        {
            for (int i = 0; i < Priority.Length; i++)
                if (string.Equals(Priority[i], name, StringComparison.OrdinalIgnoreCase)) return i;
            return Priority.Length;   // unknown names rank last, but still count
        }

        // Better-ranked name wins; on equal rank the hotter reading wins.
        public void Offer(string name, int temp)
        {
            int rank = Rank(name);
            if (Value == null || rank < _rank || (rank == _rank && temp > Value.Value))
            {
                _rank = rank;
                Value = temp;
            }
        }
    }

    internal class ReleaseInfo
    {
        public Version Version;
        public string  Tag;
        public string  ExeUrl;
        public string  ShaUrl;
    }

    internal static class ReleaseLogic
    {
#pragma warning disable CS0649   // DTO fields are set by the JSON serializer
        [DataContract]
        private class GhRelease
        {
            [DataMember(Name = "tag_name")] public string TagName;
            [DataMember(Name = "draft")]    public bool Draft;
            [DataMember(Name = "assets")]   public GhAsset[] Assets;
        }

        [DataContract]
        private class GhAsset
        {
            [DataMember(Name = "name")]                 public string Name;
            [DataMember(Name = "browser_download_url")] public string Url;
        }
#pragma warning restore CS0649

        // Parses a GitHub "releases/latest" response. Returns null when the release has no
        // parseable version or lacks either asset.
        public static ReleaseInfo Parse(string json, string exeAsset, string shaAsset)
        {
            if (string.IsNullOrEmpty(json)) return null;
            GhRelease rel;
            try
            {
                var ser = new DataContractJsonSerializer(typeof(GhRelease));
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    rel = (GhRelease)ser.ReadObject(ms);
            }
            catch (SerializationException) { return null; }

            if (rel?.TagName == null || rel.Draft) return null;
            if (!Version.TryParse(rel.TagName.TrimStart('v', 'V'), out Version ver)) return null;

            var info = new ReleaseInfo { Version = ver, Tag = rel.TagName };
            foreach (var a in rel.Assets ?? new GhAsset[0])
            {
                if (a == null) continue;
                if (string.Equals(a.Name, exeAsset, StringComparison.OrdinalIgnoreCase)) info.ExeUrl = a.Url;
                else if (string.Equals(a.Name, shaAsset, StringComparison.OrdinalIgnoreCase)) info.ShaUrl = a.Url;
            }
            if (info.ExeUrl == null || info.ShaUrl == null) return null;
            if (!IsTrustedGitHubUrl(info.ExeUrl) || !IsTrustedGitHubUrl(info.ShaUrl)) return null;
            return info;
        }

        // Asset URLs must be HTTPS and served by GitHub.
        public static bool IsTrustedGitHubUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || !string.IsNullOrEmpty(u.UserInfo)) return false;
            string h = u.Host.ToLowerInvariant();
            return h == "github.com" || h == "objects.githubusercontent.com" || h.EndsWith(".githubusercontent.com");
        }

        // Compares only major.minor.build so a 4th component never causes a phantom update.
        public static bool IsNewer(Version current, Version latest)
        {
            var a = new Version(current.Major, current.Minor, Math.Max(current.Build, 0));
            var b = new Version(latest.Major,  latest.Minor,  Math.Max(latest.Build,  0));
            return b > a;
        }

        // Accepts both a bare hash and "sha256sum" style "<hash>  file" content.
        public static string ExtractSha256(string text)
        {
            var m = Regex.Match(text ?? "", @"\b[0-9a-fA-F]{64}\b");
            return m.Success ? m.Value : null;
        }

        // Paths go inside double quotes in a .cmd file: only '%' still needs escaping there,
        // while quotes and newlines/NUL can never appear in a real path and would break out of quotes.
        public static string EscapeForBatch(string path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (path.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0)
                throw new ArgumentException("Path contains characters unsafe for batch files.", nameof(path));
            return path.Replace("%", "%%");
        }
    }

    public enum TempLevel { Normal, Warm, Hot }

    internal static class Logic
    {
        public static TempLevel GetTempLevel(float? tempC)
        {
            if (!tempC.HasValue) return TempLevel.Normal;
            if (tempC.Value >= 85f) return TempLevel.Hot;
            if (tempC.Value >= 75f) return TempLevel.Warm;
            return TempLevel.Normal;
        }

        public static string FormatNetSpeed(double rxBytesPerSec, double txBytesPerSec, bool useBits)
        {
            double rx = double.IsNaN(rxBytesPerSec) || double.IsInfinity(rxBytesPerSec) ? 0 : Math.Max(0, rxBytesPerSec);
            double tx = double.IsNaN(txBytesPerSec) || double.IsInfinity(txBytesPerSec) ? 0 : Math.Max(0, txBytesPerSec);
            if (useBits)
            {
                double rxBits = rx * 8.0;
                double txBits = tx * 8.0;
                if (Math.Max(rxBits, txBits) >= 1_000_000.0)
                    return $"NET ↓{rxBits / 1_000_000.0:F1} ↑{txBits / 1_000_000.0:F1} Mbps";
                return $"NET ↓{rxBits / 1_000.0:F0} ↑{txBits / 1_000.0:F0} Kbps";
            }

            if (Math.Max(rx, tx) >= 1024.0 * 1024.0)
                return $"NET ↓{rx / (1024.0 * 1024.0):F1} ↑{tx / (1024.0 * 1024.0):F1} MB/s";
            return $"NET ↓{rx / 1024.0:F0} ↑{tx / 1024.0:F0} KB/s";
        }
    }
}
