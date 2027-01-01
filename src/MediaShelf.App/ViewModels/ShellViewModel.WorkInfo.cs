using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 情報の欄のタグの札（v0.68.0）。Score は AI が付けたタグの信頼率（0〜1。自分で付けたタグ・前の版で AI が付けたタグは null）。
/// 札の背景は信頼率のメーター（2026-11-05 ユーザー希望「タグの背景色を信頼度でメーター」）。
/// </summary>
public sealed record WorkInfoTag(string Name, double? Score)
{
    public bool HasScore => Score is not null;

    /// <summary>メーターの長さ（0〜1）。</summary>
    public double Meter => Score ?? 0;

    public string ScoreText => Score is { } score ? $"{Math.Round(score * 100):0}%" : "";

    public string ToolTip => (Score is not null ? $"AI の信頼率 {ScoreText}。" : "") + "押すと、このタグの作品をメディアの一覧に出す";
}

// ビューア・動画の「情報」の欄（v0.67.0。2026-11-04 ユーザー希望「ビュワーを開いたときにファイルの情報も見れるようにしてほしい
// （タグとかファイル名とかサイズとか作成日時とかそのほかも）」）。見ている作品（ActionWork）の情報を右に出す。
// 下の操作の帯の「情報」か I キーで出す・しまう。
// v0.68.0: 開いたときに出すかは設定で選ぶ（2026-11-05 ユーザー希望「ビュワーを開いたら絶対表示するかそうでないかは選べるようにしたい」。
// settings.json の ShowWorkInfo）。2026-11-23: 開いている間の「情報」・I で出し入れした状態も設定に覚える。タグを押すと、そのタグのギャラリーへ。
public sealed partial class ShellViewModel
{
    /// <summary>設定「ビューア・動画を開いたら情報の欄を出す」（v0.68.0）。</summary>
    [ObservableProperty]
    public partial bool ShowWorkInfoOnOpen { get; set; }

    partial void OnShowWorkInfoOnOpenChanged(bool value) => SaveSettings();

    /// <summary>情報の欄を出しているか（今開いているビューア・動画で。開くたびに設定の値から始める）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorkInfoVisible))]
    public partial bool ShowWorkInfo { get; set; }

    partial void OnShowWorkInfoChanged(bool value) => RefreshWorkInfo();

    /// <remarks>2026-12-16: ライブラリの外のファイル（生成結果など）でも出す。前は、出しても何も見えなかった。</remarks>
    public bool IsWorkInfoVisible => ShowWorkInfo && ActionWork is not null;

    /// <summary>生成したもの・参考画像の、プロンプトと設定（2026-12-16 ユーザー希望「生成結果ではビュワーを開いたら情報タブをだしたい」。記録がなければ空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMadeInfo))]
    public partial IReadOnlyList<InfoRow> MadeInfoRows { get; private set; } = [];

    public bool HasMadeInfo => MadeInfoRows.Count > 0;

    /// <summary>生成結果から開いた（情報の欄を必ず出して始める。しまっても、ほかの作品を開いたときの設定は変えない）。</summary>
    private bool _openedFromResults;

    [RelayCommand]
    private void CopyInfo(InfoRow? row)
    {
        if (row is not null)
            StatusText = _clipboard.SetText(row.Value) ? $"{row.Label}をコピーしました" : $"{row.Label}をコピーできませんでした（クリップボードが使用中）";
    }

    /// <summary>作品の情報（ファイル名・場所・種類・容量・日時・作者…）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<InfoRow> WorkInfoRows { get; private set; } = [];

    /// <summary>今のページ・再生中のファイルの情報（ページのファイル名・画像の大きさ・長さ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPartInfo))]
    public partial IReadOnlyList<InfoRow> PartInfoRows { get; private set; } = [];

    public bool HasPartInfo => PartInfoRows.Count > 0;

    /// <summary>作品のタグ（情報の欄に札で出す。AI のタグは信頼率つき。信頼率は裏で読む）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkInfoTags))]
    public partial IReadOnlyList<WorkInfoTag> WorkInfoTags { get; private set; } = [];

    public bool HasWorkInfoTags => WorkInfoTags.Count > 0;

