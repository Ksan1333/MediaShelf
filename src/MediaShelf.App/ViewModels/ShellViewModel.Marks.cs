using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

/// <summary>絞り込みの「文字起こし」。</summary>
public enum SpeechFilter
{
    All,

    /// <summary>起こしたものだけ。</summary>
    Done,

    /// <summary>まだ起こしていない動画と音声だけ。</summary>
    NotDone,
}

// ---- カードの印：切り取ったもの・文字に起こしたもの（2026-12-21）----
// ユーザー「切り取った時、サムネが半透明になってほしい」: エクスプローラーと同じく、切り取ってクリップボードにあるものの絵を半透明にする。
// ユーザー「文字起こしってどういう順番で…既にされてるやつがどれか分からない」「なおしてほしい」: 起こした動画と音声のカードに「文字」、
// 起こしている間は「起こし中」の札を出し、絞り込みに「文字起こし：起こしたもの／まだのもの」を足した。
public sealed partial class ShellViewModel
{
    private ItemMarks _marks = ItemMarks.None;

    /// <summary>見本の印を出している（DB から読み直さない）。</summary>
    private bool _demoMarks;

    /// <summary>作品の印のキー（ルートがどこにあるか分からなければ null）。</summary>
    private static string? MarkKeyOf(WorkSummary work, IReadOnlyDictionary<string, string> rootPaths) =>
        IsLoose(work) ? CatalogStore.PathKey(work.SourcePath)
        : rootPaths.TryGetValue(work.RootId, out var root) ? CatalogStore.PathKey(Path.Combine(root, work.SourcePath))
        : null;

    private IReadOnlyDictionary<string, string> RootPaths() =>
        _roots.Where(r => r.CurrentPath is { Length: > 0 }).GroupBy(r => r.Root.Id).ToDictionary(g => g.Key, g => g.First().CurrentPath!, StringComparer.Ordinal);

    private static bool IsSpeechKind(WorkSummary work) => work.Kind is MediaKind.Video or MediaKind.Audio;

    /// <summary>一覧に出す項目に、今の印を付ける。</summary>
    private void ApplyMarks(IEnumerable<GalleryItem> items)
    {
        var marks = _marks;
        var speech = marks.HasSpeech && IsFeatureOn(Feature.Transcripts);
        IReadOnlyDictionary<string, string>? rootPaths = null;
        foreach (var item in items)
        {
            switch (item)
            {
                case WorkRow row:
                    var needsSpeech = speech && IsSpeechKind(row.Work);
                    if (!marks.HasCut && !needsSpeech && !row.IsCut && row.Speech == SpeechMark.None)
                        continue; // 印がないものは、パスも求めない（24 万件の一覧でも止めない）
                    var key = row.MarkKey ??= MarkKeyOf(row.Work, rootPaths ??= RootPaths());
                    row.IsCut = marks.IsCut(key);
                    row.Speech = needsSpeech ? marks.SpeechOf(key, row.Work.Unit != WorkUnit.File) : SpeechMark.None;
                    break;
                case FolderItem folder:
                    if (!marks.HasCut && !folder.IsCut)
                        continue;
                    folder.MarkKey ??= folder.Location is { IsDisk: true, Path.Length: > 0 } location ? CatalogStore.PathKey(location.Path) : null;
                    folder.IsCut = marks.IsCut(folder.MarkKey);
                    break;
            }
        }
    }

    private void ApplyMarks() => ApplyMarks(Items.Concat(Works));

    partial void OnWorksChanged(IReadOnlyList<WorkRow> value) => ApplyMarks(value);

    private void SetMarks(ItemMarks marks)
    {
        _marks = marks;
        ApplyMarks();
    }

    /// <summary>見本（--render-snapshot --item-marks）: 動画と音声を名前の順に「文字」「起こし中」「切り取った」の順で繰り返す。</summary>
    internal void ShowDemoMarks()
    {
        _features = _features.With(Feature.Transcripts, true); // 見本だけ（一緒に要る機能を聞かない）
        _demoMarks = true; // あとで機能を入れても、DB から読み直して見本を消さない
        var rootPaths = RootPaths();
        var keys = _allWorks.Where(IsSpeechKind).Select(w => MarkKeyOf(w, rootPaths)).OfType<string>().Order(StringComparer.Ordinal).ToList();
        SetMarks(new ItemMarks(keys.Where((_, i) => i % 3 == 2), keys.Where((_, i) => i % 3 == 0), keys.Where((_, i) => i % 3 == 1)));
    }

