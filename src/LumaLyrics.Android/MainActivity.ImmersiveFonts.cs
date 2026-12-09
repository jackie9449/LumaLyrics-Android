using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

public sealed partial class MainActivity
{
    private Action BuildImmersiveFontControls(LinearLayout parent)
    {
        const string Custom = AndroidImmersiveFonts.Custom;
        ImmersiveFontSettings Preferences() => runtime.Settings.ImmersiveFont ?? new();
        void Update(Func<ImmersiveFontSettings, ImmersiveFontSettings> update) =>
            runtime.UpdateSettings(s => s with { ImmersiveFont = update(s.ImmersiveFont ?? new()) });

        Label(parent, "沉浸歌词字体（横竖屏共用）", 14, title: true).AccessibilityHeading = true;
        var source = Button(parent, "", () =>
        {
            IEnumerable<AndroidOverlayFonts.Option> options =
                new[] { new AndroidOverlayFonts.Option(Custom, "独立设置") }
                    .Concat(AppThemes.All.Select(theme => new AndroidOverlayFonts.Option(
                        AndroidImmersiveFonts.AppPrefix + theme.Id, $"主界面主题 · {theme.Name}")))
                    .Concat(OverlayThemes.All.Select(theme => new AndroidOverlayFonts.Option(
                        AndroidImmersiveFonts.OverlayPrefix + theme.Name, $"悬浮歌词主题 · {theme.Name}")));
            ChooseOverlayOption("沉浸歌词字体来源", options, Preferences().Source,
                value => Update(p => p with { Source = value }));
        });
        var detail = Label(parent, "", 12, muted: true);
        var custom = Column();
        parent.AddView(custom, -1, -2);
        var customSummary = Label(custom, "", 12, muted: true);
        Button(custom, "设置各语言字体", () => ChooseFontLanguage("选择语言", LyricFontLanguages.All,
            null, tag => ShowFontPickerDialog(tag, _ => { }, immersive: true)));
        Button(custom, "移除自选语言字体", () => ChooseFontLanguage("还原为默认字体",
            Preferences().Languages.Languages.Select(LyricFontLanguages.Get),
            null, tag => SetImmersiveLanguageFont(tag, "")), tone: ButtonTone.Ghost);
        var weight = Button(custom, "", () => ChooseOverlayOption("沉浸歌词字重",
            [new("Normal", "常规"), new("Medium", "中等"), new("SemiBold", "半粗"), new("Bold", "粗体")],
            Preferences().Weight, value => Update(p => p with { Weight = value })));
        return () =>
        {
            var preference = Preferences();
            string title = AndroidImmersiveFonts.SourceName(preference.Source);
            Set(source, title + " ›");
            bool independent = title == "独立设置";
            Show(custom, independent);
            Show(detail, !independent);
            if (!independent)
                Set(detail, preference.Source.StartsWith(AndroidImmersiveFonts.OverlayPrefix, StringComparison.Ordinal)
                    ? "实时跟随所选悬浮主题的字体、字重和字号；不改变沉浸界面的颜色和材质。"
                    : "跟随所选主界面主题的标题字体和字重；字号仍由沉浸模式设置。");
            var configured = preference.Languages?.Languages ?? [];
            Set(customSummary, string.Join(" · ", configured.Select(tag =>
                $"{LyricFontLanguages.Get(tag).Name}：{AndroidOverlayFontCatalog.DisplayName(preference.Languages!.Fonts[tag])}")));
            Show(customSummary, customSummary.Text?.Length > 0);
            Set(weight, "字重：" + (preference.Weight switch
                { "Normal" => "常规", "Medium" => "中等", "Bold" => "粗体", _ => "半粗" }) + " ›");
        };
    }

    private void SetImmersiveLanguageFont(string tag, string fontId)
    {
        if (LyricFontLanguages.NormalizeTag(tag) is not { } language ||
            (fontId.Length > 0 && !LanguageFontPreferences.ValidFamily(fontId))) return;
        runtime.UpdateSettings(s =>
        {
            var preference = s.ImmersiveFont ?? new();
            if (preference.Source != AndroidImmersiveFonts.Custom) return s;
            var fonts = preference.Languages ?? new();
            return s with { ImmersiveFont = preference with
            {
                Languages = fontId.Length == 0 ? fonts.Remove(language) : fonts.Set(language, fontId)
            } };
        });
    }
}
