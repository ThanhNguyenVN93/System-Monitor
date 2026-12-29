using System;
using Xunit;

namespace frm_sys_monitor.Tests
{
    public class CpuTempPickerTests
    {
        [Fact]
        public void NoOffers_HasNoValue()
        {
            Assert.Null(new CpuTempPicker().Value);
        }

        [Fact]
        public void BetterRankedSensorWins_EvenWhenCooler()
        {
            var p = new CpuTempPicker();
            p.Offer("Core Average", 70);
            p.Offer("CPU Package", 55);
            p.Offer("Core (Max)", 80);
            Assert.Equal(55, p.Value);
        }

        [Fact]
        public void SameRank_HotterWins()
        {
            var p = new CpuTempPicker();
            p.Offer("CPU", 40);
            p.Offer("cpu", 48);   // names compare case-insensitively
            p.Offer("CPU", 45);
            Assert.Equal(48, p.Value);
        }

        [Fact]
        public void UnknownName_IsUsedOnlyWithoutBetterSensor()
        {
            var p = new CpuTempPicker();
            p.Offer("CPU Core #1", 60);
            Assert.Equal(60, p.Value);
            p.Offer("Temperature", 50);
            Assert.Equal(50, p.Value);
        }

        [Fact]
        public void Rank_UnknownIsLast()
        {
            Assert.Equal(0, CpuTempPicker.Rank("CPU Package"));
            Assert.Equal(CpuTempPicker.Priority.Length, CpuTempPicker.Rank("Something"));
        }
    }

    public class ReleaseLogicTests
    {
        private const string Exe = "SystemMonitor.exe";
        private const string Sha = "SystemMonitor.exe.sha256";

        private const string TrustedBase = "https://github.com/owner/repo/releases/download/v1/";

        private static string Json(string tag, bool draft = false, params string[] assets)
            => JsonWithBase(TrustedBase, tag, draft, assets);

        private static string JsonWithBase(string baseUrl, string tag, bool draft, params string[] assets)
        {
            var items = new System.Text.StringBuilder();
            foreach (var a in assets)
            {
                if (items.Length > 0) items.Append(',');
                items.Append("{\"name\":\"" + a + "\",\"size\":1,\"browser_download_url\":\"" + baseUrl + a + "\"}");
            }
            return "{\"tag_name\":\"" + tag + "\",\"name\":\"Release\",\"draft\":" + (draft ? "true" : "false") +
                   ",\"body\":\"notes with \\\"quotes\\\" and tag_name inside\",\"assets\":[" + items + "]}";
        }

        [Fact]
        public void Parse_FindsVersionAndAssets()
        {
            var r = ReleaseLogic.Parse(Json("v1.2.3", false, Exe, Sha, "other.zip"), Exe, Sha);
            Assert.NotNull(r);
            Assert.Equal(new Version(1, 2, 3), r.Version);
            Assert.Equal("v1.2.3", r.Tag);
            Assert.EndsWith("/" + Exe, r.ExeUrl);
            Assert.EndsWith("/" + Sha, r.ShaUrl);
        }

        [Theory]
        [InlineData("http://github.com/o/r/")]
        [InlineData("https://example.test/dl/")]
        [InlineData("https://evilgithub.com/o/r/")]
        [InlineData("https://github.com.evil.test/o/r/")]
        public void Parse_UntrustedAssetUrl_ReturnsNull(string baseUrl)
        {
            Assert.Null(ReleaseLogic.Parse(JsonWithBase(baseUrl, "v1.2.3", false, Exe, Sha), Exe, Sha));
        }

        [Theory]
        [InlineData("https://github.com/o/r/releases/download/v1/a", true)]
        [InlineData("https://objects.githubusercontent.com/a", true)]
        [InlineData("https://release-assets.githubusercontent.com/a", true)]
        [InlineData("http://github.com/a", false)]
        [InlineData("https://user:pass@github.com/a", false)]
        [InlineData("https://github.com:8443/a", false)]
        [InlineData("https://notgithubusercontent.com/a", false)]
        [InlineData("not a url", false)]
        [InlineData(null, false)]
        public void IsTrustedGitHubUrl_Cases(string url, bool expected)
        {
            Assert.Equal(expected, ReleaseLogic.IsTrustedGitHubUrl(url));
        }

