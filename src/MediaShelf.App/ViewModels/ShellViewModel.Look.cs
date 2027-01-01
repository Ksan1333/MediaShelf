using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>一覧の見た目（カードの大きさ・カードとリスト・グループの選び方・ぼかしと年齢区分の札）。</summary>
public sealed partial class ShellViewModel
{
    private double _availableWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewMode), nameof(ViewModeLabel), nameof(CardTitleFontSize), nameof(CardTitleLineHeight), nameof(CardTitleHeight), nameof(CardSubtitleFontSize), nameof(BackgroundViewMode))]
    public partial CardSize CardSize { get; set; }

    /// <summary>
    /// カード下のファイル名の欄は小さめにする（ユーザー指定 2026-10-29）。全文はツールチップ。
    /// 2026-11-23: ファイル名をそのまま出すようにして 1 行では切れやすくなったので、2 行まで折り返す（短い名前でも 2 行分の高さを取り、カードの高さをそろえる）。
    /// </summary>
    public double CardTitleFontSize => CardSize switch
    {
        CardSize.Small => 11,
        CardSize.Large => 13,
        _ => 12,
    };

    /// <summary>カードの名前の 1 行の高さ。</summary>
    public double CardTitleLineHeight => Math.Round(CardTitleFontSize * 1.4);

    /// <summary>カードの名前の欄の高さ（2 行分）。</summary>
    public double CardTitleHeight => CardTitleLineHeight * 2;

    /// <summary>カードの名前の下の行（件数・容量など）。2026-12-15: 読みにくかったので 1 つ大きくした（前は 10・11）。</summary>
    public double CardSubtitleFontSize => CardSize == CardSize.Small ? 11 : 12;

    /// <summary>右クリックメニューのチェック用: カード表示ならカードの大きさ、リスト表示なら "Details"。</summary>
    public string ViewMode => IsGridView ? CardSize.ToString() : "Details";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupByLabel))]
    public partial GroupBy GroupBy { get; set; }

    /// <summary>設定画面に出す今の表示（日本語）。</summary>
    public string ViewModeLabel => !IsGridView ? "詳細（リスト）" : IsMasonry ? CardSize switch
    {
        CardSize.Large => "段組み（大）",
        CardSize.Small => "段組み（小）",
        _ => "段組み（中）",
    } : CardSize switch
    {
        CardSize.Large => "大アイコン",
        CardSize.Small => "小アイコン",
        _ => "中アイコン",
    };

    public string GroupByLabel => GroupByLabelOf(GroupBy);

    public static string GroupByLabelOf(GroupBy groupBy) => groupBy switch
    {
        GroupBy.Auto => "おまかせ",
        GroupBy.Kind => "種類",
        GroupBy.Folder => "フォルダー",
        GroupBy.TopFolder => "いちばん上のフォルダー",
        GroupBy.Tree => "フォルダーの階層",
        GroupBy.Year => "年ごと",
        GroupBy.Month => "月ごと",
        GroupBy.Day => "日ごと",
        GroupBy.Age => "年齢区分",
        GroupBy.Product => "品番",
        _ => "なし",
    };

    /// <summary>カードの列数。表示幅に合わせて View が設定する。</summary>
    [ObservableProperty]
    public partial int ColumnCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbHeight))]
    public partial double CardWidth { get; private set; }

    /// <summary>サムネイル部分の高さ（4:3）。</summary>
    public double ThumbHeight => Math.Round(CardWidth * 0.75);

    public const double CardGap = 16;

    /// <summary>
    /// タグ別・作者別のカードの幅。2026-11-13 ユーザー指摘「タグ別はなんか画面端まで描画されなくて一部スペースができてることがある」:
    /// 前は作品の一覧（別の画面）の幅で決めた CardWidth を使っていたので、その一覧の幅と違うと右が空いていた。自分の幅で決める。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockThumbHeight))]
    public partial double BlockCardWidth { get; private set; } = 160;

    public double BlockThumbHeight => Math.Round(BlockCardWidth * 0.75);

    private double _blockAvailableWidth;

    /// <summary>タグ別・作者別の一覧の幅から、カードの幅を決める（基準の幅は作品のカードと同じ。余りはカードを広げて横いっぱいにする）。</summary>
    public void SetBlockCardLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        _blockAvailableWidth = availableWidth;
        var target = MinCardWidthFor(CardSize) + 20; // 名前を読めるよう作品のカードより少し広め
        var columns = Math.Max(1, (int)((availableWidth + CardGap) / (target + CardGap)));
        BlockCardWidth = Math.Floor((availableWidth + CardGap) / columns - CardGap);
    }

    /// <summary>
    /// カードの基準の幅（v0.59.0）。この幅で並ぶだけ列を作り、余りはカードを少し広げて横いっぱいにする。
    /// v0.58.0 までは列数を 大 4・中 7・小 11 に決めていたため、最大化するとカードが大きくなりすぎた（2026-11-04 ユーザー指摘「たくさん並べてほしい」）。
    /// 幅 1000 前後（1280 の窓）では今までと同じくらいの列数になる。
    /// </summary>
    public static double MinCardWidthFor(CardSize size) => size switch
    {
        CardSize.Small => 80,
        CardSize.Large => 180,
        _ => 120,
    };

    /// <summary>表示幅から列数とカード幅を決める（基準の幅で並ぶだけの列。窓を広げると列が増える）。</summary>
    public void SetCardLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        _availableWidth = availableWidth;
        var (target, gap) = IsMasonry ? (MasonryColumnWidthFor(CardSize), MasonryGap) : (MinCardWidthFor(CardSize), CardGap);
        var columns = Math.Max(1, (int)((availableWidth + gap) / (target + gap)));
        CardWidth = Math.Floor((availableWidth + gap) / columns - gap);
        ColumnCount = columns;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView), nameof(ViewMode), nameof(ViewModeLabel), nameof(BackgroundViewMode), nameof(IsPlainGrid), nameof(IsMasonryShown))]
    public partial bool IsGridView { get; set; }

    partial void OnIsGridViewChanged(bool value)
    {
        RaisePostView();
        BuildListItems();
        RememberView();
        SaveSettings();
    }

    partial void OnCardSizeChanged(CardSize value)
    {
        SetCardLayout(_availableWidth);
        SetBlockCardLayout(_blockAvailableWidth);
        RaiseWall();
        RaiseAll([nameof(BackgroundViewMode), nameof(LookViewText), nameof(ShelfTileWidth), nameof(ShelfTileHeight), nameof(ShelfRowHeight), nameof(CollectionCardWidth), nameof(CollectionPictureHeight)]);
        RememberView();
        SaveSettings();
    }

    partial void OnGroupByChanged(GroupBy value)
    {
        if (!_applyingView)
            _tagJumpKey = null; // v0.69.1: グループを選び直したら、その通りに分ける
        _toggledGroups.Clear();
        var leftMedia = LeaveGroupsForViewChange();
        if (!_applyingView && _scopeFolder is { } scope)
        {
            // 2026-11-27: フォルダーの中で選び直したら、そのフォルダーにいたまま（フォルダーの階層ならそのフォルダーの中、ほかの分け方ならそのフォルダーの中の作品）
            _openGroup = value == GroupBy.Tree ? scope : null;
            leftMedia = false;
        }
        if (_applyingView)
            return; // 項目の切り替え中（このあと一覧を作り直す）
        ResetShown();
        if (leftMedia || UsesMediaCards)
            ApplyFilter(); // v0.69.0: メディアのカードから出た・入れるようになった
        else
            ApplyGrouping();
        RememberView();
        SaveSettings();
    }

    // ---- ぼかし（§5.9） ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurLabel))]
    public partial bool BlurEnabled { get; set; }

    /// <summary>この区分以上をぼかす（R15 なら R15 と R18）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurLabel))]
    public partial AgeRating BlurFrom { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurRadius), nameof(BlurLabel))]
    public partial BlurStrength BlurStrength { get; set; }

    /// <summary>マウスを乗せている間だけ、ぼかしを外す。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurLabel))]
    public partial bool RevealOnHover { get; set; }

    partial void OnBlurEnabledChanged(bool value) => OnBlurChanged();
    partial void OnBlurFromChanged(AgeRating value) => OnBlurChanged();
    partial void OnBlurStrengthChanged(BlurStrength value) => OnBlurChanged();
    partial void OnRevealOnHoverChanged(bool value) => SaveSettings();

    /// <summary>
    /// カードの右上に年齢区分の札（一般・R15・R18。区分ごとの色）を出す（2026-11-22 ユーザー希望「ギャラリーで年齢区分でグループ化できるというか
    /// 年齢区分をラベルで出してほしいような気がする」。既定は出す）。未分類には出さない。出さないにしても、ぼかしたカードには前と同じく出す。
    /// </summary>
    [ObservableProperty]
    public partial bool ShowAgeBadges { get; set; } = true;

    partial void OnShowAgeBadgesChanged(bool value) => SaveSettings();

    /// <summary>作品の★（と、スマホの色ラベル）を使うか（2026-12-19 ユーザー決定: 使っていないので、ふだんは出さない）。生成した画像の★は、いつも出す。</summary>
    [ObservableProperty]
    public partial bool ShowRatings { get; set; }

    partial void OnShowRatingsChanged(bool value)
    {
        SaveSettings();
        RefreshViewedRating();
    }

    /// <summary>漫画のしおりを使うか（同じ決定）。付けたしおりは残す。</summary>
    [ObservableProperty]
    public partial bool ShowBookmarks { get; set; }

    partial void OnShowBookmarksChanged(bool value) => SaveSettings();

    private void OnBlurChanged()
    {
        foreach (var row in _rowCache.Values.Concat(_diskRows.Values).Concat(_folderCovers.Values.SelectMany(c => c.Covers)))
            ApplyBlur(row);
        RefreshShopNews();
        SaveSettings();
    }

    /// <summary>未分類はぼかさない（ユーザー決定 2026-10-29）。</summary>
    private bool ShouldBlur(WorkSummary work) =>
        BlurEnabled && work.EffectiveAgeRating != AgeRating.Unrated && work.EffectiveAgeRating >= BlurFrom;

    public double BlurRadius => BlurStrength switch
    {
        BlurStrength.Weak => 8,
        BlurStrength.Strong => 36,
        _ => 18,
    };

    public string BlurLabel => !BlurEnabled ? "今の設定: ぼかさない"
        : $"今の設定: {AgeLabels.For(BlurFrom)}{(BlurFrom == AgeRating.R18 ? "" : " 以上")}をぼかす ／ 強さ: "
          + BlurStrength switch { BlurStrength.Weak => "弱", BlurStrength.Strong => "強", _ => "中" }
          + (RevealOnHover ? " ／ マウスを乗せると見える" : " ／ マウスを乗せても外さない");

    [RelayCommand]
    private void SetBlurFrom(AgeRating rating) => BlurFrom = rating;

    [RelayCommand]
    private void SetBlurStrength(BlurStrength strength) => BlurStrength = strength;

    public bool IsListView => !IsGridView;

    partial void OnColumnCountChanged(int value) => BuildRows();

    /// <summary>
    /// v0.78.0（2026-11-06 ユーザー指摘）: カードの左上の種類の札は、一覧に種類が 2 つ以上あるときだけ出す
    /// （「動画」の一覧の全部のカードに「動画」と出ていた）。
    /// </summary>
    [ObservableProperty]
    public partial bool ShowKindBadges { get; private set; } = true;

    [RelayCommand]
    private void ShowGrid()
    {
        if (SetPageLook(GalleryLook.Cards))
            return;
        IsMasonry = false;
        IsGridView = true;
    }

    [RelayCommand]
    private void ShowList()
    {
        if (!SetPageLook(GalleryLook.List))
            IsGridView = false;
    }

    /// <summary>右クリックメニューの「表示」。カードの大きさを選ぶとカード表示に戻す（段組みのときは段組みのまま、列の幅を変える）。</summary>
    [RelayCommand]
    private void SetCardSize(CardSize size)
    {
        if (SetPageLook(GalleryPage is { Look: GalleryLook.Fit } ? GalleryLook.Fit : GalleryLook.Cards, size))
            return;
        CardSize = size;
        if (IsGalleryPage)
            IsGridView = true; // カードだけの画面（タグ別など）では、一覧の見せ方を変えない
    }

    [RelayCommand]
    // 2026-11-22: メニューに出すのは なし・フォルダーの階層・日時・年齢区分だけ。なくした分け方は設定を読むときにフォルダーの階層にする（ViewSettingsStore.Supported）
    private void SetGroupBy(GroupBy groupBy) => GroupBy = groupBy == GroupBy.Root ? GroupBy.Tree : groupBy;
}
