using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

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
    /// 帯のボタン。action は favorite / tags / rename / reveal / external / delete / permanent / exclude / return /
    /// copy-path / copy-title / contents / browser / exe、年齢区分は age:inherit などで指定する。入れる先は ActionMoveToCommand。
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
            case "return":
                await ReturnToInboxAsync(row);
                break;

            case "rename":
                CloseViewed();
                await RenameAsync(row);
                break;
            case "delete":
            {
                // v1.4.0: ごみ箱へ移したら、ビューアを開いたまま同じ位置の次の作品を出す（受信箱で続けて仕分けられる）
                var reopen = CloseViewedForChange(row);
                await DeleteAsync(row);
                await ReopenViewedAsync(reopen, row);
                break;
            }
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


    /// <summary>ビューア・プレイヤーで前後に移れる作品（サイドバーの一覧と同じ。入っているグループの中だけ）。</summary>
    private List<WorkRow> ViewableRows() =>
        ShownWorks.Where(r => (CanOpenInApp(r.Work) && RootPathOf(r) is not null) || IsInAppVideo(r)).ToList();

    /// <summary>
    /// あとで開き直すときの手がかり: 見ていた作品の Id、入っていたグループ、そのときの開ける作品の並び
    /// （グループの中 = Siblings、一覧全体 = All。どちらも Id）。何も開いていなければ Viewing は false。
    /// </summary>
    private readonly record struct ViewedPlace(bool Viewing, string WorkId, string? Group, IReadOnlyList<string> Siblings, IReadOnlyList<string> All);

    /// <summary>一覧全体（グループに関係なく）で開ける作品。</summary>
    private List<WorkRow> AllViewableRows() =>
        Works.Where(r => (CanOpenInApp(r.Work) && RootPathOf(r) is not null) || IsInAppVideo(r)).ToList();

    /// <summary>
    /// 見ている作品を移す・ごみ箱へ移す前（v1.4.0）: 開き直す手がかりを覚えてから閉じる（ファイルを開いたままにしない）。
    /// </summary>
    private ViewedPlace CloseViewedForChange(WorkRow row)
    {
        var viewing = IsViewerOpen || IsVideoOpen;
        var place = new ViewedPlace(viewing, row.Work.Id, _openGroup,
            viewing ? [.. ViewableRows().Select(r => r.Work.Id)] : [],
            viewing ? [.. AllViewableRows().Select(r => r.Work.Id)] : []);
        CloseViewed();
        return place;
    }

    /// <summary>
    /// 移した・ごみ箱へ移したあと（v1.4.0。v1.4.1: 2026-11-07 ユーザー指摘「入れる先に入れたらビュワーから出てしまうので、次のメディアを自動で開いてほしい」）:
    /// ビューアを開き直す。作品がまだ一覧にあれば（移せなかった・同じ一覧の中へ移した）その作品を開く。
    /// なければ、見ていたグループの中で次（なければ前）の作品、グループに残りがなければ一覧全体で次（なければ前）の作品を開く。
    /// おまかせのシリーズは 2 つ以上でまとまるので、移すとグループの名前が変わることがある。そのときは開く作品のグループに入り直す。
    /// 開ける作品が 1 つもなければ一覧に戻ったまま。状態欄は移した結果のまま。
    /// </summary>
    private async Task ReopenViewedAsync(ViewedPlace place, WorkRow changed)
    {
        if (!place.Viewing)
            return;
        var byId = AllViewableRows().ToDictionary(r => r.Work.Id);
        var next = Pick(place.WorkId, [place.WorkId]) ?? Pick(place.WorkId, place.Siblings) ?? Pick(place.WorkId, place.All);
        if (next is null)
            return;
        if (place.Group is not null && IsGrouped && GroupDisplay == GroupDisplay.Folders && _openGroup != next.GroupLabel)
            OpenGroup(next.GroupLabel); // グループの名前が変わった・空になった: 開く作品のグループに入り直す
        var status = StatusText;
        if (Items.Contains(next))
            FocusViewedWork(next);
        if (IsInAppVideo(next))
            await OpenPlayerAsync(next);
        else
            await OpenViewerAsync(next);
        StatusText = status;

        // order の中で id の次から後ろへ、なければ前へ向かって、まだ一覧にある作品を探す（id が order になければ先頭から）
        WorkRow? Pick(string id, IReadOnlyList<string> order)
        {
            var at = order.ToList().IndexOf(id);
            for (var i = at + 1; i < order.Count; i++)
            {
                if (byId.TryGetValue(order[i], out var row))
                    return row;
            }
            for (var i = Math.Min(at, order.Count - 1); i >= 0; i--)
            {
                if (byId.TryGetValue(order[i], out var row))
                    return row;
            }
            return null;
        }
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
