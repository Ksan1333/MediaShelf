using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 音声の画面の下に出す字幕（2026-12-23 ユーザー希望「ビュワーに字幕ボタンがほしい。字幕は画面下部に出してほしい」）。
// 曲と同じ名前の字幕のファイル → 台本の文に聞き取りの時刻を付けたもの（ScriptCaptions）→ 聞き取った文、の順に使う。
// どれもなければ、その場で聞き取る（ユーザー決定「押したら自動で聞き取る」）。
public sealed partial class WorkContentsViewModel
{
    private const long MaxScriptBytes = 4L * 1024 * 1024;

    /// <summary>字幕を出す（再生バーの「字幕」。次に開いても覚えている）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCaptionBand))]
    public partial bool ShowsCaptions { get; set; }

    /// <summary>今出す字幕（話していない所では空）。</summary>
    [ObservableProperty]
    public partial string CaptionText { get; private set; } = "";

    /// <summary>字幕の代わりに出す知らせ（聞き取っている・字幕がない など）。</summary>
    [ObservableProperty]
    public partial string CaptionNote { get; private set; } = "";

    /// <summary>字幕の場所を空けておく（文が出たり消えたりしても、画面の形は変えない）。</summary>
    public bool HasCaptionBand => ShowsCaptions && CurrentTrack is not null;

    private IReadOnlyList<TimedLine> _captions = [];
    private int _captionVersion;
    private bool _isRough; // 今の字幕の時刻が粗い

    /// <summary>この画面で、もう聞き取りを頼んだ曲（うまくいかなかった曲を、何度も頼まない）。</summary>
    private readonly HashSet<ContentNode> _heard = [];

    partial void OnShowsCaptionsChanged(bool value)
    {
        if (value)
            _heard.Clear();
        _ = LoadCaptionsAsync();
    }

    /// <summary>今の曲の字幕を用意する。</summary>
    internal async Task LoadCaptionsAsync()
    {
        var version = ++_captionVersion;
        OnPropertyChanged(nameof(HasCaptionBand));
        (_captions, CaptionText, CaptionNote) = ([], "", "");
        if (!ShowsCaptions || CurrentTrack is not { } track)
            return;
        CaptionNote = "…";
        var (lines, isHeard, isRough) = await CaptionsOfAsync(track);
        if (version != _captionVersion)
            return;
        (_captions, CaptionNote, _isRough) = (lines, "", isRough);
        if (lines.Count > 0)
        {
            FollowCaptions(PlayingSeconds);
            // 言葉ごとの時刻がない、前の聞き取り（声より早く出ることがある）は、出しながら 1 回だけ聞き取り直す。終われば、その場で入れ替わる
            if (isRough && IsSheetShown && CanTranscribe(track) && _heard.Add(track))
                AskTranscribe(track);
        }
        else if (isHeard)
            CaptionNote = "この曲には、聞き取れる言葉がありませんでした";
        else if (!CanTranscribe(track))
            CaptionNote = track.Entry?.ZipEntry is not null ? "この曲には字幕がありません（ZIP の中の曲は聞き取れません）" : "この曲には字幕がありません（設定の「機能」で文字起こしを入れると、聞き取って出せます）";
        else if (IsSheetShown && _heard.Add(track))
        {
            CaptionNote = "聞き取りの順番を待っています…";
            AskTranscribe(track);
        }
        else
            CaptionNote = _heard.Contains(track) ? "この曲を聞き取れませんでした" : "";
    }

    /// <summary>音声の画面を広げている（しまっている間は、曲が変わっても聞き取りを始めない）。</summary>
    internal bool IsSheetShown
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            if (value && ShowsCaptions && (_captions.Count == 0 || _isRough))
                _ = LoadCaptionsAsync();
        }
    }

    /// <summary>曲の字幕と、聞き取り済みか（聞き取ったが、言葉がなかったこともある）・時刻が粗いか（言葉ごとの時刻を残す前に聞き取ったもの）。</summary>
    private async Task<(IReadOnlyList<TimedLine> Lines, bool IsHeard, bool IsRough)> CaptionsOfAsync(ContentNode track)
    {
        var words = await WordsOfAsync(track);
        if (SubtitleOf(track) is not null && words.Count > 0)
            return (words, true, false);
        var scripts = _scripts.Where(s => s.IsText && s.Entry!.SizeBytes is > 200 and < MaxScriptBytes).Take(20).ToList();
        return await Task.Run(() =>
        {
            if (words.Count == 0)
                return (words, track.Entry is { ZipEntry: null } entry && Transcript?.Invoke(entry.FullPath) is not null, false);
            return (ScriptCaptions.Best(scripts.Select(s => ReadText(s.Entry!)).OfType<string>(), words) ?? words, true, words.All(w => w.Words is null));
        });
    }

    private void FollowCaptions(double seconds)
    {
        if (_captions.Count > 0)
            CaptionText = ScriptCaptions.At(_captions, (seconds * 1000) + 150) is >= 0 and var at ? _captions[at].Text : "";
    }

    /// <summary>聞き取りの進み（part が null なら、画像の生成が終わるのを待っている）。</summary>
    internal void Hear(string path, double? part)
    {
        if (ShowsCaptions && _captions.Count == 0 && CurrentTrack?.Entry is { ZipEntry: null } entry && entry.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase))
            CaptionNote = part is { } done ? $"聞き取っています… {done * 100:0}%" : "画像の生成が終わったら、聞き取ります…";
    }
}