    /// <summary>
    /// 「情報」・I で出す・しまう。2026-11-23 ユーザー指摘「情報を出したのに次回開いたときは消える。開いてるかの値を記憶してほしい」:
    /// 出し入れした状態を設定「開いたら情報の欄を出す」にも覚え、次に開いたときもその状態で始める（ほかのアプリから開いたときは今までどおり出さない）。
    /// </summary>
    [RelayCommand]
    private void ToggleWorkInfo()
    {
        ShowWorkInfo = !ShowWorkInfo;
        if (!_openedFromResults)
            ShowWorkInfoOnOpen = ShowWorkInfo;
    }

    private int _workInfoLoad;
    private bool _workInfoWasOpen;
    private Task _workInfoTask = Task.CompletedTask;

    /// <summary>情報の読み込みが終わるまで待つ（テスト用）。</summary>
    public Task WhenWorkInfoLoaded() => _workInfoTask;

    /// <summary>見ている作品が変わった・作品の値（タグなど）が変わったときに作り直す。ファイルの日時と信頼率は裏のスレッドで読む。</summary>
    private void RefreshWorkInfo()
    {
        var open = ActionWork is not null;
        if (open && !_workInfoWasOpen)
        {
            _workInfoWasOpen = true;
            var initial = _openedFromResults || ShowWorkInfoOnOpen && !_openingFile; // ほかのアプリから開いたときは出さない（v1.14.1）
            if (ShowWorkInfo != initial)
            {
                ShowWorkInfo = initial; // OnShowWorkInfoChanged から作り直す
                return;
            }
        }
        _workInfoWasOpen = open;
        if (!open && !_openingFile)
            _openedFromResults = false;
        OnPropertyChanged(nameof(IsWorkInfoVisible));
        RefreshPartInfo();
        var load = ++_workInfoLoad;
        if (!ShowWorkInfo || ActionWork is not { } row)
        {
            WorkInfoRows = [];
            WorkInfoTags = [];
            MadeInfoRows = [];
            return;
        }
        var fullPath = FullPathOf(row);
        WorkInfoRows = WorkInfo.Build(row, fullPath, null); // 日時は読めたら足す
        WorkInfoTags = [.. AuthorTags.First(row.Work.Tags).Select(t => new WorkInfoTag(t, null))];
        _workInfoTask = LoadWorkInfoAsync(row, fullPath, load);
    }

    private async Task LoadWorkInfoAsync(WorkRow row, string? fullPath, int load)
    {
        // 2026-11-22: ライブラリの外のファイルは、AI で読んだ結果（ファイルの場所で残したもの）のタグと信頼率を出す
        var file = row.Work.Unit == MediaShelf.Core.Model.WorkUnit.File;
        var loose = IsLoose(row.Work) && file;
        // 2026-11-22 ユーザー希望「画像の情報（EXIF：カメラ・撮影日・大きさ）の表示」: 画像のファイルは EXIF も（大きさはページの行に出すので除く）
        var image = file && row.Kind == MediaShelf.Core.Model.MediaKind.Image;
        var exif = image ? await Task.Run(() => (load == Volatile.Read(ref _workInfoLoad) ? ImageDetails.Read(fullPath) : []).Where(r => r.Label != "画像の大きさ").ToList()) : [];
        if (load != _workInfoLoad)
            return; // もう次の画像へ送った
        var hub = Create;
        var (made, stamp, scores, fileAi) = await Task.Run(() => (file ? MediaShelf.App.Create.ResultFacts.Of(hub, fullPath) : [], WorkInfo.ReadStamp(fullPath),
            loose ? null : _library.GetAiTagScores(row.Work.Id),
            loose ? _library.GetFileAiResults([row.Work.SourcePath]).GetValueOrDefault(row.Work.SourcePath) : null));
        if (load != _workInfoLoad)
            return;
        MadeInfoRows = made;
        WorkInfoRows = [.. WorkInfo.Build(row, fullPath, stamp), .. exif];
        if (fileAi is not null && fileAi.Matches(row.Work.SizeBytes, row.Work.UpdatedAt))
        {
            WorkInfoTags = [.. fileAi.Tags.OrderByDescending(t => t.Score).Select(t => new WorkInfoTag(t.Name, t.Score))];
            return;
        }
        // 作者のタグを先に、AI のタグは信頼率の高い順、ほかのタグは名前順のまま後ろへ
        WorkInfoTags = [.. row.Work.Tags
            .Select(t => new WorkInfoTag(t, scores is not null && scores.TryGetValue(TagNames.Key(t), out var score) ? score : null))
            .OrderBy(t => AuthorTags.NameOf(t.Name) is null).ThenByDescending(t => t.Score ?? -1)];
    }