        [Fact]
        public void Parse_MissingChecksum_ReturnsNull()
        {
            Assert.Null(ReleaseLogic.Parse(Json("v1.2.3", false, Exe), Exe, Sha));
        }

        [Fact]
        public void Parse_DraftOrBadTag_ReturnsNull()
        {
            Assert.Null(ReleaseLogic.Parse(Json("v1.2.3", true, Exe, Sha), Exe, Sha));
            Assert.Null(ReleaseLogic.Parse(Json("nightly", false, Exe, Sha), Exe, Sha));
        }

        [Fact]
        public void Parse_GarbageJson_ReturnsNull()
        {
            Assert.Null(ReleaseLogic.Parse("<html>rate limited</html>", Exe, Sha));
            Assert.Null(ReleaseLogic.Parse(null, Exe, Sha));
            Assert.Null(ReleaseLogic.Parse("", Exe, Sha));
        }

        [Theory]
        [InlineData("1.1.0.0", "1.1.1",   true)]
        [InlineData("1.1.0.0", "1.2",     true)]
        [InlineData("1.1.0.0", "1.1.0",   false)]
        [InlineData("1.1.0.0", "1.1.0.5", false)]   // 4th component ignored
        [InlineData("1.2.0.0", "1.1.9",   false)]
        public void IsNewer(string current, string latest, bool expected)
        {
            Assert.Equal(expected, ReleaseLogic.IsNewer(Version.Parse(current), Version.Parse(latest)));
        }

        [Fact]
        public void ExtractSha256_BareAndSha256sumFormat()
        {
            string h = new string('a', 32) + new string('B', 32);
            Assert.Equal(h, ReleaseLogic.ExtractSha256(h + "\n"));
            Assert.Equal(h, ReleaseLogic.ExtractSha256(h + "  SystemMonitor.exe"));
            Assert.Null(ReleaseLogic.ExtractSha256("not a hash"));
            Assert.Null(ReleaseLogic.ExtractSha256(h + "c"));   // 65 hex chars is not a SHA-256
        }

        [Fact]
        public void EscapeForBatch_DoublesPercent()
        {
            Assert.Equal(@"C:\100%% sure\a&b^c.exe", ReleaseLogic.EscapeForBatch(@"C:\100% sure\a&b^c.exe"));
        }

        [Theory]
        [InlineData("C:\\a\"b\\c.exe")]
        [InlineData("C:\\a\nb\\c.exe")]
        [InlineData("C:\\a\rb\\c.exe")]
        [InlineData("C:\\a\0b\\c.exe")]
        public void EscapeForBatch_UnsafeChars_Throws(string path)
        {
            Assert.Throws<ArgumentException>(() => ReleaseLogic.EscapeForBatch(path));
        }

        [Fact]
        public void EscapeForBatch_Null_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => ReleaseLogic.EscapeForBatch(null));
        }

        [Fact]
        public void GetTempLevel_Null_IsNormal()
        {
            Assert.Equal(TempLevel.Normal, Logic.GetTempLevel(null));
        }

        [Theory]
        [InlineData(40f,   TempLevel.Normal)]
        [InlineData(74.9f, TempLevel.Normal)]
        [InlineData(75f,   TempLevel.Warm)]
        [InlineData(84.9f, TempLevel.Warm)]
        [InlineData(85f,   TempLevel.Hot)]
        [InlineData(99f,   TempLevel.Hot)]
        public void GetTempLevel_Thresholds(float temp, TempLevel expected)
        {
            Assert.Equal(expected, Logic.GetTempLevel(temp));
        }

        [Theory]
        [InlineData(51200, 10240, false, "NET ↓50 ↑10 KB/s")]
        [InlineData(2097152, 524288, false, "NET ↓2.0 ↑0.5 MB/s")]
        [InlineData(10000, 5000, true, "NET ↓80 ↑40 Kbps")]
        [InlineData(250000, 125000, true, "NET ↓2.0 ↑1.0 Mbps")]
        [InlineData(double.NaN, double.PositiveInfinity, false, "NET ↓0 ↑0 KB/s")]
        [InlineData(-100, -50, true, "NET ↓0 ↑0 Kbps")]
        public void FormatNetSpeed_Cases(double rx, double tx, bool useBits, string expected)
        {
            Assert.Equal(expected, Logic.FormatNetSpeed(rx, tx, useBits));
        }
    }
}
