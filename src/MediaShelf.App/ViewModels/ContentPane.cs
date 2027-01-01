using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

/// <summary>音声の画面の、見る場所に出しているもの。</summary>
public enum PaneKind { Jacket, Image, Text, Pages, Note }

/// <summary>PDF の 1 ページ。画面に出たときに描く。</summary>
public sealed partial class PdfPageItem(int number, double aspect, Func<int, BitmapSource?> draw) : ObservableObject
{
    private bool _isShown;
    private int _turn;

    public int Number => number;

    /// <summary>高さは幅の何倍か（描くまでは、前に描いたページと同じとみなす）。</summary>
    [ObservableProperty]
    public partial double Aspect { get; private set; } = aspect;

    [ObservableProperty]
    public partial BitmapSource? Image { get; private set; }

    /// <summary>画面に出た: 裏で描く。</summary>
    public async Task ShowAsync()
    {
        if (_isShown)
            return;
        _isShown = true;
        var turn = ++_turn;
        // 描く順番が来る前に画面から離れていれば、描かない（速く送っても、通り過ぎたページで待たせない）
        if (await Task.Run(() => turn == Volatile.Read(ref _turn) ? draw(number - 1) : null) is not { } image || turn != _turn)
            return;
        Aspect = (double)image.PixelHeight / image.PixelWidth;
        Image = image;
    }

    /// <summary>画面から離れた: 描いたものを手放す（ページの多い PDF でメモリを使いすぎない）。</summary>
    public void Drop()
    {
        _turn++;
        _isShown = false;
        Image = null;
    }
}

/// <summary>
/// 音声の画面の、見る場所 1 つ（2026-12-23。1 つか 2 つ並べる）。ジャケット・画像・テキスト・PDF のどれかを出す。
/// テキストは、再生中の曲の字幕・文字起こしの時刻と照らし合わせて、今読んでいる行に印を付ける。
/// </summary>
public sealed partial class ContentPane : ObservableObject
{
    private const int MostMatches = 5000;

    private readonly WorkContentsViewModel _owner;
    private int _version;
    private string? _folded;
    private PdfPageSource? _pdf;
    private readonly Lock _pdfGate = new();

