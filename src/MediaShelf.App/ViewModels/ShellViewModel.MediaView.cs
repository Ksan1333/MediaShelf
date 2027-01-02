using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// メディアごとの表示
// - v0.64.0: メディアの編集画面の「表示」タブで「共通」か「このメディアだけ」を選んでいた
// - v0.65.0（2026-11-04 ユーザー決定）: 選ぶのをやめ、メディアを開いて右クリックで表示を変えたら、そのメディアにだけ自動で覚える。
//   まだ変えていないメディアは共通の表示で開く。メディア以外の項目（すべて・フォルダー・設定など）は共通の表示を使う
// - v0.77.0（2026-11-06 ユーザー希望「表示サイズはすべてのギャラリーで共通にしてほしい」）: カードの大きさだけは、どこで変えてもすべての一覧で共通
// - 2026-11-11 ユーザー希望「サイズは各画面で別々にしてほしい」: カードの大きさは画面（メディア・メディア別・作者別・タグ別・フォルダーなど）ごとに覚える。
//   まだ変えていない画面は、前に共通で選んでいた大きさで開く
public sealed partial class ShellViewModel
{
    /// <summary>共通の表示。</summary>
    private MediaViewSettings _commonView = new();

    /// <summary>画面ごとのカードの大きさ（<see cref="SizeKey"/> → 大きさ）。</summary>
    private readonly Dictionary<string, CardSize> _cardSizes = new(StringComparer.Ordinal);

    /// <summary>カードの大きさを覚える画面の名前。メディアは Id、作者の画面はまとめて 1 つ、そのほかは左の一覧の名前。</summary>
    private static string SizeKey(NavItem? item) => item switch
    {
        null => "",
        { Media: { } media } => "media:" + media.Id,
        { Host: AuthorsLabel } => AuthorPageView, // 2026-12-16 まで「作者の画面」（メディアのカードの大きさ）
        { Host: TagsLabel } => "タグの画面",
        { Host: CollectionsLabel } => CollectionPageView,
        { IsTags: true } => "タグ別", // 2026-12-16 までの名前（前に選んだ大きさのまま）
        _ => item.Label,
    };

    /// <summary>メディアだけの表示（メディアの Id → 表示）。</summary>
    private readonly Dictionary<string, MediaViewSettings> _mediaViews = [];

