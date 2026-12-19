using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.App;

public partial class MainWindow
{
    sealed class AlbumFixture : HttpMessageHandler,ITranslationProvider
    {
        internal static readonly Track Song=new("Own song","Own artist","Own album",10000);
        internal const string Raw="[00:01]We sail home\n[00:04]Across the quiet bay\n[00:08]The stars will guide us";
        internal const string Other="[00:01]We sail away\n[00:04]Across the quiet bay\n[00:08]The stars will guide us";
        const string Chinese="[00:01]我们驶向家乡\n[00:04]穿过宁静海湾\n[00:08]星光为我们引路";
        internal readonly ConcurrentQueue<string> Calls=new();
        internal readonly TaskCompletionSource CatalogEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CatalogCancelled=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<TranslationCandidate>> LookupAsync(Track query,CancellationToken token)
        {
            Calls.Enqueue("NetEase");
            return Task.FromResult<IReadOnlyList<TranslationCandidate>>([
                new(42,Song,Raw,Chinese,"https://example.org/own"){CatalogAlbumId=55},
                new(43,Song,Other,Chinese,"https://example.org/other"){CatalogAlbumId=55}]);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var host=request.RequestUri!.Host;
            if(host.EndsWith(".apple.com",StringComparison.Ordinal))
            {
                CatalogEntered.TrySetResult();
                try{await Task.Delay(Timeout.Infinite,token);}
                finally{CatalogCancelled.TrySetResult();}
            }
            Calls.Enqueue(host);
            var json=host switch
            {
                "api.amll.dev"=>"""{"status":200,"data":{"items":[]}}""",
                "c.y.qq.com"=>"""{"code":0,"data":{"song":{"list":[]}}}""",
                "mobiles.kugou.com"=>"""{"status":1,"data":{"info":[]}}""",
                _=>throw new InvalidOperationException(host)
            };
            return new(HttpStatusCode.OK){Content=new StringContent(json)};
        }
    }

    AlbumFixture? albumFixture;
    CommunityTranslationLookup? fixtureSources;
    AppleAlbumCatalog? fixtureCatalog;
    static readonly string[] OriginalProviders=["NetEase","QqMusic","LRCLIB","Amll","unsupported"];

    PlaybackCoordinator CreateAlbumVerificationCoordinator()
    {
        albumFixture=new();
        fixtureSources=new(albumFixture,albumFixture);
        fixtureCatalog=new(albumFixture);
        var choices=OriginalProviders.Select((key,i)=>new LyricsCandidate(42+i,AlbumFixture.Song,AlbumFixture.Raw,null,false,"{}")
            {ProviderName=key}).ToArray();
        var provider=new ManualLyricsFixtureProvider(choices[0])
            {Handler=(_,_)=>Task.FromResult<IReadOnlyList<LyricsCandidate>>(choices)};
        return new(Dispatcher,store,settings,provider,community:fixtureSources,appleCatalog:fixtureCatalog);
    }

    static async Task AlbumWait(Func<bool> condition,string stage)
    {
        var end=Environment.TickCount64+8000;
        while(!condition())
        {
            if(Environment.TickCount64>=end)throw new TimeoutException(stage);
            await Task.Delay(20);
        }
    }