    /// <summary>ページ（ビューア）か再生中のファイル（動画）の行。</summary>
    private void RefreshPartInfo()
    {
        if (!ShowWorkInfo)
        {
            PartInfoRows = [];
            return;
        }
        if (IsContentsOpen && Contents!.NowPlaying is null)
        {
            PartInfoRows = []; // 曲の長さは、左の一覧にある
            return;
        }
        if ((IsVideoOpen || IsPlayingShown) && Player is { } player)
        {
            var rows = new List<InfoRow>();
            if (player.Items.Count > 1 && player.ItemTitle.Length > 0)
                rows.Add(new("再生中のファイル", player.ItemTitle));
            if (player.Duration > 0)
                rows.Add(new("長さ", PlayerViewModel.Clock(player.Duration)));
            PartInfoRows = rows;
            return;
        }
        PartInfoRows = WorkInfo.PageRows(Viewer);
    }

    partial void OnViewerChanged(ViewerViewModel? oldValue, ViewerViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnViewerPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnViewerPropertyChanged;
        EndViewing();
        FollowViewing(); // 見た記録
        RefreshPartInfo();
    }

    private void OnViewerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        FollowViewing(); // 見た記録（ページを送る・拡大するなど、操作があった）
        if (e.PropertyName is nameof(ViewerViewModel.DisplayedPages) or nameof(ViewerViewModel.PageText))
            RefreshPartInfo();
    }

    /// <summary>
    /// 情報の欄のタグを押したとき（v0.68.0。2026-11-05 ユーザー希望「タグをクリックしたらそのタグのギャラリーに飛ばしたい（同一メディアのすべてを対象）」）。
    /// ビューア・動画を閉じ、見ていた作品のメディア（今開いているメディアに入っていればそれ、なければ作品が入る最初のメディア、どれにもなければ「すべて」）を開いて、
    /// そのタグだけで絞り込む。検索・お気に入り・拡張子・ほかのタグの絞り込みは外す（メディアのすべてが対象）。
    /// </summary>
    [RelayCommand]
    private void ShowTagGallery(WorkInfoTag? tag)
    {
        if (tag is null || ActionWork is not { } row)
            return;
        var work = row.Work;
        var nav = SelectedNav is { IsMedia: true, Filter: { } current } && current(work) ? SelectedNav
            : NavItems.FirstOrDefault(n => n.IsMedia && n.Filter?.Invoke(work) == true);
        if (IsContentsOpen)
            LeaveContents();
        if (IsVideoOpen)
            ClosePlayerToList();
        if (Viewer is not null)
            CloseViewerCommand.Execute(null);
        if (nav is null)
        {
            // どのメディアにも入らない作品: 前は「メディア別」をそのタグで絞って出していて、題名・戻る先が「メディア別」になっていた。
            // タグの画面（タグ別 › タグの名前）で出す（2026-11-12）
            SearchText = "";
            FavoritesOnly = false;
            SpeechFilter = SpeechFilter.All;
            ClearMediaFilters();
            OpenTagView(tag.Name);
            Note($"タグ「{tag.Name}」の作品を出しています");
            return;
        }
        SearchText = "";
        foreach (var filter in TagFilters)
            filter.State = TagFilterState.None;
        FavoritesOnly = false;
        SpeechFilter = SpeechFilter.All;
        ClearMediaFilters();
        // 同じメディアのまま「フォルダーにまとめる」のグループの中にいると、そのグループだけに絞られてしまう。メディア全体を出す
        LeaveGroups(); // v0.69.0: 「すべて」のメディアのカードからも出る
        ResetShown();
        SelectedNav = nav;
        ShowTagJump(tag.Name); // v0.69.1: グループに分けず平らに並べる
        Note($"「{nav.Label}」でタグ「{tag.Name}」の作品を出しています");
    }
}
