using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// メディアの定義（v0.54.0。docs/design/media-definitions.md §9 の段階 1）。左の一覧の「ライブラリ」を、固定の
/// 「動画・アニメ・マンガ・音声・ゲーム・画像」から、DB のメディアの定義の並びで作る（D1: アニメは無い、D2: マンガはドキュメント、
/// D3: 写真は画像）。設定の「メディア」で名前・アイコン・並び順・左の一覧に出すかを変える。
/// 段階 1 では、作品は開き方（MediaKind）で振り分ける（対象フォルダー・拡張子・まとめ方は v0.55.0）。
/// </summary>
public partial class ShellViewModel
{
    private IReadOnlyList<MediaDefinition> _media = [];

    /// <summary>v0.48.0 の「標準の項目」（設定の LibraryItems）の名前と、基本メディアの対応。</summary>
    private static readonly (string Label, string Key)[] LegacyLibraryItems =
    [
        ("動画", BuiltinMedia.Video), ("マンガ", BuiltinMedia.Document), ("音声", BuiltinMedia.Audio),
        ("ゲーム", BuiltinMedia.Game), ("画像", BuiltinMedia.Image),
    ];

    /// <summary>設定の「メディア」の行（左の一覧と同じ並び）。</summary>
    public IReadOnlyList<MediaRow> MediaRows { get; private set; } = [];

    /// <summary>選べるアイコン（D20 の 16 個）。</summary>
    public static IReadOnlyList<MediaIcons.Icon> MediaIconChoices => MediaIcons.All;

    /// <summary>
    /// DB から読み、v0.48.0 の設定（LibraryItems）があれば「左の一覧に出す」に読み替える（一度だけ）。読み替えたら true（設定を保存し直す）。
    /// </summary>
    private bool LoadMedia(ViewSettings view)
    {
        var migrated = false;
        if (_library is null) // 画面の部品だけを試すテスト
        {
            ApplyMedia();
            return false;
        }
        try
        {
            var media = _library.GetMediaDefinitions();
            if (view.LibraryItems is { } shown)
            {
                foreach (var (label, key) in LegacyLibraryItems)
                {
                    if (media.FirstOrDefault(m => m.BuiltinKey == key) is { } definition && definition.Hidden == shown.Contains(label))
                        _library.UpdateMediaDefinition(definition.Id, definition.Name, definition.Icon, !shown.Contains(label));
                }
                media = _library.GetMediaDefinitions();
                migrated = true;
            }
            _media = media;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            _media = []; // 読めなければ「すべて」だけ（次の操作で読み直す）
        }
        ApplyMedia();
        return migrated;
    }

    /// <summary>左の一覧のメディアの項目を作り直す。開いていた項目は同じメディアを選び直す（隠したら「すべて」）。</summary>
    private void ApplyMedia()
    {
        var selected = SelectedNav;
        foreach (var old in _nav.Where(n => n.IsMedia).ToList())
            _nav.Remove(old);
        var at = _nav.ToList().FindIndex(n => n.Label == "すべて") + 1;
        foreach (var media in _media)
        {
            var kind = media.OpenAs;
            _nav.Insert(at++, new NavItem("ライブラリ", media.Name, media.Glyph, w => w.Kind == kind, Media: media));
        }
        MediaRows = _media.Select((m, i) => new MediaRow(m, i > 0, i < _media.Count - 1, SetMediaShown)).ToList();
        OnPropertyChanged(nameof(MediaRows));
        ApplySidebarItems();
        NavView?.Refresh();
        if (selected is { IsMedia: true })
        {
            var again = _nav.FirstOrDefault(n => n.Media?.Id == selected.Media!.Id);
            SelectedNav = again is not null && IsNavShown(again) ? again : _nav.First(n => n.Label == "すべて");
        }
    }

    /// <summary>設定で足した項目を入れる場所（メディアのあと）。</summary>
    private int MediaInsertIndex()
    {
        var last = _nav.ToList().FindLastIndex(n => n.IsMedia);
        return last >= 0 ? last + 1 : _nav.ToList().FindIndex(n => n.Label == "すべて") + 1;
    }

    private bool IsNavShown(NavItem item) => item.Media is not { Hidden: true };

    private void ReloadMedia()
    {
        _media = _library.GetMediaDefinitions();
        ApplyMedia();
    }

