using Xunit;

namespace SnapFind.Tests
{
    public class UpdateMatchingTests
    {
        [Fact]
        public void Installed_PrefersSingleVersionSetup()
        {
            var assets = new[]
            {
                "ShotCratePortable_v2.5.5.zip",
                "ShotCrateSetup_Rapid_v2.5.5.exe",
                "ShotCrateSetup_v2.5.5.exe"
            };

            Assert.Equal("ShotCrateSetup_v2.5.5.exe", UpdateHelper.SelectAsset(assets, isInstalled: true));
        }

        [Fact]
        public void Portable_PrefersSingleVersionZip()
        {
            var assets = new[]
            {
                "ShotCratePortable_Rapid_v2.5.5.7z.exe",
                "ShotCratePortable_Rapid_v2.5.5.zip",
                "ShotCratePortable_v2.5.5.zip",
                "ShotCrateSetup_v2.5.5.exe"
            };

            Assert.Equal("ShotCratePortable_v2.5.5.zip", UpdateHelper.SelectAsset(assets, isInstalled: false));
        }

        [Fact]
        public void Installed_IgnoresPortablePackages()
        {
            var assets = new[]
            {
                "ShotCratePortable_v2.5.5.zip",
                "ShotCratePortable_v2.5.5.7z.exe"
            };

            Assert.Null(UpdateHelper.SelectAsset(assets, isInstalled: true));
        }

        [Fact]
        public void Portable_DoesNotUseInstaller()
        {
            var assets = new[]
            {
                "ShotCrateSetup_v2.5.5.exe"
            };

            Assert.Null(UpdateHelper.SelectAsset(assets, isInstalled: false));
        }

        [Fact]
        public void Installed_FallsBackToHistoricalEditionSetup()
        {
            var assets = new[]
            {
                "ShotCratePortable_v2.4.8.zip",
                "ShotCrateSetup_Rapid_v2.4.8.exe"
            };

            Assert.Equal("ShotCrateSetup_Rapid_v2.4.8.exe", UpdateHelper.SelectAsset(assets, isInstalled: true));
        }

        [Fact]
        public void Portable_FallsBackToHistoricalZipBefore7z()
        {
            var assets = new[]
            {
                "ShotCratePortable_Rapid_v2.4.8.7z.exe",
                "ShotCratePortable_Rapid_v2.4.8.zip"
            };

            Assert.Equal("ShotCratePortable_Rapid_v2.4.8.zip", UpdateHelper.SelectAsset(assets, isInstalled: false));
        }

        [Fact]
        public void Portable_FallsBackToHistorical7zOnlyWhenZipMissing()
        {
            var assets = new[]
            {
                "ShotCratePortable_Rapid_v2.4.8.7z.exe"
            };

            Assert.Equal("ShotCratePortable_Rapid_v2.4.8.7z.exe", UpdateHelper.SelectAsset(assets, isInstalled: false));
        }

        [Fact]
        public void EmptyAssets_ReturnNull()
        {
            Assert.Null(UpdateHelper.SelectAsset(System.Array.Empty<string>(), isInstalled: true));
            Assert.Null(UpdateHelper.SelectAsset(System.Array.Empty<string>(), isInstalled: false));
        }
    }
}