    // ---- 切り取り ----

    /// <summary>切り取ったものを覚える（コピーしたとき・貼り終えたときは空）。</summary>
    private void MarkCut(IReadOnlyList<string> paths) => SetMarks(_marks.WithCut(paths.Select(CatalogStore.PathKey)));

    /// <summary>窓に戻ったとき: クリップボードが替わっていれば（ほかのアプリでコピーした）、半透明を戻す。</summary>
    public void CheckCutStillOnClipboard()
    {
        if (!_marks.HasCut)
            return;
        var content = FileClipboard.GetFiles();
        if (content is not { Cut: true } || !content.Paths.Select(CatalogStore.PathKey).ToHashSet(StringComparer.Ordinal).SetEquals(_marks.Cut))
            MarkCut([]);
    }

    // ---- 文字起こし ----

    /// <summary>起こしてある動画と音声を読み直す（起動したとき・まとめて起こし終えたとき）。</summary>
    private async Task LoadSpeechMarksAsync()
    {
        if (!IsFeatureOn(Feature.Transcripts) || _demoMarks)
            return;
        try
        {
            var spoken = await Task.Run(_library.TranscribedKeys);
            SetMarks(_marks.WithSpeech(spoken, _transcribing.Select(CatalogStore.PathKey)));
        }
        catch (Exception ex) when (ex is DbException or IOException)
        {
            CrashLog.Write($"文字起こしの印を読めなかった: {ex.Message}");
        }
        if (SpeechFilter != SpeechFilter.All)
            ApplyFilter();
    }

    /// <summary>起こしている・待っているファイルが変わった。done は起こし終えたファイル。</summary>
    private void MarkSpeech(string? done = null)
    {
        var spoken = done is null ? _marks.Spoken : _marks.Spoken.Append(CatalogStore.PathKey(done));
        SetMarks(_marks.WithSpeech(spoken, _transcribing.Select(CatalogStore.PathKey)));
    }

    // ---- 絞り込みの「文字起こし」 ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpeechFiltered), nameof(SpeechFilterLabel), nameof(IsSpeechFilterDone), nameof(IsSpeechFilterNotDone))]
    public partial SpeechFilter SpeechFilter { get; set; }

    public bool IsSpeechFiltered => SpeechFilter != SpeechFilter.All;

    public string SpeechFilterLabel => SpeechFilter switch
    {
        SpeechFilter.Done => "文字起こし: 起こしたもの",
        SpeechFilter.NotDone => "文字起こし: まだのもの",
        _ => "",
    };

    /// <summary>メニューのチェック（押すと入れる・もう一度押すと外す）。</summary>
    public bool IsSpeechFilterDone
    {
        get => SpeechFilter == SpeechFilter.Done;
        set => SpeechFilter = value ? SpeechFilter.Done : SpeechFilter == SpeechFilter.Done ? SpeechFilter.All : SpeechFilter;
    }

    public bool IsSpeechFilterNotDone
    {
        get => SpeechFilter == SpeechFilter.NotDone;
        set => SpeechFilter = value ? SpeechFilter.NotDone : SpeechFilter == SpeechFilter.NotDone ? SpeechFilter.All : SpeechFilter;
    }

    /// <summary>メニューに「文字起こし」を出すか（機能を入れているときだけ）。</summary>
    public bool CanFilterSpeech => IsFeatureOn(Feature.Transcripts);

    partial void OnSpeechFilterChanged(SpeechFilter value) => OnFiltersChanged();

    [RelayCommand]
    private void ClearSpeechFilter() => SpeechFilter = SpeechFilter.All;

    /// <summary>作品が「文字起こし」の絞り込みに合うか（裏のスレッドでも呼ぶ。印は作ったときのもの）。</summary>
    private Func<WorkSummary, bool>? MakeSpeechFilter()
    {
        if (SpeechFilter == SpeechFilter.All)
            return null;
        var (wanted, marks, rootPaths) = (SpeechFilter, _marks, RootPaths());
        return work =>
        {
            if (!IsSpeechKind(work))
                return false;
            var done = marks.SpeechOf(MarkKeyOf(work, rootPaths), work.Unit != WorkUnit.File) == SpeechMark.Done;
            return wanted == SpeechFilter.Done ? done : !done;
        };
    }
}