    /// <summary>左の一覧に出す・隠す（D18。作品・設定には触れない）。</summary>
    public void SetMediaShown(string id, bool shown)
    {
        if (_media.FirstOrDefault(m => m.Id == id) is not { } media || media.Hidden != shown)
            return;
        _library.UpdateMediaDefinition(media.Id, media.Name, media.Icon, !shown);
        ReloadMedia();
        StatusText = shown ? $"左の一覧に「{media.Name}」を出しました" : $"左の一覧の「{media.Name}」を隠しました（作品・ファイルには触れません）";
    }

    /// <summary>名前を確かめる（空・ほかのメディアや左の一覧の項目と同じは不可）。問題なければ null。</summary>
    public string? ValidateMediaName(string name, string? editingId)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return "名前を入力してください";
        if (_media.Any(m => m.Id != editingId && string.Equals(m.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            || _nav.Any(n => !n.IsMedia && string.Equals(n.Label, trimmed, StringComparison.OrdinalIgnoreCase)))
            return $"「{trimmed}」は左の一覧にもうあります。別の名前にしてください";
        return null;
    }

    /// <summary>設定の行の「変える…」: 名前とアイコン（基本メディアは「既定に戻す」も）。</summary>
    [RelayCommand]
    private void EditMedia(MediaRow? row)
    {
        if (row is null || _media.FirstOrDefault(m => m.Id == row.Media.Id) is not { } media)
            return;
        var defaults = BuiltinMedia.Of(media.BuiltinKey) is { } d ? new MediaEditRequest(d.Name, d.Icon) : null;
        var request = _dialogs.EditMedia($"「{media.Name}」を変える", new MediaEditRequest(media.Name, media.Icon), defaults,
            r => ValidateMediaEdit(r, media.Id));
        if (request is null || ValidateMediaEdit(request, media.Id) is not null)
            return;
        RenameMedia(media.Id, request.Name, request.Icon);
    }

    private string? ValidateMediaEdit(MediaEditRequest request, string id) =>
        ValidateMediaName(request.Name, id) ?? (MediaIcons.IsKnown(request.Icon) ? null : "アイコンを選んでください");

    /// <summary>名前とアイコンを変える（作品・設定・並び順はそのまま）。</summary>
    public void RenameMedia(string id, string name, string icon)
    {
        if (_media.FirstOrDefault(m => m.Id == id) is not { } media || ValidateMediaName(name, id) is not null || !MediaIcons.IsKnown(icon))
            return;
        _library.UpdateMediaDefinition(id, name.Trim(), icon, media.Hidden);
        ReloadMedia();
        StatusText = media.Name == name.Trim() ? $"「{media.Name}」のアイコンを変えました" : $"「{media.Name}」を「{name.Trim()}」に変えました";
    }

    [RelayCommand]
    private void MoveMediaUp(MediaRow? row) => MoveMedia(row, -1);

    [RelayCommand]
    private void MoveMediaDown(MediaRow? row) => MoveMedia(row, 1);

    private void MoveMedia(MediaRow? row, int step)
    {
        var ids = _media.Select(m => m.Id).ToList();
        var index = row is null ? -1 : ids.IndexOf(row.Media.Id);
        if (index < 0 || index + step < 0 || index + step >= ids.Count)
            return;
        (ids[index], ids[index + step]) = (ids[index + step], ids[index]);
        _library.SetMediaOrder(ids);
        ReloadMedia();
    }
}

/// <summary>設定の「メディア」の 1 行（左の一覧に出すかのチェックつき）。</summary>
public sealed partial class MediaRow : ObservableObject
{
    private readonly Action<string, bool> _changed;

    public MediaRow(MediaDefinition media, bool canMoveUp, bool canMoveDown, Action<string, bool> changed)
    {
        Media = media;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
        _isShown = !media.Hidden;
        _changed = changed;
    }

    public MediaDefinition Media { get; }

    public string Name => Media.Name;

    public string Glyph => Media.Glyph;

    public bool CanMoveUp { get; }

    public bool CanMoveDown { get; }

    /// <summary>「基本」（アプリが用意したメディア。消せない）か「自分」（v0.55.0 から足せる）。</summary>
    public string Origin => Media.IsBuiltin ? "基本" : "自分";

    /// <summary>開き方（設計 §3）。</summary>
    public string OpenAsText => Media.OpenAs switch
    {
        MediaKind.Video => "動画プレイヤー",
        MediaKind.Manga => "読む（ドキュメント）",
        MediaKind.Audio => "音声プレイヤー",
        MediaKind.Game => "起動（ゲーム）",
        MediaKind.Image => "画像ビューア",
        _ => "既定のアプリ",
    };

    private bool _isShown;

    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (SetProperty(ref _isShown, value))
                _changed(Media.Id, value);
        }
    }
}
