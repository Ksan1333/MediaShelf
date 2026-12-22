using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

/// <summary>起こした文の 1 行。押すとその時刻へ移る。</summary>
public sealed partial class SpokenRow(SpokenLine line) : ObservableObject
{
    public SpokenLine Line => line;

    public string Time => PlayerViewModel.Clock(line.StartMs / 1000.0);

    public string Text => line.Text;

    /// <summary>今、話している文。</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }
}

/// <summary>動画の右の欄の「文字」（docs/design/features/search.md B）。</summary>
/// <param name="start">このファイルを起こす。</param>
public sealed partial class TranscriptViewModel(LibraryService library, IDialogService dialogs, Action<string> start, Action<string> tell) : ObservableObject
{
    private IReadOnlyList<SpokenRow> _all = [];
    private SpokenRow? _current;
    private string? _path;
    private int _load;

    /// <summary>読み終えるまで（テスト用）。</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>今の文が変わった（画面が、見える所まで送る）。</summary>
    public event Action<SpokenRow>? CurrentChanged;

    /// <summary>押した文の秒。</summary>
    public event Action<double>? SeekRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoRows))]
    public partial IReadOnlyList<SpokenRow> Rows { get; private set; } = [];

    /// <summary>「この動画の中を探す」。</summary>
    [ObservableProperty]
    public partial string Search { get; set; } = "";

    [ObservableProperty]
    public partial string Note { get; private set; } = "";

    /// <summary>起こした文がある（書き出せる・起こし直せる）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartText))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    public partial bool HasText { get; private set; }

    /// <summary>今このファイルを起こしている・順番を待っている。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial bool IsWorking { get; private set; }

    public bool HasNoRows => Rows.Count == 0;

    public string StartText => HasText ? "起こし直す" : "文字に起こす";

    /// <summary>言葉を自動で決めていたころ（2026-12-22 まで）に、韓国語などと取り違えて起こしたもの・英語として起こしたものに付ける一言。</summary>
    internal const string WrongLanguageNote = "。日本語を韓国語などと取り違えて起こしていました。「起こし直す」で日本語になります",
        GuessedEnglishNote = "。言葉を自動で決めていたころに、英語として起こしました。日本語の動画なら「起こし直す」で日本語になります";

    /// <summary>前の起こし方（2026-12-21 より前）で起こしたものに付ける一言。</summary>

    internal const string OldMethodNote = "。前の起こし方です（喘ぎ声や BGM の多い所を落とし、初めの数分しか文字にならないことがありました）。「起こし直す」で良くなります";

    partial void OnSearchChanged(string value) => Filter();

    private void Filter()
    {
        var words = ContentSearch.Terms(Search);
        Rows = words.Count == 0 ? _all : [.. _all.Where(r => ContentSearch.Clean(r.Text) is var text && words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>開いているファイルの文を出す。</summary>
    internal void Show(string? path, bool working)
    {
        if (!string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
        {
            Search = "";
            SetRows([]);
            Note = "読み込み中…";
        }
        (_path, IsWorking) = (path, working);
        Loading = LoadAsync(path, ++_load);
    }

    private void SetRows(IReadOnlyList<SpokenRow> rows)
    {
        (_all, _current) = (rows, null);
        HasText = rows.Count > 0;
        Filter();
    }

    private async Task LoadAsync(string? path, int load)
    {
        (TranscriptInfo Info, IReadOnlyList<SpokenLine> Lines)? found;
        bool exists;
        try
        {
            (exists, found) = path is null ? (false, null) : await Task.Run(() => File.Exists(path) ? (true, library.GetTranscript(path)) : (false, null));
        }
        catch (Exception ex) when (ex is DbException or IOException)
        {
            if (load != _load)
                return;
            Note = $"読めませんでした: {ex.Message}";
            return;
        }
        if (load != _load)
            return;
        if (!exists)
        {
            SetRows([]);
            Note = "ZIP の中のものは、文字に起こせません。取り出してから開いてください";
            return;
        }
        SetRows([.. found?.Lines.Select(l => new SpokenRow(l)) ?? []]);
        Note = IsWorking ? "文字に起こしています。終わるとここに出ます"
            : found is not { } made ? "まだ起こしていません。話している言葉を文字にして、検索からも探せるようにします"
            : made.Info.State == TextState.Unreadable ? "音を読み取れませんでした"
            : (made.Lines.Count == 0 ? "話している所が見つかりませんでした"
                : $"{(made.Info.Model.Split(' ')[0] == "large-v3" ? "精度重視" : "速さ重視")}のモデル{(LibraryService.IsEnglish(made.Info) ? "・英語" : "")}{(made.Info.Model.EndsWith(LibraryService.AdultModelMark, StringComparison.Ordinal) ? "・R18 の書き方" : "")}で起こしました（{made.Info.MadeAt.ToLocalTime():yyyy-MM-dd}{(made.Info.Seconds >= 1 ? $"。{PlayerViewModel.Clock(made.Info.Seconds)} かかりました" : "")}）")
                + (made.Info.MadeAt.ToUniversalTime() < LibraryService.OldMethodBeforeUtc ? OldMethodNote
                    : LibraryService.LanguageWasSet(made.Info) ? ""
                    : LooksWrongLanguage(made.Lines) ? WrongLanguageNote
                    : made.Lines.Any(l => HasKana(l.Text)) ? "" : GuessedEnglishNote);
    }

    /// <summary>日本語にも英語にも見えないか: ハングルが入っているか、かなも英字もない（IndexStore.TranscriptsInWrongLanguage と同じ見方）。</summary>
    internal static bool LooksWrongLanguage(IReadOnlyList<SpokenLine> lines) =>
        lines.Any(l => l.Text.Any(c => c is >= '\uAC00' and <= '\uD7A3'))
        || lines.Count > 0 && !lines.Any(l => HasKana(l.Text) || l.Text.Any(char.IsAsciiLetter));

    private static bool HasKana(string text) => text.Any(c => c is >= '\u3041' and <= '\u3096' or >= '\u30A1' and <= '\u30FA');

    /// <summary>再生の位置に合わせて、今の文に印を付ける。</summary>
    internal void Follow(double seconds)
    {
        var ms = seconds * 1000;
        var (low, high) = (0, _all.Count - 1);
        while (low <= high) // 始まりが今より前の、最後の文
        {
            var middle = (low + high) / 2;
            if (_all[middle].Line.StartMs <= ms)
                low = middle + 1;
            else
                high = middle - 1;
        }
        var row = high >= 0 ? _all[high] : null;
        if (ReferenceEquals(row, _current))
            return;
        _current?.IsCurrent = false;
        _current = row;
        if (row is null)
            return;
        row.IsCurrent = true;
        CurrentChanged?.Invoke(row);
    }

    [RelayCommand]
    private void Seek(SpokenRow? row)
    {
        if (row is not null)
            SeekRequested?.Invoke(row.Line.StartMs / 1000.0);
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (_path is { } path)
            start(path);
    }

    private bool CanStart() => !IsWorking;

    /// <summary>字幕のファイルを書く。動画の隣に同じ名前で置けば、次から字幕として出る。</summary>
    [RelayCommand(CanExecute = nameof(HasText))]
    private async Task ExportAsync()
    {
        if (_path is not { } path || dialogs.PickSaveFile("字幕として書き出す", Path.ChangeExtension(path, ".srt"), "字幕|*.srt") is not { } target)
            return;
        var text = LibraryService.ToSubtitles(_all.Select(r => r.Line));
        try
        {
            await Task.Run(() => File.WriteAllText(target, text));
            tell($"「{Path.GetFileName(target)}」を書き出しました");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tell($"字幕を書き出せませんでした: {ex.Message}");
        }
    }
}
