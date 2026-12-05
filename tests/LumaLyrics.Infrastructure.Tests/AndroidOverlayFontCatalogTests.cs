using LumaLyrics.Infrastructure;

namespace LumaLyrics.Infrastructure.Tests;

public sealed class AndroidOverlayFontCatalogTests
{
    [Fact]
    public void EachOfTheThirtyLanguagesHasAtLeastThreeBuiltInChoicesBeyondSystemDefault()
    {
        Assert.Equal(30, LyricFontLanguages.All.Count);
        foreach (var language in LyricFontLanguages.All)
        {
            var options = AndroidOverlayFontCatalog.FilterForLanguage(language.Tag, [], []);
            Assert.Equal("", options[0].Id);
            Assert.True(options.Count(font => font.Id.Length > 0) >= 3, language.Tag);
        }
    }

    [Fact]
    public void SimplifiedChineseOnlyListsItsFourRegionalFaces()
    {
        var options = AndroidOverlayFontCatalog.FilterForLanguage("zh-CN", [], []);
        Assert.Equal(["", "Noto Sans CJK SC", "Noto Sans CJK SC Light", "Noto Sans CJK SC Black", "Noto Serif CJK SC"],
            options.Select(font => font.Id));
        Assert.Equal(250, options[2].FixedWeight);
        Assert.Equal(850, options[3].FixedWeight);
    }

    [Theory]
    [InlineData("zh-Hant")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("ar")]
    [InlineData("he")]
    [InlineData("hi")]
    [InlineData("th")]
    [InlineData("bn")]
    [InlineData("ta")]
    public void ScriptSpecificOptionsBelongToTheRequestedLanguage(string tag)
    {
        var options = AndroidOverlayFontCatalog.FilterForLanguage(tag, [], []);
        Assert.Equal(5, options.Count);
        Assert.All(options.Skip(1), font =>
        {
            Assert.Equal([tag], font.Languages);
            Assert.Empty(font.Scripts);
        });
    }

    [Theory]
    [InlineData("en", true)]
    [InlineData("ru", false)]
    [InlineData("el", false)]
    public void WesternScriptOptionsExcludeUnrelatedAndLatinOnlyFaces(string tag, bool latin)
    {
        var options = AndroidOverlayFontCatalog.FilterForLanguage(tag, [], []);
        string script = LyricFontLanguages.Get(tag).Script;
        Assert.All(options.Skip(1), font => Assert.Contains(script, font.Scripts));
        Assert.Contains(options, font => font.Id == "Noto Sans");
        Assert.Equal(latin, options.Any(font => font.Id == "cursive"));
    }

    [Fact]
    public void CoverageFiltersImportedVendorAndDisplayFontsWhileKeepingSavedChoices()
    {
        bool Covers(string id, string tag)
        {
            Assert.NotEmpty(id);
            Assert.Equal("en", tag);
            return id is "Readable.ttf" or "OneSans";
        }

        var options = AndroidOverlayFontCatalog.FilterForLanguage("en-US",
            ["Readable.ttf", "Unreadable.ttf", "Saved.ttf"], ["OneSans", "PingFang", "Readable.ttf"], Covers, "Saved.ttf");
        Assert.Contains(options, font => font.Id == "OneSans");
        Assert.Contains(options, font => font.Id == "Saved.ttf");
        Assert.Single(options, font => font.Id == "Readable.ttf");
        Assert.DoesNotContain(options, font => font.Id is "PingFang" or "Unreadable.ttf" or "cursive" or "monospace");

        var legacy = AndroidOverlayFontCatalog.FilterForLanguage("zh-Hans", [], [], currentSelectedId: "sans-serif-smallcaps");
        Assert.Equal("sans-serif-smallcaps", legacy[^1].Id);
        Assert.Equal(AndroidOverlayFontCatalog.FindBuiltIn("Carrois Gothic SC")!.Name, legacy[^1].Name);
        Assert.DoesNotContain(legacy, font => font.Id == "Carrois Gothic SC");

        var synced = AndroidOverlayFontCatalog.FilterForLanguage("en", [], [], currentSelectedId: "Noto Sans CJK JP");
        Assert.Equal("Noto Sans CJK JP", synced[^1].Id);
        Assert.Equal("思源黑体 · 日文", synced[^1].Name);
    }

    [Fact]
    public void UnfilteredChoicesDeduplicateAndDefaultVendorCoverageIsChineseOnly()
    {
        var options = AndroidOverlayFontCatalog.FilterForLanguage(null, ["Custom.ttf"], ["custom.ttf", "MiSans"]);
        Assert.Equal(AndroidOverlayFontCatalog.BuiltIn.Count + 2, options.Count);
        Assert.Equal("", options[0].Id);
        Assert.Contains("MiSans", AndroidOverlayFontCatalog.FilterForLanguage("zh-TW", [], ["MiSans"]).Select(font => font.Id));
        Assert.DoesNotContain("MiSans", AndroidOverlayFontCatalog.FilterForLanguage("ja", [], ["MiSans"]).Select(font => font.Id));
    }
}
