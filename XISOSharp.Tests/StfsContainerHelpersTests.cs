using System.Text;
using StfsSharp;
using XISOSharp.BlockDevice;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// STF-04 acceptance: GOD containers expose a public block-device adapter and
/// direct factories over both paths and already-open <see cref="GodVolume"/>
/// instances, and StfsSharp's <see cref="StfsFile"/> helpers drive container
/// detection/opening consistently.
/// </summary>
public sealed class StfsContainerHelpersTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    [Fact]
    public void GodVolumeBlockDevice_PublicFactoriesReadLogicalImage()
    {
        string work = Path.Combine(Path.GetTempPath(), $"xiso_stf04_{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        _tempDirs.Add(work);
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "readme.txt"), "STF-04 GOD adapter\n");
        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));
        string god = SyntheticGodContainer.CreateFromIso(iso, Path.Combine(work, "4D5307E6"),
            titleName: "STF-04", titleId: 0x4D5307E6);
        byte[] expected = File.ReadAllBytes(iso);

        Assert.True(StfsFile.IsContainer(god));
        Assert.True(XisoImageSource.IsGodImage(god));

        // Path factory (constructor and XisoImageSource helper).
        using (GodVolumeBlockDevice direct = new(god))
        {
            Assert.Equal(expected.Length, direct.Length);
            Assert.Equal(god, direct.HeaderPath);
            Assert.Equal(god + ".data", direct.DataDirectory);
            Assert.Equal("STF-04", GodHeader.ReadTitle(direct.HeaderPath)?.TitleName);
            Assert.Equal(god, direct.Volume.HeaderPath);
            byte[] actual = new byte[expected.Length];
            Assert.Equal(expected.Length, direct.Read(0, actual));
            Assert.Equal(expected, actual);
            Assert.Throws<NotSupportedException>(() => direct.Write(0, actual));
        }

        using (GodVolumeBlockDevice viaFactory = XisoImageSource.OpenGodBlockDevice(god))
        {
            byte[] actual = new byte[expected.Length];
            Assert.Equal(expected.Length, viaFactory.Read(0, actual));
            Assert.Equal(expected, actual);
        }

        // Existing GodVolume wrappers (constructor and static/typed factories).
        GodVolume volume = StfsFile.OpenGodVolume(god);
        using (GodVolumeBlockDevice wrapped = new(volume))
        {
            byte[] actual = new byte[expected.Length];
            Assert.Equal(expected.Length, wrapped.Read(0, actual));
            Assert.Equal(expected, actual);
            Assert.Same(volume, wrapped.Volume);
        }

        Assert.True(volume.IsDisposed);

        using (GodVolumeBlockDevice fromVolume = GodVolumeBlockDevice.FromVolume(StfsFile.OpenGodVolume(god)))
        {
            Assert.Equal(expected.Length, fromVolume.Length);
        }

        using (GodVolumeBlockDevice viaOpenGod = XisoImageSource.OpenGodBlockDevice(StfsFile.OpenGodVolume(god)))
        {
            Assert.Equal(expected.Length, viaOpenGod.Length);
        }

        using (var viaOpenDevice = XisoImageSource.OpenBlockDevice(StfsFile.OpenGodVolume(god)))
        {
            Assert.Equal(expected.Length, viaOpenDevice.Length);
        }
    }

    [Fact]
    public void StfsFile_HelpersRecognizeBothContainerFamilies()
    {
        string work = Path.Combine(Path.GetTempPath(), $"xiso_stf04_stfs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        _tempDirs.Add(work);
        string package = Path.Combine(work, "xbla-package");
        SyntheticStfsPackage.Create(package, [
            new SyntheticStfsFile("readme.txt", Encoding.UTF8.GetBytes("stfs\n")),
        ], titleName: "STF-04 STFS");

        Assert.True(StfsFile.IsContainer(package));
        using StfsPackage opened = StfsFile.OpenPackage(package);
        Assert.Equal("STF-04 STFS", opened.Info.TitleName);
        using StfsImage image = (StfsImage)XisoImageFactory.Open(package);
        Assert.Equal(XisoImageFormat.Stfs, image.Format);
        Assert.NotEmpty(image.List());
    }
}
