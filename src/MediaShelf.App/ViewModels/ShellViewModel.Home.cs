using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>ホームの窓口（中身は <see cref="HomeViewModel"/>）と、左の一覧で隠したメディアの判定。</summary>
public sealed partial class ShellViewModel
{
    private HomeViewModel? _home;

    public HomeViewModel Home => _home ??= new(this);

    public bool IsHomePage => SelectedNav?.IsHome == true;

    /// <summary>作品の一覧を 1 回は読んだ（読む前は、作品がないのか、まだ読んでいないのか分からない）。</summary>
    private bool _worksRead;

    /// <summary>ライブラリにまだ何もない（ホームに「フォルダーを追加」を大きく出す）。</summary>
    public bool IsHomeWelcome => IsHomePage && _worksRead && _allWorks.Count == 0;

    /// <summary>「ようこそ」の枠を出す（作品がないか、使い方をまだ選んでいない）。</summary>
    public bool IsHomeIntro => IsHomeWelcome || (IsHomePage && IsChoosingFeatures);

    /// <summary>アプリの起動のときにホームを開く（テストの既定は「すべて」のまま）。</summary>
    public void ShowHome() => SelectedNav = _nav.First(n => n.IsHome);

    private void RefreshHome()
    {
        if (!IsHomePage)
            return;
        OnPropertyChanged(nameof(IsHomeWelcome));
        OnPropertyChanged(nameof(IsHomeIntro));
        Home.Refresh();
    }

    /// <summary>ダウンロードの並びが変わった（ダウンロードの画面から）。</summary>
    public void OnDownloadsChanged() => RefreshHome();

    /// <summary>ホームのカードの数を読む処理（今の作品の一覧などを、画面のスレッドで受け取っておく。戻り値は裏で呼ぶ）。</summary>
    internal Func<HomeNumbers> HomeReader()
    {
        var (works, read) = (_allWorks, _worksRead);
        var inbox = _nav.First(n => n.IsInbox).Filter!;
        return HomeNumbers.Reader(_library, _dataDirectory, Create?.Store, CreatedLibraryFolder, () => read ? works.Count(inbox) : null);
    }

    private bool IsInShownMedia(WorkSummary work) => _matchers.Count == 0 || _matchers.Any(m => !m.Media.Hidden && m.Contains(work));

    /// <summary>ホームのアイコン・カード: その画面へ移る。</summary>
    [RelayCommand]
    private void OpenHomeLink(string? label)
    {
        if (label == NewReleasesLabel)
        {
            ShowNewVolumes();
            return;
        }
        if (label == ShopNewsLabel)
        {
            ShowShopNews();
            return;
        }
        if (label == EventNewsLabel)
        {
            OpenNextEvent();
            return;
        }
        if (label == ShootNewsLabel)
        {
            ShowNavPage(ShootLabel);
            return;
        }
        if (label == SeriesCandidatesLabel)
        {
            _ = ChooseSeriesNamesAsync();
            return;
        }
        if (label == DlsiteCandidatesLabel)
        {
            _ = ChooseDlsiteWorksAsync();
            return;
        }
        if (label == AlbumsLabel)
        {
            _ = GroupAlbumsAsync();
            return;
        }
        if (label == DownloadsLabel)
        {
            OpenDownloads();
            return;
        }
        if (_nav.FirstOrDefault(n => n.Label == label) is { } nav && IsNavReachable(nav))
            SelectedNav = nav;
    }

    /// <summary>ホームの検索欄: 探す窓（Ctrl+L と同じもの）を、今のタブで開く形で出す。</summary>
    [RelayCommand]
    private void OpenHomeSearch() => ShowPalette("", inPlace: true);
}
