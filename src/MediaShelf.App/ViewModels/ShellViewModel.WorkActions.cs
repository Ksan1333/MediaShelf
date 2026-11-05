using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ビューア・動画のプレイヤーの下の操作の帯（v0.24.0。2026-10-29 ユーザー希望: 右クリックメニューと同じことをボタンで）。
// 対象は見ている作品だけ（一覧の複数選択には広げない）。名前の変更・移動・削除など元のファイルを変える操作は、
// ファイルを開いたままにしないよう、ビューア・プレイヤーを閉じてから右クリックと同じ手順で行う。
public sealed partial class ShellViewModel
{
    /// <summary>操作の帯の対象: 動画を開いていれば再生中の作品、そうでなければビューアで見ている作品。</summary>
    public WorkRow? ActionWork => IsVideoOpen ? PlayingWork : ViewerCurrent;

    public bool HasActionWork => ActionWork is not null;

    private void NotifyActionWork()
    {
        OnPropertyChanged(nameof(ActionWork));
        OnPropertyChanged(nameof(HasActionWork));
        OnPropertyChanged(nameof(ActionFavoriteText));
        OnPropertyChanged(nameof(CanShowActionAiPrompt));
        RefreshWorkInfo(); // v0.67.0: 情報の欄
    }

    public string ActionFavoriteText => ActionWork?.Work.IsFavorite == true ? "お気に入りから外す" : "お気に入り";

    /// <summary>
    /// 帯のボタン。action は favorite / tags / rename / naming / reveal / external / delete / permanent / exclude / keep / return /
    /// unplan / copy-path / copy-title / contents / browser / exe、年齢区分は age:inherit などで指定する。
    /// </summary>
    [RelayCommand]
    private async Task WorkActionAsync(string? action)
    {
        if (action is null || ActionWork is not { } row)
            return;
        FocusViewedWork(row);
        switch (action)
        {
            case "favorite":
                await ToggleFavoriteAsync(row);
                break;
            case "tags":
                await EditTagsAsync(row);
                break;
            case "reveal":
                Reveal(row);
                break;
            case "external":
                OpenExternal(row);
                break;
            case "copy-path":
                CopyPath(row);
                break;
            case "copy-title":
                CopyTitle(row);
                break;
            case "browser":
                OpenInBrowser(row);
                break;
            case "prompt":
                await ShowAiPromptAsync(row);
                break;
            case "keep":
                await KeepAsync(row);
                break;
            case "return":
                await ReturnToInboxAsync(row);
                break;
            case "unplan":
                await RemoveFromPlanAsync(row);
                break;
            case "naming":
                CloseViewed();
                OpenNamingForWorks(row);
                break;
            case "revert-name":
                CloseViewed();
                await RevertNameAsync(row);
                break;
            case "rename":
                CloseViewed();
                await RenameAsync(row);
                break;
            case "delete":
                CloseViewed();
                await DeleteAsync(row);
                break;
            case "permanent":
                CloseViewed();
                await PermanentDeleteAsync(row);
                break;
            case "exclude":
                CloseViewed();
                await ExcludeFromLibraryAsync(row);
                break;
            case "contents":
                CloseViewed();
                await ShowContentsAsync(row);
                break;
            case "exe":
                await EditGameSettingsAsync(row);
                break;
            default:
                if (action.StartsWith("age:", StringComparison.Ordinal))
                    await SetWorkAgeRatingAsync(action[4..]);
                break;
        }
        RebindViewedRows();
    }

    /// <summary>帯の「移動先」（計画に積む）。</summary>
    [RelayCommand]
    private async Task ActionPlanMoveAsync(MovePresetRow? preset)
    {
        if (preset is null || ActionWork is not { } row)
            return;
        FocusViewedWork(row);
        await PlanMoveAsync(preset);
        RebindViewedRows();
    }

    /// <summary>帯の「すぐ移動」。ファイルを動かすので、先にビューア・プレイヤーを閉じる。</summary>
    [RelayCommand]
    private async Task ActionMoveNowAsync(MovePresetRow? preset)
    {
        if (preset is null || ActionWork is not { } row)
            return;
        FocusViewedWork(row);
        CloseViewed();
        await MoveNowAsync(preset);
    }

    /// <summary>見ている作品だけを一覧で選ぶ（年齢区分・移動先は選択中の作品が対象なので、複数選択に広げない）。</summary>
    private void FocusViewedWork(WorkRow row)
    {
        if (!Items.Contains(row) || (ReferenceEquals(SelectedItem, row) && !IsMultiSelected))
            return;
        _syncingSelection = true;
        try
        {
            if (ReferenceEquals(SelectedItem, row))
                ClearSelectionFlags(row);
            SelectedItem = row;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>元のファイルを変える前に、見ているビューア・動画を閉じる（ファイルを開いたままにしない）。</summary>
    private void CloseViewed()
    {
        if (IsVideoOpen)
            StopPlayer();
        else
            DisposeViewer();
    }

    /// <summary>一覧を読み直すと作品の行が作り直されるので、見ている作品の行を新しいものに差し替える（帯の表示を最新にする）。</summary>
    private void RebindViewedRows()
    {
        WorkRow? Current(WorkRow? row) => row is null ? null : Works.FirstOrDefault(w => w.Work.Id == row.Work.Id) ?? row;
        _viewerWork = Current(_viewerWork);
        if (_viewerImages.Count > 0)
            _viewerImages = [.. _viewerImages.Select(r => Current(r)!)];
        _playerWork = Current(_playerWork);
        if (ViewerCurrent is { } viewed && Current(viewed) is { } fresh && !ReferenceEquals(fresh, viewed))
        {
            _syncingSelection = true;
            try
            {
                ViewerCurrent = fresh;
            }
            finally
            {
                _syncingSelection = false;
            }
        }
        if (IsViewerFull)
            UpdateViewerItems();
        OnPropertyChanged(nameof(PlayingWork));
        NotifyActionWork();
    }
}
