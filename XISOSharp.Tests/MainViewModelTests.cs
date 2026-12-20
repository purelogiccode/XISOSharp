#if NET11_0_OR_GREATER
using XISOSharp.Gui.ViewModels;

namespace XISOSharp.Tests;

/// <summary>
/// Pure view-model checks for the bidirectional ZAR tab: a <c>.zar</c> source
/// switches the tab to convert-to-ISO mode, while an image source keeps the
/// pack-to-ZAR behavior and its collision policy.
/// </summary>
public class MainViewModelTests
{
    /// <summary>Verifies the ZAR tab direction, labels, and policy gating follow the source extension.</summary>
    [Fact]
    public void ZarTab_DirectionFollowsSource()
    {
        MainViewModel vm = new();

        Assert.False(vm.ZaIsConvert);
        Assert.Equal("Create ZAR", vm.ZaActionLabel);
        Assert.Equal("Output .zar", vm.ZaOutputLabel);
        Assert.True(vm.ZaCanPickPolicy);

        vm.ZaSource = " game.zar ";
        Assert.True(vm.ZaIsConvert);
        Assert.Equal("Convert to ISO", vm.ZaActionLabel);
        Assert.Equal("Output ISO", vm.ZaOutputLabel);
        Assert.False(vm.ZaCanPickPolicy);

        vm.ZaSource = "game.iso";
        Assert.False(vm.ZaIsConvert);
        Assert.Equal("Create ZAR", vm.ZaActionLabel);
    }

    /// <summary>Verifies the title-info panel formats XBE/XEX JSON fields.</summary>
    [Fact]
    public void FormatTitleInfo_XbeAndXexFields()
    {
        string formatted = MainViewModel.FormatTitleInfo(
            """
            {"kind":"xex","titleName":"XDBF Game","titleIdHex":"0x4D5307E6",
             "gameRegionName":"NTSC","discNumber":1,"discCount":2,"version":5,
             "xexPath":"/default.xex","publisher":"Pub","developer":"Dev",
             "genre":"Action","description":"Desc","hasThumbnail":true}
            """);

        Assert.Contains("Kind: xex", formatted, StringComparison.Ordinal);
        Assert.Contains("Title: XDBF Game", formatted, StringComparison.Ordinal);
        Assert.Contains("Title ID: 0x4D5307E6", formatted, StringComparison.Ordinal);
        Assert.Contains("Region: NTSC", formatted, StringComparison.Ordinal);
        Assert.Contains("Disc number: 1", formatted, StringComparison.Ordinal);
        Assert.Contains("Disc count: 2", formatted, StringComparison.Ordinal);
        Assert.Contains("XEX: /default.xex", formatted, StringComparison.Ordinal);
        Assert.Contains("Publisher: Pub", formatted, StringComparison.Ordinal);
        Assert.Contains("Thumbnail: yes", formatted, StringComparison.Ordinal);
    }

    /// <summary>Verifies GOD/STFS JSON fields and executable path extraction.</summary>
    [Fact]
    public void FormatTitleInfo_GodAndAssetPath()
    {
        string json =
            """
            {"kind":"god","titleName":"Halo 3","titleIdHex":"0x4D5307E6",
             "discNumber":1,"discCount":2,"headerPath":"4D5307E6"}
            """;

        string formatted = MainViewModel.FormatTitleInfo(json);
        Assert.Contains("Kind: god", formatted, StringComparison.Ordinal);
        Assert.Contains("Title: Halo 3", formatted, StringComparison.Ordinal);
        Assert.Contains("GOD header: 4D5307E6", formatted, StringComparison.Ordinal);
        Assert.Null(MainViewModel.TryGetTitleAssetPath(json));

        string xbe = MainViewModel.FormatTitleInfo(
            """{"kind":"xbe","titleName":"Game","xbePath":"/default.xbe"}""");
        Assert.Contains("XBE: /default.xbe", xbe, StringComparison.Ordinal);
        Assert.Equal("/default.xbe", MainViewModel.TryGetTitleAssetPath(
            """{"kind":"xbe","xbePath":"/default.xbe"}"""));
    }

    /// <summary>Verifies unparseable title output is shown verbatim.</summary>
    [Fact]
    public void FormatTitleInfo_Malformed_ReturnsRawText()
    {
        Assert.Equal("not json", MainViewModel.FormatTitleInfo("not json"));
        Assert.Equal("(no title metadata)", MainViewModel.FormatTitleInfo(" "));
    }