    static Button AlbumButton(DependencyObject root,string text)=>
        Descendants<Button>(root).Single(b=>Equals(b.Content,UiText.T(text)));
    static void AlbumClick(Button button)
    {
        if(!button.IsEnabled)throw new InvalidOperationException($"Disabled: {button.Content}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    async Task VerifyAlbumSourcesAsync(Dictionary<string,object?> checks)
    {
        var track=AlbumFixture.Song;
        settings.LibraryPath="own-album";
        settings.OnlineLookup=false;
        settings.AutoPrefetchLibrary=false;
        settings.ShowChineseTranslation=false;
        settings.ReduceMotion=true;
        AppMotion.Configure(true);
        using var lyrics=new LyricsRepository(Path.Combine(store.Root,"lyrics.db"));
        using var translations=new TranslationRepository(store.Root);
        lyrics.SyncLibrary(new("own-album",1,[new("one",track)],"own"));
        coordinator.Import(track,AlbumFixture.Raw,"own",false);
        coordinator.SetTranslationVerificationSnapshot(track,1000);
        settings.OnlineLookup=true;
        try
        {
            await VerifyAlbumCandidatesAsync(checks);
            var seed=await coordinator.SearchManualTranslationsAsync(track,null,CommunityTranslationSource.NetEase,default);
            var same=seed.Results.Candidates.Single(c=>c.SameOriginalSource!=null);
            // Keep the runner at its foreground barrier while WPF measures all layouts.
            using(coordinator.EnterForegroundLookup())
            {
                await coordinator.ApplyManualTranslationToAlbumAsync(seed,same,true);
                await AlbumWait(()=>AlbumPreferenceBar.IsVisible && AlbumApplyProgressBar.IsVisible,"album bars");
                var active=translations.FindActive(track,seed.Original)!;
                checks["album.seed"]=translations.IsAlbumAppliedTranslation(track,seed.Original,active.Revision)
                    && coordinator.AlbumApply.CanStop && AlbumPreferenceText.Text==UiText.F($"原词与译文：{UiText.T("网易云音乐")}");
                await VerifyAlbumLayoutAsync(checks);
            }
            await albumFixture!.CatalogEntered.Task.WaitAsync(TimeSpan.FromSeconds(6));
            AlbumClick(AlbumApplyProgressAction);
            await coordinator.AlbumApply.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            await AlbumWait(()=>Equals(AlbumApplyProgressAction.Content,UiText.T("关闭")),"stop");
            checks["album.stop"]=albumFixture.CatalogCancelled.Task.IsCompleted && coordinator.AlbumApply.CanDismiss;
            AlbumClick(AlbumApplyProgressAction);
            await AlbumWait(()=>!AlbumApplyProgressBar.IsVisible && AlbumPreferenceBar.IsVisible,"dismiss");
            checks["album.dismiss"]=coordinator.AlbumApply.Progress==null && AlbumPreferenceBar.IsVisible;

            await VerifyTranslationDialogAsync(()=>AlbumClick(ManualTranslationSearchButton),false,checks);
            var manual=translations.FindActive(track,seed.Original)!;
            checks["translation.same"]=manual.Record.Manual && lyrics.FindReadOnly(track)?.Raw==AlbumFixture.Raw
                && !translations.IsAlbumAppliedTranslation(track,seed.Original,manual.Revision);
            using(var db=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {DataSource=Path.Combine(store.Root,"translations.db"),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly}.ToString()))
            {
                db.Open();
                using var command=db.CreateCommand();
                command.CommandText="SELECT count(*) FROM AlbumAppliedTranslations";
                checks["translation.markerRemoved"]=Convert.ToInt32(command.ExecuteScalar())==0;
            }
            for(int i=1;i<=22;i++)translations.UpsertPreference(track with{Album=$"Own extra album {i}",Title=$"Song {i}"},
                null,AlbumLyricSource.Amll,AlbumLyricSource.QqMusic,true,true);
            // The album seed itself marks attempts. Check individual protection in fresh generations.
            var fresh=translations.UpsertPreference(track,null,AlbumLyricSource.NetEase,AlbumLyricSource.NetEase,true,true);
            var pairedHash=seed.Targets.Keys.Single().Translation.SourceHash;
            checks["translation.unprotectedBeforePair"]=!translations.HasAttempt(fresh,track,null)
                && !translations.HasAttempt(fresh,track,pairedHash);
            await VerifyAlbumLibraryAsync(checks,translations);
            var binding=lyrics.FindReadOnly(track)!;
            var switched=translations.FindActive(track,new LrcParser().Parse(AlbumFixture.Other))!;
            var preference=translations.FindForTrack(track)!;
            checks["translation.pair"]=binding.Manual && binding.Raw==AlbumFixture.Other && switched.Record.Manual
                && switched.Record.Translation.Lines.First().Text=="我们驶向家乡" && coordinator.Document?.Raw==binding.Raw;
            checks["translation.overrides"]=preference==fresh && switched.Record.Translation.SourceHash==pairedHash
                && translations.HasAttempt(preference,track,null)
                && translations.HasAttempt(preference,track,switched.Record.Translation.SourceHash) && !coordinator.HasPendingOverrideProtection;
            await VerifyAlbumProtectionAsync(checks);
        }
        finally
        {
            coordinator.AlbumApply.Stop();
            await coordinator.AlbumApply.Completion;
            fixtureCatalog?.Dispose();
            fixtureSources?.Dispose();
        }
    }

    async Task VerifyAlbumCandidatesAsync(Dictionary<string,object?> checks)
    {
        var dialog=new CandidateWindow(coordinator){Owner=this};
        dialog.Show();
        try
        {
            var list=Descendants<ListBox>(dialog).Single();
            var filter=Descendants<ComboBox>(dialog).Single();
            var apply=AlbumButton(dialog,"应用到整张专辑…");
            checks["candidate.structure"]=Descendants<TextBox>(dialog).Count(t=>t.IsReadOnly)==1
                && AlbumButton(dialog,"手动填写歌名 / 歌手搜索").IsVisible && !apply.IsEnabled && filter.Items.Count==5;
            for(int i=1;i<=4;i++)
            {
                var source=OriginalProviders[i-1];
                filter.SelectedIndex=i;
                await AlbumWait(()=>list.Items.Count==1,source);
                list.SelectedIndex=0;
                checks["candidate."+source]=((LyricsCandidate)list.SelectedItem).ProviderName==source && apply.IsEnabled;
                _=Dispatcher.BeginInvoke(()=>{
                    var prompt=Application.Current.Windows.OfType<Window>().Single(w=>w.Owner==dialog);
                    var labels=Descendants<Button>(prompt).Select(b=>b.Content).ToArray();
                    checks["candidate.mode."+source]=labels.Contains(UiText.T("仅应用原词"))
                        && labels.Contains(UiText.T("应用原词与译文"))==(source!="LRCLIB");
                    prompt.Close();
                });
                AlbumClick(apply);
            }
            filter.SelectedIndex=0;
            await AlbumWait(()=>list.Items.Count==5,"all providers");
            list.SelectedIndex=4;
            checks["candidate.all"]=list.Items.Cast<LyricsCandidate>().Select(c=>c.ProviderName).SequenceEqual(OriginalProviders) && !apply.IsEnabled;
        }
        finally{dialog.Close();}
    }

    async Task VerifyAlbumLayoutAsync(Dictionary<string,object?> checks)
    {
        var original=UiText.Language;
        Height=820;
        foreach(var language in new[]{"zh-Hans","zh-Hant","en","ja"})
        {
            UiText.SetLanguage(language);
            foreach(var key in new[]{"手动搜译文","手动搜译文…","来源筛选","全部来源","网易云音乐","QQ 音乐","LRCLIB",
                "AMLL TTML","酷狗音乐","搜索","搜索中…","与当前原词对应","原词版本不同 · 可同时切换","使用所选译文",
                "应用到整张专辑…","仅应用原词","应用原词与译文","仅应用译文","专辑来源偏好","展开其余 {0} 项","关闭",
                "平台机翻","显著缺段","局部对齐：{0}/{1}","关键词","预览"})UiText.T(key);
            ManualTranslationSearchButton.Content=UiText.T("搜译文");
            AlbumPreferenceAction.Content=UiText.T("清除");
            RefreshAlbumControls();
            foreach(var theme in AppThemes.All)
            {
                SelectUiTheme(theme.Id,false);
                foreach(var width in new[]{1220,980,820})
                {
                    Width=width;
                    await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    UpdateLayout();
                    var key=$"album.{language}.{theme.Id}.{width}";
                    bool Inside(FrameworkElement element)
                    {
                        var rect=element.TransformToAncestor(LyricContent).TransformBounds(new Rect(element.RenderSize));
                        return element.IsVisible && rect.Width>0 && rect.Height>0 && rect.Left>=-.5 && rect.Top>=-.5
                            && rect.Right<=LyricContent.ActualWidth+.5 && rect.Bottom<=LyricContent.ActualHeight+.5;
                    }
                    checks[key+".fit"]=new FrameworkElement[]{AlbumPreferenceBar,AlbumApplyProgressBar,ManualTranslationSearchButton,
                        AlbumPreferenceAction,AlbumApplyProgressAction,AlbumFraction,AlbumPreferenceText,AlbumApplyProgressText,LyricsScroll}
                        .All(Inside) && coordinator.AlbumApply.CanStop && Math.Abs(ActualWidth-width)<1 && LabelsFit(LyricsPage);
                    AuditButtonBounds(LyricsPage,checks,key);
                }
            }
            checks["album.missing."+language]=UiText.MissingKeys.ToArray();
            checks["album.localized."+language]=UiText.MissingKeys.Count==0;
        }
        UiText.SetLanguage(original);
        ManualTranslationSearchButton.Content=UiText.T("搜译文");
        AlbumPreferenceAction.Content=UiText.T("清除");
        RefreshAlbumControls();
    }

    async Task VerifyTranslationDialogAsync(Action open,bool paired,Dictionary<string,object?> checks)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _=Dispatcher.BeginInvoke(async()=>{
            TranslationSearchWindow? dialog=null;
            try
            {
                await AlbumWait(()=>Application.Current.Windows.OfType<TranslationSearchWindow>().Any(w=>w.IsVisible),"translation entry");
                dialog=Application.Current.Windows.OfType<TranslationSearchWindow>().Single();
                var lists=Descendants<ListBox>(dialog).ToArray();
                var filter=Descendants<ComboBox>(dialog).Single();
                var preview=Descendants<TextBox>(dialog).Single(t=>t.IsReadOnly);
                bool LoadedBoth()=>lists.All(l=>l.HasItems);
                await AlbumWait(LoadedBoth,"translation candidates");
                var titles=Descendants<TextBlock>(dialog).Select(t=>t.Text).ToArray();
                checks["translation.sections."+paired]=lists.Length==2 && titles.Contains(UiText.T("与当前原词对应"))
                    && titles.Contains(UiText.T("原词版本不同 · 可同时切换")) && filter.Items.Count==5;
                if(!paired)
                {
                    var calls=albumFixture!.Calls;
                    string[] expected=["NetEase","api.amll.dev","c.y.qq.com","mobiles.kugou.com"];
                    for(int i=0;i<expected.Length;i++)
                    {
                        calls.Clear();
                        filter.SelectedIndex=i+1;
                        await AlbumWait(()=>!calls.IsEmpty && (i==0?LoadedBoth():
                            Descendants<TextBlock>(dialog).Any(t=>t.Text==UiText.T("未找到匹配的译文候选。"))),expected[i]);
                        checks["translation.filter."+expected[i]]=calls.All(h=>h==expected[i]) && (i==0 || lists.All(l=>!l.HasItems));
                    }
                    calls.Clear();
                    filter.SelectedIndex=0;
                    await AlbumWait(LoadedBoth,"all translations");
                    checks["translation.all"]=calls.ToHashSet().SetEquals(expected);
                }
                lists[paired?1:0].SelectedIndex=0;
                checks["translation.preview."+paired]=preview.Text.Contains(paired?"We sail away":"We sail home")
                    && preview.Text.Contains("我们驶向家乡") && preview.Text.Contains("The stars will guide us") && preview.Text.Contains("星光为我们引路");
                AlbumClick(AlbumButton(dialog,"使用所选译文"));
                await AlbumWait(()=>!dialog.IsVisible,"translation commit");
                checks["translation.saved."+paired]=dialog.DialogResult==true;
                done.SetResult();
            }
            catch(Exception e){dialog?.Close();done.SetException(e);}
        });
        open();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(40));
    }

    async Task VerifyAlbumLibraryAsync(Dictionary<string,object?> checks,TranslationRepository repo)
    {
        var preferences=new SettingsWindow(coordinator,id=>SelectUiTheme(id,false)){Owner=this,Width=820,Height=820};
        try
        {
            preferences.Show();
            preferences.SelectLibrarySongs();
            var workspace=preferences.Library;
            var panel=workspace.Songs;
            await panel.Reload(true);
            var list=panel.SongList;
            await AlbumWait(()=>list.Items.Count==1,"library list");
            preferences.UpdateLayout();
            checks["library.structure"]=workspace.Navigation.Items.Count==4 && Descendants<ComboBox>(panel).Count()==1
                && Descendants<TextBox>(panel).Count()==1;
            var row=(ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var menu=row.ContextMenu!;
            var press=new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Right)
                {RoutedEvent=Mouse.PreviewMouseDownEvent};
            row.RaiseEvent(press);
            menu.PlacementTarget=row;
            menu.IsOpen=true;
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            var command=menu.Items.OfType<MenuItem>().Single(i=>Equals(i.Header,UiText.T("手动搜译文…")));
            checks["library.menu"]=press.Handled && command.IsEnabled && menu.Items.IndexOf(command)==1;
            await VerifyTranslationDialogAsync(()=>command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)),true,checks);
            workspace.Select(0);
            var library=workspace.Overview;
            Button[] Clears()=>Descendants<Button>(library).Where(b=>Equals(b.Content,UiText.T("清除"))).ToArray();
            await AlbumWait(()=>Clears().Length==20,"preference rows");
            var more=Descendants<Expander>(library).Single(e=>Equals(e.Header,UiText.F($"展开其余 {3} 项")));
            checks["library.collapsed"]=!more.IsExpanded && repo.GetAllPreferences().Count==23;
            more.IsExpanded=true;
            preferences.UpdateLayout();
            checks["library.expanded"]=Clears().Length==23 && Descendants<Button>(more).Count(b=>b.IsVisible)==3;
            checks["library.bounds"]=Math.Abs(preferences.ActualWidth-820)<1 && Descendants<Button>(library).All(b=>{
                var bounds=b.TransformToAncestor(library).TransformBounds(new Rect(b.RenderSize));
                return bounds.Left>=0 && bounds.Right<=library.ActualWidth+.5;
            });
            var clear=Clears().First(b=>Descendants<TextBlock>((Grid)b.Parent).Any(t=>t.Text.StartsWith("Own extra album ")));
            var before=repo.GetAllPreferences();
            AlbumClick(clear);
            await AlbumWait(()=>!clear.IsLoaded,"clear preference");
            var after=repo.GetAllPreferences();
            checks["library.clear"]=after.Count==22 && before.Except(after).Count()==1 && repo.FindForTrack(AlbumFixture.Song)!=null;
        }
        finally{preferences.Close();}
    }

    async Task VerifyAlbumProtectionAsync(Dictionary<string,object?> checks)
    {
        var isolated=new SettingsStore(Path.Combine(store.Root,"blocked"));
        Directory.CreateDirectory(isolated.Root);
        var queue=Path.Combine(isolated.Root,"pending-individual-overrides.json");
        File.WriteAllText(queue,"[broken");
        var track=AlbumFixture.Song;
        using var repo=new TranslationRepository(isolated.Root);
        var pref=repo.UpsertPreference(track,null,AlbumLyricSource.NetEase,AlbumLyricSource.NetEase,true,true);
        var candidate=new TranslationCandidate(42,track,AlbumFixture.Raw,"","https://example.org/own"){CatalogAlbumId=55};
        await using var subject=new PlaybackCoordinator(Dispatcher,isolated,new(){OnlineLookup=true,AutoPrefetchLibrary=false},
            new ManualLyricsFixtureProvider(candidate.OriginalCandidate),community:fixtureSources,appleCatalog:fixtureCatalog);
        bool blocked=false,exported=false,refused=false;
        try{await subject.ApplyManualLyricsToAlbumAsync(track,candidate.OriginalCandidate,AlbumSourceApplyMode.LyricsOnly);}
        catch(InvalidDataException e){blocked=e.Message=="单曲覆盖记录尚未同步。";}
        try{await subject.RunWithBackupLockAsync(_=>Task.FromResult(exported=true),default);}
        catch(InvalidDataException){refused=true;}
        checks["album.protected"]=blocked && subject.HasPendingOverrideProtection && repo.FindForTrack(track)==pref
            && subject.AlbumApply.Progress==null && File.ReadAllText(queue)=="[broken";
        checks["album.backupBlocked"]=refused && !exported;
    }
}
