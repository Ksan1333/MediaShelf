using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>ガイドの章の一覧の 1 行。</summary>
public sealed record GuideChapterRow(int Index, GuideChapter Chapter)
{
    public string Number => (Index + 1).ToString();

    public string Title => Chapter.Title;

    public string Summary => Chapter.Summary;

    /// <summary>部（v0.57.1。章の一覧の見出し）。</summary>
    public string Section => Chapter.Section;

    public bool HasSection => Section.Length > 0;
}

// ガイド（§5.14。v0.42.0。2026-10-30 ユーザー決定: ガイド画面・はじめての案内、サンプルで試せる、文面は下書きを後で直す。初期設定の手伝いは v0.74.0 でなくした）。
// 文面は GuideDocument（guide.ja.md）。章を「次へ」で順に読み、最後はホームへ戻る（はじめての案内も同じ画面で行う）。
public sealed partial class ShellViewModel
{

    private bool _guideSeen;

    private IReadOnlyList<GuideChapterRow>? _guideChapters;

    /// <summary>「サンプルで試す」で開いたアプリか（一時領域の架空ライブラリ）。</summary>
    [ObservableProperty]
    public partial bool IsSample { get; set; }

    [ObservableProperty]
    public partial GuideChapterRow? SelectedGuideChapter { get; set; }

    /// <summary>サンプルを開く（テストでは差し替える）。開けなければ理由。</summary>
    public Func<string?> LaunchSample { get; set; } = SampleLibrary.Launch;

    public bool IsGuidePage => SelectedNav?.IsGuide == true;

    public bool IsNotSample => !IsSample;

    /// <summary>章の一覧（はじめて開いたときに読む）。</summary>
    public IReadOnlyList<GuideChapterRow> GuideChapters =>
        _guideChapters ??= GuideDocument.Load(_dataDirectory).Select((c, i) => new GuideChapterRow(i, c)).ToList();

    /// <summary>章の一覧（部ごとに見出しを付ける。v0.57.1。2026-11-04 ユーザー希望「ガイドが煩雑になってきたのでグルーピング」）。</summary>
    public System.ComponentModel.ICollectionView GuideChapterView => _guideChapterView ??= GroupBySection(GuideChapters);

    private System.ComponentModel.ICollectionView? _guideChapterView;

    private static System.ComponentModel.ICollectionView GroupBySection(IReadOnlyList<GuideChapterRow> chapters)
    {
        var view = new System.Windows.Data.ListCollectionView(chapters.ToList());
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(GuideChapterRow.Section)));
        return view;
    }

    public IReadOnlyList<GuideBlock> GuideBlocks => SelectedGuideChapter?.Chapter.Blocks ?? [];

    public string GuidePosition => SelectedGuideChapter is { } chapter ? $"{chapter.Index + 1} / {GuideChapters.Count}" : "";

    public bool CanGoGuideBack => SelectedGuideChapter is { Index: > 0 };

    public bool IsLastGuideChapter => SelectedGuideChapter is { } chapter && chapter.Index == GuideChapters.Count - 1;

    /// <summary>最後の章では「ホームへ」（v0.74.0。2026-11-05 ユーザー希望で初期設定の手伝いをなくした）。サンプルでは「作品を見る」（v0.46.0）。</summary>
    public string GuideNextText => !IsLastGuideChapter ? "次へ" : IsSample ? "作品を見る" : "ホームへ";

    partial void OnIsSampleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotSample));
        OnPropertyChanged(nameof(GuideNextText));
    }

    partial void OnSelectedGuideChapterChanged(GuideChapterRow? value)
    {
        OnPropertyChanged(nameof(GuideBlocks));
        OnPropertyChanged(nameof(GuidePosition));
        OnPropertyChanged(nameof(CanGoGuideBack));
        OnPropertyChanged(nameof(IsLastGuideChapter));
        OnPropertyChanged(nameof(GuideNextText));
    }

    /// <summary>ガイドを開く（章を選んでいなければ最初の章）。</summary>
    public void OpenGuide(int chapter = 0)
    {
        if (NavItems.FirstOrDefault(n => n.IsGuide) is { } nav)
            SelectedNav = nav;
        if (GuideChapters.Count > 0)
            SelectedGuideChapter = GuideChapters[Math.Clamp(chapter, 0, GuideChapters.Count - 1)];
    }

    /// <summary>
    /// はじめての起動（ルートがまだなく、ガイドを出したことがない）なら、ガイドを最初の章から出す。
    /// 一度出したら設定に残し、次からは出さない（サイドバーの「ガイド」からいつでも読める）。
    /// </summary>
    public void ShowGuideOnFirstRun()
    {
        if (_guideSeen || _roots.Count > 0 || IsSample)
            return;
        _guideSeen = true;
        SaveSettings();
        OpenGuide();
        StatusText = "ようこそ。作品のあるフォルダーは、設定の「メディア」の歯車 →「フォルダー」から足します（ガイドは左の一覧から好きな章を読めます）";
    }

    [RelayCommand]
    private void GuideBack()
    {
        if (SelectedGuideChapter is { Index: > 0 } chapter)
            SelectedGuideChapter = GuideChapters[chapter.Index - 1];
    }

    [RelayCommand]
    private void GuideNext()
    {
        if (SelectedGuideChapter is not { } chapter)
            return;
        if (chapter.Index < GuideChapters.Count - 1)
        {
            SelectedGuideChapter = GuideChapters[chapter.Index + 1];
            return;
        }
        SelectedNav = IsSample ? NavItems.First(n => n.Label == "すべて") : NavItems.First(n => n.IsHome);
    }

    /// <summary>
    /// ガイドの「画面で試す」（v0.43.0。2026-10-30 ユーザー希望）: 練習の画面をモーダルで開く。毎回最初の状態から。
    /// v0.45.0 から章ごとに別の練習（target: 構成 / 受信箱 / 入れる先 / 開く / 保管 / まとめ方。なしは受信箱。開くは v0.49.0、まとめ方は v0.75.0）。
    /// </summary>
    [RelayCommand]
    private void OpenPractice(string? target)
    {
        switch (target)
        {
            case "入れる先": // v0.79.0: 前の「整理」の練習（移動の計画）を、入れる先ですぐ移す練習にした
            case "整理":
                _dialogs.ShowDestinationPractice(new DestinationPracticeViewModel());
                break;
            case "開く":
                _dialogs.ShowOpenPractice(new OpenPracticeViewModel());
                break;
            case "まとめ方": // v0.75.0
                _dialogs.ShowGroupingPractice(new GroupingPracticeViewModel());
                break;
            case "構成":
                _dialogs.ShowPractice(new GuidePracticeViewModel(PracticeTopic.Structure));
                break;
            case "保管":
                _dialogs.ShowPractice(new GuidePracticeViewModel(PracticeTopic.Keep));
                break;
            default:
                _dialogs.ShowPractice(new GuidePracticeViewModel(PracticeTopic.Inbox));
                break;
        }
    }

    /// <summary>「サンプルで試す」: 架空ライブラリのアプリを別に開く（このアプリとライブラリはそのまま）。</summary>
    [RelayCommand]
    private void TrySample()
    {
        StatusText = LaunchSample() is { } error
            ? $"サンプルを開けませんでした: {error}"
            : "サンプルを別のウィンドウで開いています（架空のライブラリ。閉じると消えます。このウィンドウのライブラリには影響しません）";
    }

}
