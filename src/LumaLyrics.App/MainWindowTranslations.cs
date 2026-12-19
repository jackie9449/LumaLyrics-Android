using System.Windows;

namespace LumaLyrics.App;

public partial class MainWindow
{
    void RefreshAlbumControls()
    {
        if(!Dispatcher.CheckAccess()){Dispatcher.BeginInvoke(RefreshAlbumControls);return;}
        if(quitting)return;
        var track=coordinator.ActiveTrack;
        ManualTranslationSearchButton.IsEnabled=track!=null && coordinator.Document is {IsSynced:true,Instrumental:false};
        coordinator.TryGetAlbumSourcePreference(track,out var preference);
        AlbumPreferenceBar.Visibility=preference==null?Visibility.Collapsed:Visibility.Visible;
        AlbumPreferenceAction.Tag=preference?.AlbumKey;
        AlbumPreferenceText.Text=preference==null?"":AlbumSourceUi.Summary(preference);
        var runner=coordinator.AlbumApply;
        AlbumApplyProgressBar.Visibility=runner.Progress==null?Visibility.Collapsed:Visibility.Visible;
        if(runner.Progress is not {} progress)return;
        AlbumApplyProgressText.Text=UiText.F($"整专辑应用：{progress.Album} ({progress.Completed}/{progress.Total})");
        AlbumFraction.Value=runner.Fraction;
        AlbumApplyProgressAction.Content=UiText.T(progress.Running?"停止":"关闭");
    }

    void SearchTranslationClicked(object sender,RoutedEventArgs e)
    {
        if(coordinator.ActiveTrack is {} track)new TranslationSearchWindow(coordinator,track){Owner=this}.ShowDialog();
    }

    async void ClearPreferenceClicked(object sender,RoutedEventArgs e)
    {
        if(AlbumPreferenceAction.Tag is string key)await AlbumSourceUi.Clear(coordinator,key,AlbumPreferenceAction);
    }

    void AlbumProgressClicked(object sender,RoutedEventArgs e)
    {
        if(coordinator.AlbumApply.CanStop)coordinator.AlbumApply.Stop();
        else coordinator.AlbumApply.Dismiss();
    }

    bool updatingMainTranslationToggle;

    void MainChineseTranslationToggled(object sender,RoutedEventArgs e)
    {
        if(!updatingMainTranslationToggle && coordinator is not null)
            coordinator.SetTranslationVisibility(MainChineseTranslationToggle.IsChecked==true);
    }

    void RefreshMainTranslationToggle()
    {
        updatingMainTranslationToggle=true;
        try{MainChineseTranslationToggle.IsChecked=settings.ShowChineseTranslation;}
        finally{updatingMainTranslationToggle=false;}
        MainChineseTranslationToggle.ToolTip=settings.ShowChineseTranslation?UiText.T("隐藏中文译文"):UiText.T("显示中文译文");
    }
}
