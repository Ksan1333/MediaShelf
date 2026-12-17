using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// ---- フォルダーごとの並べ替えとグループ（2026-11-27 ユーザー希望「グループ化や並び替えの設定はそのフォルダだけに限定してそれは記憶して」。
//      ユーザー回答「入ったフォルダーごと」）----
// - フォルダーの階層（GroupBy.Tree）で入ったフォルダーの中で並べ替え・グループを変えると、そのフォルダーだけに覚える（settings.json の FolderViews）。
//   いちばん上（フォルダーに入っていない）で変えたときは、今までどおりメディア（メディアでなければ共通の表示）に覚える
// - フォルダーに入る・戻ると、そのフォルダーに覚えた表示にする。覚えていないフォルダー（下のフォルダーも）はメディアの表示
// - フォルダーの中でグループを日時・年齢区分・なしにすると、そのフォルダーの中（下の階層も）の作品だけをその分け方で並べる。
//   帯はフォルダーの階層と同じ道筋で、戻る（Backspace・←）・区切りで上のフォルダーへ戻れる
// - カードの大きさ・カードとリストの切り替えは今までどおり（大きさは画面ごと、リストはメディアごと）
public sealed partial class ShellViewModel
{
    /// <summary>フォルダーだけの表示（フォルダー〔ルートの Id|相対パス〕→ 並べ替え・グループ）。</summary>
    private readonly Dictionary<string, FolderViewSettings> _folderViews = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>表示を覚える今のフォルダー（フォルダーの階層で入ったフォルダー）。いちばん上・フォルダーの階層でない一覧では null。</summary>
    private string? _scopeFolder;

    /// <summary>フォルダーの中で、フォルダーの階層でない分け方（日時など）で並べている（そのフォルダーの中の作品だけ）。</summary>
    private bool IsFolderScopedList => _scopeFolder is not null && !IsTreeView && IsGalleryPage;

    /// <summary>右上のメニュー・右クリックの先頭に出す一文（どこに覚えるか）。</summary>
    public string ViewScopeNote => _scopeFolder is { } folder ? $"並べ替え・グループは「{TreeLabel(folder)}」だけに覚えます" : MediaViewNote;

    /// <summary>並べ替え・グループ・表示の形を、この画面（メディア・作者のページ・入ったフォルダー）だけに覚えていて、はじめの形と違う。</summary>
    public bool HasOwnView => IsGalleryPage && (_scopeFolder is { } folder
        ? _folderViews.TryGetValue(folder, out var own) && own != new FolderViewSettings(ScopeBaseView.SortBy, ScopeBaseView.SortDescending, ScopeBaseView.GroupBy)
        : _viewMediaId is { } id && _mediaViews.TryGetValue(id, out var kept) && kept with { CardSize = default } != DefaultViewOf(id) with { CardSize = default });

    /// <summary>パンくずの右に出す「どこに覚えたか」。</summary>
    public string OwnViewText => _scopeFolder is { } folder ? $"「{TreeLabel(folder)}」だけの並べ方"
        : ViewNav?.Media is { } media ? $"「{media.Name}」だけの並べ方" : "作者のページの並べ方";

    private void RaiseViewScope()
    {
        OnPropertyChanged(nameof(ViewScopeNote));
        OnPropertyChanged(nameof(HasOwnView));
        OnPropertyChanged(nameof(OwnViewText));
    }

    /// <summary>「既定に戻す」: この画面だけに覚えた並べ替え・グループ・表示の形を忘れて、はじめの形で並べ直す（作品には触れない）。</summary>
    [RelayCommand]
    private void ResetOwnView()
    {
        if (!HasOwnView)
            return;
        var name = _scopeFolder is { } scope ? TreeLabel(scope) : ViewNav?.Media?.Name ?? "作者のページ";
        if (_scopeFolder is { } folder)
        {
            _folderViews.Remove(folder);
            _scopeFolder = null;
            MoveToFolderScope(folder);
        }
        else
        {
            _mediaViews.Remove(_viewMediaId!);
            ApplyOpenMediaView();
            ResetShown();
            ApplyFilter();
            RefreshMediaRows(); // 設定の行の「一覧: …」
        }
        RaiseViewScope();
        SaveSettings();
        StatusText = $"「{name}」の並べ方を、はじめの形に戻しました";
    }

