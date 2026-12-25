using System.Windows.Input;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>作品を読めない理由（AI のモデルが入っていないなど）。</summary>
/// <param name="ActionLabel">押すと直せるなら、ボタンの字。</param>
public sealed record SplitBlock(string Text, string? ActionLabel = null, ICommand? Action = null);

/// <summary>作品を読んでいる間の様子。</summary>
/// <param name="SecondsLeft">残りの見込み。</param>
/// <param name="Rest">待っているか休んでいる理由（動いていれば null）。</param>
public sealed record SplitProgress(int Done, int Total, double SecondsLeft, string? Rest);

/// <summary>種類をさらに分けるために、作品を読む所。読んだことは覚え、次からは増えた分だけを読む。画面のスレッドから使う。</summary>
public interface ISplitReader : ISplitSource
{
    /// <summary>この基準を出すか（切ってある機能の AI だけで分けるものは出さない）。</summary>
    bool Offers(SplitBy by);

    /// <summary>前に読んで覚えたことを出してくる（作品の一覧が変わったとき）。</summary>
    Task LoadAsync(IReadOnlyList<WorkSummary> works);

    /// <summary>作品を読まずに分かる分を入れる（重複を探したときの大きさ・「意味で探す」で見た画像）。</summary>
    Task FillAsync(Trait trait, IReadOnlyList<WorkSummary> works);

    /// <summary>読めない理由（読めるなら null）。</summary>
    SplitBlock? BlockOf(Trait trait);

    /// <summary>1 つ読むのにかかる見込み（秒）。</summary>
    double SecondsOf(Trait trait, MediaKind kind);

    /// <summary>裏で読む。もう読んでいれば、あとに足す。</summary>
    /// <returns>読み終わったら true、途中で止まったら false。</returns>
    Task<bool> ReadAsync(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due);

    /// <summary>まだ読んでいない分を、読むのをやめる（基準をやめたとき）。</summary>
    void Drop(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due);

    void Stop();

    /// <summary>読んでいる間の様子（読んでいなければ null）。</summary>
    SplitProgress? Progress { get; }

    /// <summary>進んだか、読めるようになった（画面のスレッドで知らせる）。</summary>
    event Action? Changed;
}