    /// <summary>Verifies Extract/Create policy labels map to CLI values with defaults omitted.</summary>
    [Fact]
    public void PolicyAndSymlinkMappings_MapDefaultsToNull()
    {
        Assert.Null(MainViewModel.ExtractNamePolicyArgument("Reject"));
        Assert.Equal("sanitize", MainViewModel.ExtractNamePolicyArgument("Sanitize"));
        Assert.Equal("skip", MainViewModel.ExtractNamePolicyArgument("Skip"));
        Assert.Null(MainViewModel.CreateNamePolicyArgument("Warn"));
        Assert.Equal("auto-rename", MainViewModel.CreateNamePolicyArgument("Auto-rename"));
        Assert.Equal("sanitize", MainViewModel.CreateNamePolicyArgument("sanitize"));
        Assert.Null(MainViewModel.SymlinkModeArgument("Follow"));
        Assert.Equal("skip", MainViewModel.SymlinkModeArgument("Skip"));
        Assert.Equal("reject", MainViewModel.SymlinkModeArgument("Reject"));
        Assert.Throws<InvalidOperationException>(() => MainViewModel.ExtractNamePolicyArgument("bogus"));
    }

    /// <summary>Verifies deterministic conflicts with a non-zero file time but accepts zero/blank.</summary>
    [Fact]
    public void DeterministicAndFileTime_Validation()
    {
        MainViewModel.ValidateDeterministicAndFileTime(deterministic: true, fileTime: "0", "create");
        MainViewModel.ValidateDeterministicAndFileTime(deterministic: true, fileTime: " ", "create");
        MainViewModel.ValidateDeterministicAndFileTime(deterministic: false, fileTime: "now", "create");
        Assert.Throws<InvalidOperationException>(() =>
            MainViewModel.ValidateDeterministicAndFileTime(deterministic: true, fileTime: "now", "create"));
    }

    /// <summary>Verifies the GUI exposes the requested extraction, create, validate and hash defaults.</summary>
    [Fact]
    public void GuiOptions_HaveSafeDefaults()
    {
        MainViewModel vm = new();

        Assert.Equal("Reject", vm.ExNamePolicy);
        Assert.Equal("Follow", vm.CrSymlinkMode);
        Assert.Equal("Warn", vm.CrNamePolicy);
        Assert.Equal("sha1", vm.FhAlgorithm);
        Assert.Equal(["Reject", "Sanitize", "Skip"], vm.ExtractNamePolicies);
        Assert.Equal(["Warn", "Sanitize", "Auto-rename"], vm.CreateNamePolicies);
        Assert.Equal(["Follow", "Skip", "Reject"], vm.SymlinkModes);
        Assert.Equal(["sha1", "sha256", "md5"], vm.HashAlgorithms);
        Assert.False(vm.ExSkipExisting);
        Assert.False(vm.ExContinueOnError);
        Assert.False(vm.CrStrictNames);
        Assert.False(vm.CrDeterministic);
        Assert.False(vm.RwDeterministic);
        Assert.False(vm.CpDeterministic);
        Assert.False(vm.VaStrict);

        Assert.NotNull(vm.Explorer);
        Assert.Equal("Single", vm.VhMode);
        Assert.True(vm.VhIsSingle);
        Assert.False(vm.VhIsBatch);
        Assert.Equal(["Single", "Batch"], vm.VerifyHashModes);
        Assert.Equal("/", vm.CiInternalPath);
        Assert.Equal("Warn", vm.CiNamePolicy);
        Assert.Equal("Follow", vm.CiSymlinkMode);
        Assert.Equal(1, vm.VhJobs);
        Assert.Equal(1, vm.VdJobs);
        Assert.Equal("No executable inspected yet.", vm.XiResultText);
    }

    /// <summary>Verifies the verify-hashes mode toggles the single/batch computed visibility flags.</summary>
    [Fact]
    public void VerifyHashMode_TogglesComputedFlags()
    {
        MainViewModel vm = new();
        vm.VhMode = "Batch";
        Assert.False(vm.VhIsSingle);
        Assert.True(vm.VhIsBatch);
        vm.VhMode = "Single";
        Assert.True(vm.VhIsSingle);
        Assert.False(vm.VhIsBatch);
    }

    /// <summary>Verifies only CISO/CCI sources enable the decompress action.</summary>
    [Fact]
    public void XbCanDecompress_FollowsSourceExtension()
    {
        MainViewModel vm = new();
        Assert.False(vm.XbCanDecompress);
        vm.XbSource = "game.GOD";
        Assert.False(vm.XbCanDecompress);
        vm.XbSource = "game.cso";
        Assert.True(vm.XbCanDecompress);
        vm.XbSource = "game.1.cci";
        Assert.True(vm.XbCanDecompress);
    }
}
#endif