    private void LoadFolderViews(ViewSettings view)
    {
        _folderViews.Clear();
        foreach (var (folder, folderView) in view.FolderViews ?? [])
            _folderViews[folder] = folderView;
    }

    /// <summary>フォルダーに覚えていないときの表示（今のメディアの表示。メディアでなければ共通の表示）。</summary>
    private MediaViewSettings ScopeBaseView =>
        _viewMediaId is { } id && _media.FirstOrDefault(m => m.Id == id) is { } media ? ViewOfMedia(media) : _commonView;

    /// <summary>
    /// 表示を覚えるフォルダーを folder にし、そのフォルダーに覚えた表示（なければメディアの表示）の並べ替え・グループにする。
    /// 一覧は作り直さない（呼ぶ側で）。並べ替えかグループが変わったら true（並べ直しが要る）。
    /// </summary>
    private bool SetFolderScope(string? folder)
    {
        if (string.Equals(folder, _scopeFolder, StringComparison.OrdinalIgnoreCase))
            return false;
        _scopeFolder = folder;
        var baseView = ScopeBaseView;
        var own = folder is not null && _folderViews.TryGetValue(folder, out var saved) ? saved : null;
        var (sortBy, descending, groupBy) = own is not null ? (own.SortBy, own.SortDescending, own.GroupBy) : (baseView.SortBy, baseView.SortDescending, baseView.GroupBy);
        var changed = sortBy != SortBy || descending != SortDescending || groupBy != GroupBy;
        // グループを変えると LeaveGroupsForViewChange でメディアのカードから出てしまうので、入っているメディアを戻す
        var openMedia = _openMedia;
        _applyingView = true;
        try
        {
            SortBy = sortBy;
            SortDescending = descending;
            GroupBy = groupBy;
        }
        finally
        {
            _applyingView = false;
        }
        _openMedia = openMedia;
        RaiseViewScope();
        return changed;
    }

    /// <summary>
    /// フォルダーの階層のフォルダー（null ならいちばん上）へ移り、そのフォルダーの表示にする。
    /// フォルダーの表示がフォルダーの階層なら中のカードと作品、ほかの分け方ならフォルダーの中の作品をその分け方で並べる。
    /// </summary>
    private void MoveToFolderScope(string? folder)
    {
        var changed = SetFolderScope(folder);
        _openGroup = GroupBy == GroupBy.Tree ? folder : null;
        ResetShown();
        SelectedItem = null;
        if (changed)
            ApplyFilter(); // 並べ替えが変わったら並べ直す（ApplyFilter がグループも作り直す）
        else
            ApplyGrouping();
    }

    /// <summary>グループの作り直しで使う作品: フォルダーの中で日時などで分けているときは、そのフォルダーの中（下の階層も）の作品だけ。</summary>
    private List<WorkRow> FolderScopedRows(List<WorkRow> rows, bool treeFolders)
    {
        if (_scopeFolder is not { } folder || treeFolders || !IsGalleryPage)
            return rows;
        var media = CurrentMedia;
        return rows.Where(r => IsInTreeFolder(TreePlaceOf(r, media).Folder, folder)).ToList();
    }

    /// <summary>表示を変えた: フォルダーの中ならそのフォルダーに覚える（メディアの表示の並べ替え・グループは変えない）。覚えたら true。</summary>
    private bool RememberFolderView()
    {
        if (_scopeFolder is not { } folder)
            return false;
        _folderViews[folder] = new FolderViewSettings(SortBy, SortDescending, GroupBy);
        // カードとリストの切り替えなどは今までどおりメディア（共通）に覚える。並べ替え・グループはメディアのもののまま
        var baseView = ScopeBaseView;
        var kept = CurrentView with { SortBy = baseView.SortBy, SortDescending = baseView.SortDescending, GroupBy = baseView.GroupBy, GroupDisplay = baseView.GroupDisplay };
        if (_viewMediaId is { } id)
            _mediaViews[id] = kept;
        else
            _commonView = kept with { CardSize = _commonView.CardSize };
        return true;
    }
}