    internal ContentPane(WorkContentsViewModel owner) => _owner = owner;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsJacket), nameof(IsImage), nameof(IsText), nameof(IsPages), nameof(IsNote), nameof(HasFile), nameof(CanSearch))]
    [NotifyCanExecuteChangedFor(nameof(ToggleFindCommand))]
    public partial PaneKind Kind { get; private set; }

    public bool IsJacket => Kind == PaneKind.Jacket;

    public bool IsImage => Kind == PaneKind.Image;

    public bool IsText => Kind == PaneKind.Text;

    public bool IsPages => Kind == PaneKind.Pages;

    public bool IsNote => Kind == PaneKind.Note;

    /// <summary>ジャケットではないもの（ファイル）を出している。</summary>
    public bool HasFile => Kind != PaneKind.Jacket;

    /// <summary>クリックしたファイルを出す場所（2 つ並べているとき、枠に印を付ける）。</summary>
    [ObservableProperty]
    public partial bool IsActive { get; internal set; }

    [ObservableProperty]
    public partial string Title { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>出しているファイル（文字起こしを出しているときは、その曲）。</summary>
    public ContentNode? Node { get; private set; }

    /// <summary>出せないわけなど。</summary>
    [ObservableProperty]
    public partial string Note { get; private set; } = "";

    /// <summary>今の曲の文字起こしがないときに出す「文字に起こす」。</summary>
    [ObservableProperty]
    public partial bool OffersTranscribe { get; private set; }

    [RelayCommand]
    private void Transcribe() => _owner.AskTranscribe(IsNote ? Node : _owner.CurrentTrack);

    [RelayCommand]
    private void Close() => _owner.ClosePane(this);

    // ---- 画像 ----

    [ObservableProperty]
    public partial BitmapSource? Image { get; private set; }

    /// <summary>「3 / 12」（同じフォルダーの画像の中の場所。1 枚だけなら空）。</summary>
    [ObservableProperty]
    public partial string ImagePlace { get; private set; } = "";

    [RelayCommand]
    private Task NextImageAsync() => StepImageAsync(+1);

    [RelayCommand]
    private Task PreviousImageAsync() => StepImageAsync(-1);

    private Task StepImageAsync(int delta) =>
        IsImage && Node is { } node && _owner.ImagesBeside(node) is { Count: > 1 } images && images.IndexOf(node) + delta is var next && next >= 0 && next < images.Count
            ? _owner.ShowInAsync(this, images[next])
            : Task.CompletedTask;

    // ---- PDF ----

    public ObservableCollection<PdfPageItem> Pages { get; } = [];

    /// <summary>PDF の中の文字で読んでいる。</summary>
    [ObservableProperty]
    public partial bool IsPdfText { get; private set; }

    [ObservableProperty]
    public partial bool HasPdf { get; private set; }

    /// <summary>PDF をページの絵で見る・中の文字で読む（探す・再生に合わせて送るのは文字のとき）。</summary>
    [RelayCommand]
    private async Task TogglePdfTextAsync()
    {
        if (_pdf is not { } pdf || Node is not { } node)
            return;
        if (IsPdfText)
        {
            _version++;
            ClearText();
            (IsPdfText, Kind) = (false, PaneKind.Pages);
            return;
        }
        var version = ++_version;
        IsLoading = true;
        var text = await Task.Run(() =>
        {
            var all = new StringBuilder();
            for (var i = 0; i < pdf.Pages.Count && version == _version; i++)
            {
                lock (_pdfGate)
                {
                    if (!ReferenceEquals(_pdf, pdf))
                        return "";
                    all.Append(pdf.TextOf(i)).Append("\n\n");
                }
            }
            return all.ToString();
        });
        if (version != _version)
            return;
        IsLoading = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            _owner.Tell($"「{node.Name}」には、文字が入っていません（絵だけの PDF です）");
            return;
        }
        SetText(text.Trim(), null, null);
        IsPdfText = true;
        await AlignAsync();
    }

    // ---- テキスト ----

    /// <summary>出している文（改行は \n）。</summary>
    [ObservableProperty]
    public partial string Text { get; private set; } = "";

    public IReadOnlyList<string> Lines { get; private set; } = [];

    /// <summary>行ごとの始まりの時刻（付いていない行は null）。</summary>
    public IReadOnlyList<int?> Starts { get; private set; } = [];

    /// <summary>字幕・文字起こしなら、その曲。台本なら null（再生中の曲に合わせる）。</summary>
    public ContentNode? Track { get; private set; }

    private bool _hasOwnTimes;

    /// <summary>今読んでいる行（なければ -1）。</summary>
    [ObservableProperty]
    public partial int CurrentLine { get; private set; } = -1;

    /// <summary>再生に合わせて送れる（行の時刻が、今の曲のもの）。</summary>
    [ObservableProperty]
    public partial bool CanFollow { get; private set; }

    /// <summary>再生に合わせられないわけ（合わせられるとき・再生していないときは空）。</summary>
    [ObservableProperty]
    public partial string FollowProblem { get; private set; } = "";

    /// <summary>行を押した: 時刻の付いた行なら、そこから再生する。</summary>
    public void ChooseLine(int line)
    {
        if (line >= 0 && line < Starts.Count && Starts[line] is { } ms && (Track ?? _owner.CurrentTrack) is { } track)
            _owner.PlayAt(track, ms / 1000.0);
    }

    internal void Follow(double seconds) =>
        CurrentLine = CanFollow ? ScriptAlign.LineAt(Starts, (seconds * 1000) + 150) : -1; // 150: 話し始めのすぐ前に送る

    // ---- 文の中を探す ----

    public bool CanSearch => IsText;

    [ObservableProperty]
    public partial bool IsFinding { get; private set; }

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    /// <summary>見つかった所（Text の中の始まりと長さ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FindText))]
    public partial IReadOnlyList<(int Start, int Length)> Matches { get; private set; } = [];

    /// <summary>今見ている、見つかった所の番号（なければ -1）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FindText))]
    public partial int Match { get; private set; } = -1;

    /// <summary>今見えている最初の字（探すのは、ここから下を先に）。</summary>
    internal int VisibleFrom { get; set; }

    public string FindText => Query.Length == 0 ? "" : Matches.Count == 0 ? "見つかりません" : $"{Match + 1:N0} / {Matches.Count:N0}{(Matches.Count == MostMatches ? "+" : "")}";

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private void ToggleFind()
    {
        IsFinding = !IsFinding;
        if (!IsFinding)
            Query = "";
    }

    partial void OnQueryChanged(string value)
    {
        Match = -1;
        Matches = Find(value);
        var from = Matches.Select((m, i) => (m.Start, Index: i)).FirstOrDefault(m => m.Start >= VisibleFrom, (Start: 0, Index: 0)).Index;
        Match = Matches.Count > 0 ? from : -1;
        OnPropertyChanged(nameof(FindText));
    }

    [RelayCommand]
    private void NextMatch() => StepMatch(+1);

    [RelayCommand]
    private void PreviousMatch() => StepMatch(-1);

    private void StepMatch(int delta)
    {
        if (Matches.Count > 0)
            Match = (Match + delta + Matches.Count) % Matches.Count;
    }

    private List<(int, int)> Find(string query)
    {
        var words = Fold(query.Trim());
        var found = new List<(int, int)>();
        if (words.Length == 0)
            return found;
        var text = _folded ??= Fold(Text);
        for (var at = text.IndexOf(words, StringComparison.Ordinal); at >= 0 && found.Count < MostMatches; at = text.IndexOf(words, at + words.Length, StringComparison.Ordinal))
            found.Add((at, words.Length));
        return found;
    }

    /// <summary>大文字と小文字・全角と半角の英数字・ひらがなとカタカナを同じにする（長さは変えない）。</summary>
    internal static string Fold(string text) => string.Create(text.Length, text, static (to, from) =>
    {
        for (var i = 0; i < from.Length; i++)
        {
            to[i] = from[i] switch
            {
                >= 'ァ' and <= 'ヶ' => (char)(from[i] - 0x60),
                >= '！' and <= '～' => char.ToLowerInvariant((char)(from[i] - 0xFEE0)),
                '　' => ' ',
                var c => char.ToLowerInvariant(c),
            };
        }
    });

    // ---- 出す ----

    /// <summary>ジャケットに戻す。</summary>
    internal void Clear()
    {
        _version++;
        ClearText();
        ClosePdf();
        (Node, Image, ImagePlace, Title, Note, OffersTranscribe, IsLoading, IsPdfText) = (null, null, "", "", "", false, false, false);
        Kind = PaneKind.Jacket;
    }

    internal async Task ShowAsync(ContentNode node)
    {
        var version = ++_version;
        var entry = node.Entry!;
        IsLoading = true;
        try
        {
            if (node.IsImage)
            {
                var image = await Task.Run(() => _owner.ReadImage(entry));
                if (version != _version)
                    return;
                Take(node, node.Name);
                Image = image;
                var beside = _owner.ImagesBeside(node);
                ImagePlace = beside.Count > 1 ? $"{beside.IndexOf(node) + 1:N0} / {beside.Count:N0}" : "";
                if (image is null)
                    SayNote("この画像は表示できません");
                else
                    Kind = PaneKind.Image;
            }
            else if (node.IsPdf)
            {
                await ShowPdfAsync(node, version);
            }
            else if (node.IsPlayable)
            {
                await ShowWordsAsync(node, version);
            }
            else
            {
                var text = await Task.Run(() => _owner.ReadText(entry));
                if (version != _version)
                    return;
                Take(node, node.Name);
                if (text is null)
                    SayNote("大きすぎるか、読めないファイルです");
                else if (TimedText.IsTimedText(node.Name) && TimedText.Parse(text, node.Name) is { Count: > 0 } timed)
                    SetTimed(timed, _owner.TrackOf(node));
                else
                    SetText(text, null, null);
                await AlignAsync();
            }
        }
        finally
        {
            if (version == _version)
                IsLoading = false;
        }
    }

    /// <summary>曲の字幕・文字起こし。</summary>
    private async Task ShowWordsAsync(ContentNode track, int version)
    {
        var (words, _, onlyTranslated) = await _owner.WordsOfAsync(track);
        if (version != _version)
            return;
        Take(track, $"{track.Name} の文字");
        if (words.Count > 0)
            SetTimed(words, track);
        else
            SayNote(onlyTranslated ? "この曲に付いている字幕は、中国語か韓国語です（「台本」から開けます）。文字に起こすと、日本語で出せます"
                : _owner.CanTranscribe(track) ? "この曲には、字幕も文字起こしもありません"
                : track.Entry!.ZipEntry is null ? "この曲には字幕がありません" : "この曲には字幕がありません。ZIP の中の曲は、文字に起こせません", _owner.CanTranscribe(track));
        await AlignAsync();
    }

    private async Task ShowPdfAsync(ContentNode node, int version)
    {
        if (node.Entry!.ZipEntry is not null)
        {
            Take(node, node.Name);
            SayNote("ZIP の中の PDF は、ここでは表示できません");
            return;
        }
        string? problem = null;
        var pdf = await Task.Run(() =>
        {
            try
            {
                return PdfPageSource.Open(node.Entry.FullPath);
            }
            catch (ReadingException ex)
            {
                problem = ex.Message;
                return null;
            }
        });
        if (version != _version)
        {
            pdf?.Dispose();
            return;
        }
        Take(node, node.Name);
        if (pdf is null)
        {
            SayNote(problem ?? "この PDF は表示できません");
            return;
        }
        (_pdf, HasPdf) = (pdf, true);
        var first = await Task.Run(() => Draw(pdf, 0));
        if (version != _version)
            return;
        var aspect = first is null ? 1.414 : (double)first.PixelHeight / first.PixelWidth;
        for (var i = 0; i < pdf.Pages.Count; i++)
            Pages.Add(new PdfPageItem(i + 1, aspect, index => Draw(pdf, index)));
        Kind = PaneKind.Pages;
    }

    private BitmapSource? Draw(PdfPageSource pdf, int index)
    {
        lock (_pdfGate)
        {
            if (!ReferenceEquals(_pdf, pdf))
                return null; // もう閉じた
            try
            {
                var page = pdf.RenderPage(index, 1600);
                var image = BitmapSource.Create(page.Width, page.Height, 96, 96, PixelFormats.Bgra32, null, page.Bgra, page.Width * 4);
                image.Freeze();
                return image;
            }
            catch (ReadingException)
            {
                return null;
            }
        }
    }

    /// <summary>前のものを片付けて、node を出す用意をする。</summary>
    private void Take(ContentNode node, string title)
    {
        ClearText();
        ClosePdf();
        (Node, Title, Image, ImagePlace, Note, OffersTranscribe, IsPdfText) = (node, title, null, "", "", false, false);
    }

    private void SayNote(string note, bool offersTranscribe = false)
    {
        (Note, OffersTranscribe) = (note, offersTranscribe);
        Kind = PaneKind.Note;
    }

    private void ClearText()
    {
        (Lines, Starts, Track, _hasOwnTimes, _folded, VisibleFrom) = ([], [], null, false, null, 0);
        (CanFollow, FollowProblem, CurrentLine) = (false, "", -1);
        IsFinding = false;
        Query = "";
        Text = "";
    }

    private void ClosePdf()
    {
        Pages.Clear();
        HasPdf = false;
        if (_pdf is not { } pdf)
            return;
        _pdf = null;
        _ = Task.Run(() =>
        {
            lock (_pdfGate) // 描いている途中なら、終わってから閉じる
                pdf.Dispose();
        });
    }

    private void SetTimed(IReadOnlyList<TimedLine> lines, ContentNode? track) =>
        SetText(string.Join('\n', lines.Select(l => $"{PlayerViewModel.Clock(l.StartMs / 1000.0)}　{l.Text.ReplaceLineEndings(" ")}")), [.. lines.Select(l => (int?)l.StartMs)], track);

    private void SetText(string text, IReadOnlyList<int?>? starts, ContentNode? track)
    {
        ClearText();
        var plain = text.ReplaceLineEndings("\n");
        Lines = plain.Split('\n');
        (Starts, _hasOwnTimes, Track) = (starts ?? [], starts is not null, track);
        Text = plain;
        Kind = PaneKind.Text;
    }

    /// <summary>再生中の曲に、行の時刻を合わせ直す（開いた・曲が変わった・文字に起こし終えた）。</summary>
    internal async Task AlignAsync()
    {
        if (!IsText || Lines.Count == 0)
            return;
        var (lines, current) = (Lines, _owner.CurrentTrack);
        if (_hasOwnTimes)
        {
            CanFollow = current is not null && ReferenceEquals(Track, current);
            Follow(_owner.PlayingSeconds);
            return;
        }
        (Starts, CanFollow, FollowProblem, OffersTranscribe, CurrentLine) = ([], false, "", false, -1);
        if (current is null)
            return;
        var words = (await _owner.WordsOfAsync(current)).Lines;
        var match = words.Count == 0 ? null : await Task.Run(() => ScriptAlign.Match(lines, words));
        if (!ReferenceEquals(lines, Lines) || !ReferenceEquals(current, _owner.CurrentTrack))
            return; // その間に、ほかの文を開いた・次の曲へ進んだ
        if (match is { IsGood: true })
        {
            (Starts, CanFollow) = (match.Starts, true);
            Follow(_owner.PlayingSeconds);
        }
        else
        {
            FollowProblem = match is not null ? "今の曲の言葉と合わないので、再生に合わせて送れません" : "今の曲に字幕も文字起こしもないので、再生に合わせて送れません";
            OffersTranscribe = match is null && _owner.CanTranscribe(current);
        }
    }
}
