using System.Windows.Controls;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>並べ替え・グループの選ぶもの 1 つ。</summary>
/// <param name="Down">選んだとき、降順（新しい・大きいほうから）で始めるか。</param>
public sealed record GalleryChoice(string Id, string Label, bool Down = false);

/// <summary>並べ方: そろったカード・絵の形に合わせる・リスト。</summary>
public enum GalleryLook { Cards, Fit, List }

/// <summary>
/// 作品の一覧ではないものを並べる画面（生成結果・モデル・作者別・コレクション）。
/// 上の段のボタン（並べ替え・グループ・表示・フィルター・更新・詳細）と背景の右クリックは、作品の一覧と同じものを使い、選んだことだけをここへ渡す。
/// 変わったら <see cref="ShellViewModel.RefreshGalleryTools"/> を呼ぶ。
/// </summary>
public interface IGalleryPage
{
    IReadOnlyList<GalleryChoice> Sorts => [];

    string Sort => "";

    /// <summary>降順か（向きを選べない並べ方だけなら null）。</summary>
    bool? Descending => null;

    void SetSort(string id, bool descending) { }

    IReadOnlyList<GalleryChoice> Groups => [];

    string Group => "";

    void SetGroup(string id) { }

    /// <summary>「グループ」のメニューの下に足すもの。</summary>
    void FillGroupMore(ItemsControl menu) { }

    /// <summary>選べる並べ方（空なら、大きさはこの画面のものを使わない）。</summary>
    IReadOnlyList<GalleryLook> Looks => [];

    GalleryLook Look => GalleryLook.Cards;

    CardSize Size => CardSize.Medium;

    void SetLook(GalleryLook look, CardSize size) { }

    /// <summary>日付の列を出せる画面か。</summary>
    bool HasDateRail => false;

    bool HasFilter => false;

    bool IsFiltering => false;

    void FillFilter(ItemsControl menu) { }

    /// <summary>背景の右クリックに足す、この画面だけの操作。</summary>
    void FillMore(ItemsControl menu) { }

    bool CanReload => false;

    void Reload() { }

    bool HasDetails => false;

    bool ShowsDetails => false;

    void ToggleDetails() { }

    bool HasSelection => false;

    void CopySelection() { }

    void DeleteSelection() { }
}
