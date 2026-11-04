using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// メディアごとの表示（v0.64.0。2026-11-04 ユーザー決定: メディアの編集画面の「表示」タブで決める）
// - 決めたメディアを開くと、そのメディアの大きさ・一覧/カード・並べ替え・グループ・グループの見せ方にする
// - 決めていないメディアと、メディア以外の項目（すべて・フォルダー・設定など）は共通の表示を使う
// - 右クリックで表示を変えると、今開いている項目が使っている表示（そのメディアの表示か、共通の表示）を変える
public sealed partial class ShellViewModel
{
    /// <summary>共通の表示。</summary>
    private MediaViewSettings _commonView = new();

    /// <summary>メディアだけの表示（メディアの Id → 表示）。</summary>
    private readonly Dictionary<string, MediaViewSettings> _mediaViews = [];

    /// <summary>今の表示を持っているメディア（共通の表示なら null）。</summary>
    private string? _viewMediaId;

    /// <summary>項目を切り替えて表示を入れ替えている間（覚え直さない・一覧を作り直さない）。</summary>
    private bool _applyingView;

    /// <summary>今開いている一覧が、メディアだけの表示を使っているか。</summary>
    public bool UsesMediaView => _viewMediaId is not null;

    /// <summary>このメディアだけの表示（決めていなければ null）。</summary>
    public MediaViewSettings? MediaViewOf(string mediaId) => _mediaViews.GetValueOrDefault(mediaId);

    private MediaViewSettings CurrentView => new(CardSize, IsGridView, SortBy, SortDescending, GroupBy, GroupDisplay);

    private void LoadMediaViews(ViewSettings view)
    {
        _commonView = view.CommonView;
        _mediaViews.Clear();
        foreach (var (id, mediaView) in view.MediaViews ?? [])
            _mediaViews[id] = mediaView;
    }

    /// <summary>項目に合う表示にする（そのメディアだけの表示があればそれ、なければ共通の表示）。一覧は呼び出し側が作り直す。</summary>
    private void ApplyViewFor(NavItem? item)
    {
        var id = item?.Media?.Id is { } mediaId && _mediaViews.ContainsKey(mediaId) ? mediaId : null;
        var target = id is null ? _commonView : _mediaViews[id];
        _viewMediaId = id;
        _applyingView = true;
        try
        {
            CardSize = target.CardSize;
            IsGridView = target.IsGridView;
            SortBy = target.SortBy;
            SortDescending = target.SortDescending;
            GroupBy = target.GroupBy;
            GroupDisplay = target.GroupDisplay;
        }
        finally
        {
            _applyingView = false;
        }
        OnPropertyChanged(nameof(UsesMediaView));
    }

    /// <summary>右クリックなどで変えた表示を、今の項目が使っている表示に覚える。項目の切り替え中は覚えない。</summary>
    private void RememberView()
    {
        if (_applyingView)
            return;
        if (_viewMediaId is { } id)
            _mediaViews[id] = CurrentView;
        else
            _commonView = CurrentView;
    }

    /// <summary>メディアだけの表示を決める（own が null なら共通の表示に戻す）。開いているメディアならすぐ表示を入れ替える。</summary>
    public void SetMediaView(string mediaId, MediaViewSettings? own)
    {
        if (own is null)
            _mediaViews.Remove(mediaId);
        else
            _mediaViews[mediaId] = own;
        if (SelectedNav?.Media?.Id == mediaId)
        {
            ApplyViewFor(SelectedNav);
            _toggledGroups.Clear();
            _openGroup = null;
            ResetShown();
            ApplyFilter();
        }
        RefreshMediaRows();
        SaveSettings();
    }

    /// <summary>設定のメディアの行に出す表示（共通なら「共通」）。</summary>
    internal string DescribeMediaView(string mediaId) =>
        MediaViewOf(mediaId) is { } own ? "このメディアだけ（" + DescribeView(own) + "）" : "共通";

    /// <summary>表示を短く書く（例: 大アイコン・名前（昇順）・グループ: おまかせ）。</summary>
    public static string DescribeView(MediaViewSettings view)
    {
        var layout = !view.IsGridView ? "詳細（リスト）" : view.CardSize switch
        {
            CardSize.Large => "大アイコン",
            CardSize.Small => "小アイコン",
            _ => "中アイコン",
        };
        var sort = SortLabelOf(view.SortBy) + (view.SortDescending ? "（降順）" : "（昇順）");
        var group = view.GroupBy == GroupBy.None ? "グループなし" : "グループ: " + GroupByLabelOf(view.GroupBy) + view.GroupDisplay switch
        {
            GroupDisplay.Collapsed => "・畳む",
            GroupDisplay.Folders => "・フォルダーにまとめる",
            _ => "",
        };
        return $"{layout}・{sort}・{group}";
    }
}
