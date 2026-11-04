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

// ガイド（§5.14。v0.42.0。2026-10-30 ユーザー決定: ガイド画面・はじめての案内・初期設定の手伝いを全部、サンプルで試せる、文面は下書きを後で直す）。
// 文面は GuideDocument（guide.ja.md）。章を「次へ」で順に読むと、最後に初期設定の手伝いになる（はじめての案内も同じ画面で行う）。
public sealed partial class ShellViewModel
{
    private const string SetupFolderNote = "すでにあるフォルダーとファイルはそのまま使い、足りないフォルダーだけ作ります。";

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

    /// <summary>最後の章では「初期設定の手伝い…」。サンプルでは登録しないので「作品を見る」（v0.46.0。以前は押しても何も起きなかった）。</summary>
    public string GuideNextText => !IsLastGuideChapter ? "次へ" : IsSample ? "作品を見る" : "初期設定の手伝い…";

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
        StatusText = "ようこそ。ガイドを「次へ」で読み進めると、最後にライブラリの初期設定を手伝います（左の一覧から好きな章も読めます）";
    }

    [RelayCommand]
    private void GuideBack()
    {
        if (SelectedGuideChapter is { Index: > 0 } chapter)
            SelectedGuideChapter = GuideChapters[chapter.Index - 1];
    }

    [RelayCommand]
    private async Task GuideNextAsync()
    {
        if (SelectedGuideChapter is not { } chapter)
            return;
        if (chapter.Index < GuideChapters.Count - 1)
        {
            SelectedGuideChapter = GuideChapters[chapter.Index + 1];
            return;
        }
        if (IsSample)
            SelectedNav = NavItems.First(n => n.Label == "すべて");
        else
            await SetupLibraryAsync();
    }

    /// <summary>
    /// ガイドの「画面で試す」（v0.43.0。2026-10-30 ユーザー希望）: 練習の画面をモーダルで開く。毎回最初の状態から。
    /// v0.45.0 から章ごとに別の練習（target: 構成 / 受信箱 / 整理 / 開く / 保管。なしは受信箱。開くは v0.49.0）。
    /// </summary>
    [RelayCommand]
    private void OpenPractice(string? target)
    {
        switch (target)
        {
            case "整理":
                _dialogs.ShowPlanPractice(new PlanPracticeViewModel());
                break;
            case "開く":
                _dialogs.ShowOpenPractice(new OpenPracticeViewModel());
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

    /// <summary>
    /// 初期設定の手伝い（§5.14）: ライブラリのフォルダー・推奨構成のフォルダー・受信箱・年齢区分の既定・バックアップ先を選び、
    /// 作るフォルダーを確かめてから、フォルダーを作ってルートを登録し、走査する。
    /// </summary>
    [RelayCommand]
    private async Task SetupLibraryAsync()
    {
        // v0.46.0: 走査中・サンプルでも黙って止めない（2026-10-30 ユーザー指摘: 押しても何も起きない。起動したときの走査の間に押すと、何も出ずに終わっていた）
        if (IsSample)
        {
            StatusText = "サンプルでは初期設定をしません（架空のライブラリです）。ふだんのアプリのガイドから行ってください";
            return;
        }
        var request = _dialogs.SetupLibrary(_library.PlanSetup);
        if (request is null)
            return;
        var plan = await Task.Run(() => _library.PlanSetup(request));
        if (plan.Error is not null)
        {
            StatusText = plan.Error;
            return;
        }
        var details = new List<string>();
        if (plan.Create.Count > 0)
            details.Add("作るフォルダー: " + string.Join("、", plan.Create));
        if (plan.Existing.Count > 0)
            details.Add("そのまま使うフォルダー: " + string.Join("、", plan.Existing));
        if (request.Inbox)
            details.Add($"受信箱: {LibrarySetup.InboxFolder}");
        if (request.DefaultAge != Core.Model.AgeRating.Unrated)
            details.Add("年齢区分の既定: " + AgeLabel(request.DefaultAge));
        if (request.BackupPath?.Trim() is { Length: > 0 } backup)
            details.Add("バックアップ先: " + backup);
        if (!_dialogs.Confirm("初期設定", $"「{plan.LibraryPath}」をライブラリに登録して走査します。{SetupFolderNote}ファイルの名前と場所は変えません。",
                details, "登録する"))
            return;
        if (IsScanning)
        {
            // 走査と同時にはルートを足さない。終わるのを待ってから登録する
            StatusText = "走査が終わるのを待ってから登録します…";
            while (IsScanning)
                await Task.Delay(300);
        }
        var result = await Task.Run(() => _library.RunSetup(request));
        if (result.Error is not null)
        {
            StatusText = $"初期設定できませんでした: {result.Error}";
            return;
        }
        await ReloadAsync();
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"「{result.Root!.DisplayName}」を登録しました（フォルダーを {result.CreatedFolders:N0} 個作りました）"
            + (result.BackupError is { } backupError ? $"。バックアップ先は登録できませんでした: {backupError}（設定の画面からやりなおせます）" : "");
    }

    private static string AgeLabel(Core.Model.AgeRating rating) => rating switch
    {
        Core.Model.AgeRating.General => "全年齢",
        Core.Model.AgeRating.R15 => "R15",
        Core.Model.AgeRating.R18 => "R18",
        _ => "決めない",
    };
}
