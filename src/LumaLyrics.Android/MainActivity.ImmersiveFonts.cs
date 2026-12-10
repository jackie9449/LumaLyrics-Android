using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

public sealed partial class MainActivity
{
    private string TargetImmersiveThemeId() =>
        ImmersiveFontProfiles.CanonicalThemeId(immersiveFontThemeId ?? runtime.Settings.UiTheme);

    private Action BuildImmersiveFontControls(LinearLayout parent)
    {
        ImmersiveFontSettings Preferences() => AndroidImmersiveFonts.GetProfile(runtime.Settings, TargetImmersiveThemeId());
        void Update(string id, Func<ImmersiveFontSettings, ImmersiveFontSettings> update, bool persist = true) =>
            runtime.UpdateSettings(s => AndroidImmersiveFonts.UpdateProfile(s, id, update), persist);

        Label(parent, "沉浸歌词字体（按应用主题独立保存 · 横竖屏共用）", 14, title: true).AccessibilityHeading = true;
        var selector = Button(parent, "", () =>
        {
            string active = ImmersiveFontProfiles.CanonicalThemeId(runtime.Settings.UiTheme);
            var choices = AppThemes.All.Select(theme => new AndroidOverlayFonts.Option(theme.Id, theme.Name +
                (theme.Id == active ? "（当前主题）" : "") +
                (AndroidImmersiveFonts.IsCustomized(runtime.Settings, theme.Id) ? "（已自定义）" : "")));
            ChooseOverlayOption("选择要配置的主题", choices, TargetImmersiveThemeId(), id =>
            {
                immersiveFontThemeId = id == active ? null : id;
                refresh?.Invoke();
            });
        });
        Button(parent, "从主题复制字体 ›", () =>
        {
            var target = TargetImmersiveThemeId();
            var options = AppThemes.All.Where(theme => theme.Id != target && AndroidImmersiveFonts.IsCustomized(runtime.Settings, theme.Id))
                    .Select(theme => new AndroidOverlayFonts.Option(AndroidImmersiveFonts.ImmersivePrefix + theme.Id, $"沉浸歌词 · {theme.Name}"))
                    .Concat(AppThemes.All.Select(theme => new AndroidOverlayFonts.Option(
                        AndroidImmersiveFonts.AppPrefix + theme.Id, $"主界面主题 · {theme.Name}")))
                    .Concat(OverlayThemes.All.Select(theme => new AndroidOverlayFonts.Option(
                        AndroidImmersiveFonts.OverlayPrefix + theme.Name, $"悬浮歌词主题 · {theme.Name}")));
            ChooseOverlayOption("从主题复制字体", options, null,
                value => runtime.UpdateSettings(s => AndroidImmersiveFonts.CopyTheme(s, value, target)));
        });
        Label(parent, "各应用主题的沉浸字体与字号独立保存；复制仅替换所选主题，之后可独立修改。", 12, muted: true);
        var custom = Column();
        parent.AddView(custom, -1, -2);
        var customSummary = Label(custom, "", 12, muted: true);
        var baseFamily = Button(custom, "", () =>
        {
            var target = TargetImmersiveThemeId();
            ChooseOverlayOption("基础字体", [new("auto", "按语言自动"), new("sans-serif", "系统无衬线"), new("serif", "系统衬线")],
                Preferences().UniversalFamily ?? "auto", value => Update(target, p => p with { UniversalFamily = value == "auto" ? null : value }));
        });
        Button(custom, "设置各语言字体", () =>
        {
            var target = TargetImmersiveThemeId();
            ChooseFontLanguage("选择语言", LyricFontLanguages.All, null, tag => ShowFontPickerDialog(tag, _ => { }, immersiveThemeId: target));
        });
        var remove = Button(custom, "移除自选语言字体", () =>
        {
            var target = TargetImmersiveThemeId();
            ChooseFontLanguage("还原为默认字体", Preferences().Languages.Languages.Select(LyricFontLanguages.Get),
                null, tag => SetImmersiveLanguageFont(target, tag, ""));
        }, tone: ButtonTone.Ghost);
        var weight = Button(custom, "", () =>
        {
            var target = TargetImmersiveThemeId();
            ChooseOverlayOption("沉浸歌词字重",
                [new("Normal", "常规"), new("Medium", "中等"), new("SemiBold", "半粗"), new("Bold", "粗体"), new("Black", "特粗")],
                Preferences().Weight, value => Update(target, p => p with { Weight = value }));
        });
        var refreshSize = Slider(custom, "字号", " sp", AndroidImmersiveFonts.MinimumSize, AndroidImmersiveFonts.MaximumSize,
            () => Preferences().SizeSp ?? AndroidImmersiveFonts.DefaultSize,
            (size, persist) => Update(TargetImmersiveThemeId(), p => p with { SizeSp = size }, persist));
        var reset = Button(custom, "重置此主题字体", () => runtime.UpdateSettings(s => AndroidImmersiveFonts.ResetProfile(s, TargetImmersiveThemeId())),
            tone: ButtonTone.Ghost);
        return () =>
        {
            var target = AppThemes.Find(TargetImmersiveThemeId());
            bool current = target.Id == ImmersiveFontProfiles.CanonicalThemeId(runtime.Settings.UiTheme);
            Set(selector, $"配置主题：{target.Name}{(current ? "（当前主题）" : "")} ›");
            refreshSize();
            Enable(reset, AndroidImmersiveFonts.IsCustomized(runtime.Settings, target.Id));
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

    private void SetImmersiveLanguageFont(string themeId, string tag, string fontId)
    {
        if (LyricFontLanguages.NormalizeTag(tag) is not { } language ||
            (fontId.Length > 0 && !LanguageFontPreferences.ValidFamily(fontId))) return;
        runtime.UpdateSettings(s => AndroidImmersiveFonts.UpdateProfile(s, themeId, p => p with
        {
            Languages = fontId.Length == 0 ? p.Languages.Remove(language) : p.Languages.Set(language, fontId)
        }));
    }
}
