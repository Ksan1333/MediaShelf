using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>ふつうのパンくずの区切り（Target があれば押すとその画面へ。最後は今いる画面）。</summary>
public sealed record PageCrumb(string Label, NavItem? Target, bool IsCurrent);

// ---- すべての画面で同じ形（2026-11-27 ユーザー希望「全ての画面で検索バーのレイアウトを一致させて」「後全ての画面でパンくずリストを出して」
//      「ダウンロードやバックアップ重複もギャラリーと同じような表示にしてトップバー、検索バー、パンくずリストを出すようにして。全ての画面のレイアウトを統一させたい」）----
// 上から 題名の行（右上のボタン）・検索バー・（画面の帯）・パンくず の順で、どの画面でも同じ位置に出す。
// その画面で使えないボタン・検索は淡色（押せない）。パンくずは画面ごとの帯（フォルダーのアドレスバー・タグ別・設定など）がなければ、画面の名前のパンくず。
public sealed partial class ShellViewModel
{
    /// <summary>検索バーを、その画面で使えない形（淡色）で出す（一覧・タグ別・作者別のほか）。</summary>
    public bool ShowPlaceholderSearch => !ShowGalleryFilterBar && !IsTagsPage && !IsAuthorCardsPage;

    /// <summary>画面の名前のパンくずを出す（ほかのパンくず・アドレスバーがない画面）。</summary>
    public bool ShowPlainCrumb => !(IsTagsPage || IsAuthorCardsPage || IsBackupPage || IsDuplicatesPage || IsSettingsPage || IsFolderMode || ShowGroupBar);

    /// <summary>画面の名前のパンくず（メディアは「メディア別 › 動画」、新着の整理の中の画面は「新着の整理 › 要確認」）。</summary>
    public IReadOnlyList<PageCrumb> PlainCrumbs
    {
        get
        {
            if (SelectedNav is not { } nav)
                return [];
            NavItem? parent = nav.IsMedia ? _nav.FirstOrDefault(n => n is { Label: MediaHubLabel, IsMedia: false, IsFolderBrowser: false })
                : nav.Host is { } host ? _nav.FirstOrDefault(n => n.Label == host && n.Host is null) : null;
            return parent is null || ReferenceEquals(parent, nav)
                ? [new PageCrumb(nav.Label, null, true)]
                : [new PageCrumb(parent.Label, parent, false), new PageCrumb(nav.Label, null, true)];
        }
    }

    /// <summary>パンくずの区切りを押した: その画面へ。</summary>
    [RelayCommand]
    private void GoToPageCrumb(PageCrumb? crumb)
    {
        if (crumb?.Target is { } target)
            SelectedNav = target;
    }

    private void RaisePageLayout()
    {
        OnPropertyChanged(nameof(ShowPlaceholderSearch));
        OnPropertyChanged(nameof(ShowPlainCrumb));
        OnPropertyChanged(nameof(PlainCrumbs));
    }
}
