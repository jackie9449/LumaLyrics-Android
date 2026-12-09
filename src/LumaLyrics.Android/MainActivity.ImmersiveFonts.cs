using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

public sealed partial class MainActivity
{
    private Action BuildImmersiveFontControls(LinearLayout parent)
    {
        ImmersiveFontSettings Preferences() => runtime.Settings.ImmersiveFont ?? new();
        void Update(Func<ImmersiveFontSettings, ImmersiveFontSettings> update) =>
            runtime.UpdateSettings(s => s with { ImmersiveFont = update(s.ImmersiveFont ?? new()) });

        Label(parent, "沉浸歌词字体（横竖屏共用）", 14, title: true).AccessibilityHeading = true;
        Button(parent, "从主题复制字体 ›", () =>
        {
            IEnumerable<AndroidOverlayFonts.Option> options =
                AppThemes.All.Select(theme => new AndroidOverlayFonts.Option(
                        AndroidImmersiveFonts.AppPrefix + theme.Id, $"主界面主题 · {theme.Name}"))
                    .Concat(OverlayThemes.All.Select(theme => new AndroidOverlayFonts.Option(
                        AndroidImmersiveFonts.OverlayPrefix + theme.Name, $"悬浮歌词主题 · {theme.Name}")));
            ChooseOverlayOption("从主题复制字体", options, null,
                value => runtime.UpdateSettings(s => AndroidImmersiveFonts.CopyTheme(s, value)));
        });
        Label(parent, "复制会替换当前沉浸字体设置；之后可独立修改，不随原主题变化。", 12, muted: true);
        var custom = Column();
        parent.AddView(custom, -1, -2);
        var customSummary = Label(custom, "", 12, muted: true);
        var baseFamily = Button(custom, "", () => ChooseOverlayOption("基础字体",
            [new("auto", "按语言自动"), new("system", "系统无衬线"), new("serif", "系统衬线")],
            Preferences().UniversalFamily switch { "" or "sans-serif" => "system", "serif" => "serif", _ => "auto" },
            value => Update(p => p with { UniversalFamily = value switch { "system" => "sans-serif", "serif" => "serif", _ => null } })));
        Button(custom, "设置各语言字体", () => ChooseFontLanguage("选择语言", LyricFontLanguages.All,
            null, tag => ShowFontPickerDialog(tag, _ => { }, immersive: true)));
        var remove = Button(custom, "移除自选语言字体", () => ChooseFontLanguage("还原为默认字体",
            (Preferences().Languages?.Languages ?? []).Select(LyricFontLanguages.Get),
            null, tag => SetImmersiveLanguageFont(tag, "")), tone: ButtonTone.Ghost);
        var weight = Button(custom, "", () => ChooseOverlayOption("沉浸歌词字重",
            [new("Normal", "常规"), new("Medium", "中等"), new("SemiBold", "半粗"), new("Bold", "粗体"), new("Black", "特粗")],
            Preferences().Weight, value => Update(p => p with { Weight = value })));
        return () =>
        {
            var preference = Preferences();
            Set(baseFamily, "基础字体：" + (preference.UniversalFamily switch
                { "" or "sans-serif" => "系统无衬线", "serif" => "系统衬线", _ => "按语言自动" }) + " ›");
            var configured = preference.Languages?.Languages ?? [];
            Set(customSummary, string.Join(" · ", configured.Select(tag =>
                $"{LyricFontLanguages.Get(tag).Name}：{AndroidOverlayFontCatalog.DisplayName(preference.Languages!.Fonts[tag])}")));
            Show(customSummary, customSummary.Text?.Length > 0);
            Enable(remove, configured.Any());
            Set(weight, "字重：" + (preference.Weight switch
                { "Normal" => "常规", "Medium" => "中等", "Bold" => "粗体", "Black" => "特粗", _ => "半粗" }) + " ›");
        };
    }

    private void SetImmersiveLanguageFont(string tag, string fontId)
    {
        if (LyricFontLanguages.NormalizeTag(tag) is not { } language ||
            (fontId.Length > 0 && !LanguageFontPreferences.ValidFamily(fontId))) return;
        runtime.UpdateSettings(s =>
        {
            var preference = s.ImmersiveFont ?? new();
            var fonts = preference.Languages ?? new();
            return s with { ImmersiveFont = preference with
            {
                Languages = fontId.Length == 0 ? fonts.Remove(language) : fonts.Set(language, fontId)
            } };
        });
    }
}