    /// <summary>
    /// メディアのまとめ方を 1 回だけそろえる（設定ファイルの版が 3 より前のとき）。ゲーム以外のメディアは「いちばん上のフォルダー」
    /// （対象フォルダーのすぐ下の「作者^名前」などのフォルダー）、画像は「フォルダー」（いちばん下のフォルダー）で、フォルダーにまとめる。
    /// 並べ替え・大きさなどほかの表示は変えない。そろえたら true。
    /// </summary>
    private bool ApplyFolderGroupingDefaults()
    {
        var changed = false;
        foreach (var media in _media)
        {
            if (media.BuiltinKey == MediaShelf.Core.Model.BuiltinMedia.Game || media.OpenAs == MediaShelf.Core.Model.MediaKind.Game)
                continue;
            var current = _mediaViews.GetValueOrDefault(media.Id) ?? _commonView;
            _mediaViews[media.Id] = current with
            {
                GroupBy = media.BuiltinKey == MediaShelf.Core.Model.BuiltinMedia.Image ? GroupBy.Folder : GroupBy.TopFolder,
                GroupDisplay = GroupDisplay.Folders,
            };
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// メディアのまとめ方を 1 回だけ「フォルダーの階層」にそろえる（設定ファイルの版が 4 より前のとき。2026-11-22 ユーザー希望
    /// 「全てのメディア別をフォルダで分け入れるようにしてください。（エクスプローラーみたいな感じ」）。ゲーム・画像も含めたすべてのメディアで、
    /// 覚えていた表示のまとめ方だけを変える（並べ替え・大きさなどほかの表示は変えない。まだ表示を変えていないメディアは、既定がフォルダーの階層）。
    /// 右クリックの「グループで表示」で前のまとめ方に戻すと、そのメディアに覚える。そろえたら true。
    /// </summary>
    private bool ApplyFolderTreeDefaults()
    {
        var changed = false;
        foreach (var id in _mediaViews.Keys.ToList())
        {
            _mediaViews[id] = _mediaViews[id] with { GroupBy = GroupBy.Tree, GroupDisplay = GroupDisplay.Folders };
            changed = true;
        }
        return changed || _media.Count > 0;
    }

    /// <summary>音声の表示を 1 回だけ、フォルダーに分けない形にそろえる（設定ファイルの版が 5 より前のとき。日時などで分けていれば、そのまま）。変えたら true。</summary>
    private bool ApplyFlatAudioDefaults()
    {
        if (_media.FirstOrDefault(m => m.BuiltinKey == MediaShelf.Core.Model.BuiltinMedia.Audio) is not { } audio
            || _mediaViews.GetValueOrDefault(audio.Id) is not { GroupBy: GroupBy.Tree or GroupBy.TopFolder or GroupBy.Folder or GroupBy.Auto } view)
            return false;
        _mediaViews[audio.Id] = view with { GroupBy = GroupBy.None };
        return true;
    }

    /// <summary>今の表示を覚えるメディア（メディア以外の項目なら null で、共通の表示を変える）。</summary>
    private string? _viewMediaId;

    /// <summary>項目を切り替えて表示を入れ替えている間（覚え直さない・一覧を作り直さない）。</summary>
    private bool _applyingView;

    /// <summary>今開いている一覧がメディアで、表示をそのメディアに覚えるか。</summary>
    public bool UsesMediaView => _viewMediaId is not null;

    /// <summary>右クリックの先頭に出す一文。</summary>
    public string MediaViewNote => ViewNav?.Media is { } media ? $"表示は「{media.Name}」だけに覚えます" : IsAuthorView ? "表示は作者のページだけに覚えます（どの作者も同じ）" : "並べ替え・グループは、ほかの一覧と共通です";

    private MediaViewSettings CurrentView => new(CardSize, IsGridView, SortBy, SortDescending, GroupBy, GroupDisplay, IsMasonry);

    private void LoadMediaViews(ViewSettings view)
    {
        _commonView = view.CommonView;
        _mediaViews.Clear();
        foreach (var (id, mediaView) in view.MediaViews ?? [])
            _mediaViews[id] = mediaView;
        _cardSizes.Clear();
        foreach (var (key, size) in view.CardSizes ?? [])
            _cardSizes[key] = size;
        LoadFolderViews(view);
    }

    /// <summary>
    /// メディアの表示（覚えた表示、まだなければ共通の表示をフォルダーの階層にしたもの）。メディアでなければ共通の表示。
    /// 2026-11-22 ユーザー希望「全てのメディア別をフォルダで分け入れるようにしてください。（エクスプローラーみたいな感じ」: まだ表示を変えていないメディアは、
    /// フォルダーの階層（対象フォルダーの中のフォルダーのカードに入っていく）で開く。
    /// </summary>
    private MediaViewSettings ViewOfMedia(MediaShelf.Core.Model.MediaDefinition? media) =>
        media is not null && _mediaViews.TryGetValue(media.Id, out var own) ? own
            : DefaultViewOf(media);

    /// <summary>まだ表示を変えていないときの形（「既定に戻す」の先でもある）。</summary>
    private MediaViewSettings DefaultViewOf(MediaShelf.Core.Model.MediaDefinition? media) =>
        media is null ? _commonView
            // v1.15.0（2026-11-11 ユーザー希望「まず作者でフォルダが分かれてるからそれをフォルダとして表示して、開いたら作品ごとに表示」）:
            // ファンサイトは、まだ表示を変えていなければ作者のフォルダーのカードで開き、入ると投稿の行（同日「並び順は日付順」）
            : media.BuiltinKey == MediaShelf.Core.Model.BuiltinMedia.Fan ? _commonView with { GroupBy = GroupBy.Tree, GroupDisplay = GroupDisplay.Folders, SortBy = SortBy.Date, SortDescending = false }
            // 2027-01-02 ユーザー希望「作者別のフォルダにわけず、全て同じように出したい」: 音声は、どのフォルダーの作品も同じように並べる
            : _commonView with { GroupBy = media.BuiltinKey == MediaShelf.Core.Model.BuiltinMedia.Audio ? GroupBy.None : GroupBy.Tree, GroupDisplay = GroupDisplay.Folders };

    /// <summary>
    /// 設定のメディアの画面で選んだ「一覧での分け方」を、そのメディアの表示に覚える（2026-11-12）。
    /// 今そのメディアを見ていれば、すぐ並べ直す。
    /// </summary>
    private void SetMediaListView(string mediaId, GroupBy? groupBy, GroupDisplay? display)
    {
        if ((groupBy is null && display is null) || _media.FirstOrDefault(m => m.Id == mediaId) is not { } media)
            return;
        var current = ViewOfMedia(media);
        var next = current with { GroupBy = groupBy ?? current.GroupBy, GroupDisplay = display ?? current.GroupDisplay };
        if (next == current && _mediaViews.ContainsKey(mediaId))
            return;
        _mediaViews[mediaId] = next;
        SaveSettings();
        RefreshMediaRows(); // 設定の行の「一覧: …」
        if (_viewMediaId == mediaId)
        {
            ApplyOpenMediaView();
            ResetShown();
            ApplyFilter();
        }
    }

    /// <summary>作者のページの表示（まだ変えていなければ、新しい順に、絵の形のまま並べる）。</summary>
    private MediaViewSettings ViewOfAuthorPage => _mediaViews.TryGetValue(AuthorPageView, out var own) ? own : DefaultViewOfAuthorPage;

    private MediaViewSettings DefaultViewOfAuthorPage =>
        _commonView with { IsGridView = true, Masonry = true, SortBy = SortBy.Date, SortDescending = true, GroupBy = GroupBy.None };

    /// <summary>コレクションの中身の表示（まだ変えていなければ、手で並べた順）。</summary>
    private MediaViewSettings DefaultViewOfCollection => _commonView with { IsGridView = true, Masonry = false, SortBy = SortBy.Manual, SortDescending = false, GroupBy = GroupBy.None };

    private MediaViewSettings DefaultViewOf(string viewId) =>
        viewId == AuthorPageView ? DefaultViewOfAuthorPage : viewId == CollectionPageView ? DefaultViewOfCollection : DefaultViewOf(_media.FirstOrDefault(m => m.Id == viewId));

    /// <summary>項目に合う表示にする（メディア・作者のページなら覚えた表示、まだなければ共通の表示）。一覧は呼び出し側が作り直す。</summary>
    private void ApplyViewFor(NavItem? item)
    {
        var isAuthorPage = item is { Host: AuthorsLabel };
        var isCollection = item is { Host: CollectionsLabel };
        var id = isAuthorPage ? AuthorPageView : isCollection ? CollectionPageView : item?.Media?.Id;
        var target = isAuthorPage ? ViewOfAuthorPage : isCollection ? _mediaViews.GetValueOrDefault(CollectionPageView) ?? DefaultViewOfCollection
            : ViewOfMedia(item?.Media);
        _viewMediaId = id;
        _scopeFolder = null; // 2026-11-27: 項目を移ったら、フォルダーだけの表示から出る
        _applyingView = true;
        try
        {
            CardSize = _cardSizes.TryGetValue(SizeKey(item), out var size) ? size : isAuthorPage ? CardSize.Medium : _commonView.CardSize; // 大きさは画面ごと
            IsGridView = target.IsGridView;
            IsMasonry = target.Masonry;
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
        OnPropertyChanged(nameof(MediaViewNote));
        RaiseViewScope();
    }

    /// <summary>右クリックなどで変えた表示を、今のメディア（メディアでなければ共通の表示）に覚える。項目の切り替え中は覚えない。</summary>
    private void RememberView()
    {
        if (_applyingView)
            return;
        _cardSizes[SizeKey(ViewNav)] = CardSize; // 大きさは画面ごと（共通の表示の大きさは、まだ変えていない画面の既定として残す）
        if (!RememberFolderView()) // 2026-11-27: フォルダーの中で変えた並べ替え・グループは、そのフォルダーだけに覚える
        {
            if (_viewMediaId is { } id)
                _mediaViews[id] = CurrentView;
            else
                _commonView = CurrentView with { CardSize = _commonView.CardSize };
        }
        RaiseViewScope();
    }
}
