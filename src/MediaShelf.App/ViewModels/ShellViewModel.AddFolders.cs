using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- フォルダーを選ぶだけで読み込む・設定に行かずにメディア別の画面で済ませる（2026-12-17）----
// ユーザー希望「できればユーザーにメディアの存在をあまり意識させたくないというか、わざわざ設定画面に行かなくてもできるようにしたい」。
// - 「フォルダーを追加…」: 中のファイルを見て、動画なら動画のメディア、画像なら画像のメディアに入れる（ファイルは動かさない）。
//   いろいろ入っていれば、それぞれのメディアに入れる（メディアは拡張子で分けるので、混ざらない）。
// - 並べる位置・隠す・消す・置き場所は、メディア別の右クリックから。設定の「メディア」は、まとめて見たいときのために残す。
public sealed partial class ShellViewModel
{
    /// <summary>中身を見るときに数えるファイルの数の上限（大きなフォルダーでも待たせない）。</summary>
    private const int KindSampleLimit = 5000;

    /// <summary>中身のこの割合より少ない種類は、おまけ（表紙の画像・特典の動画など）とみなす。</summary>
    private const double KindShare = 0.2;

    /// <summary>
    /// フォルダーの中身から、合うメディアの開き方を決める（多い順。作品になるファイルがなければ空）。
    /// 数ではなく大きさで比べる（動画の横の小さな絵・音声の横の表紙に引きずられないように）。ファイルの中は読まない。
    /// </summary>
    internal static IReadOnlyList<MediaKind> KindsIn(string folder)
    {
        var sizes = new Dictionary<MediaKind, long>();
        long other = 0;
        var hasGame = false;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 8 };
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options).Take(KindSampleLimit))
            {
                MediaKind? kind = FileClassifier.Classify(file.Name) switch
                {
                    FileCategory.Video => MediaKind.Video,
                    FileCategory.Audio => MediaKind.Audio,
                    FileCategory.Image => MediaKind.Image,
                    FileCategory.Archive or FileCategory.Pdf => MediaKind.Manga,
                    FileCategory.Executable or FileCategory.Flash => MediaKind.Game,
                    _ => null,
                };
                var size = file.Length + 1; // 空のファイルも 1 つとして数える
                if (kind == MediaKind.Game)
                    hasGame = true;
                if (kind is { } known && known != MediaKind.Game)
                    sizes[known] = sizes.GetValueOrDefault(known) + size;
                else
                    other += size; // ゲームのデータ（exe のほかに、種類の分からない大きなファイルがある）
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        var total = sizes.Values.Sum();
        if (hasGame && other >= total)
            return [MediaKind.Game];
        return [.. sizes.Where(s => s.Value >= total * KindShare).OrderByDescending(s => s.Value).Select(s => s.Key)];
    }

    /// <summary>その開き方のメディア: 出していてフォルダーのあるものが先、次に基本のメディア。出しているものがなければ、隠している基本のメディア。</summary>
    private MediaDefinition? MediaForKind(MediaKind kind) =>
        _media.Where(m => m.OpenAs == kind && m.BuiltinKey != BuiltinMedia.Fan && (!m.Hidden || m.IsBuiltin))
            .OrderBy(m => m.Hidden).ThenBy(m => m.Folders.Count == 0).ThenBy(m => !m.IsBuiltin)
            .FirstOrDefault();

    /// <summary>「フォルダーを追加…」: 選んだフォルダーを、中身に合うメディアに入れて読み込む。</summary>
    [RelayCommand(CanExecute = nameof(CanAddRoot))]
    private async Task AddFoldersAsync()
    {
        if (_dialogs.PickFolders("追加するフォルダーを選ぶ（中身を見て、動画・画像などに自動で分けます）") is { Count: > 0 } folders)
            await AddFoldersAsync(folders);
    }

    internal async Task AddFoldersAsync(IReadOnlyList<string> folders)
    {
        IReadOnlyList<(string Path, IReadOnlyList<MediaKind> Kinds)> found;
        using (BeginLoading("フォルダーの中身を調べています…"))
            found = await Task.Run(() => folders.Select(f => (f, KindsIn(f))).ToList());

        var unknown = found.Where(f => f.Kinds.Count == 0).Select(f => NameOfFolder(f.Path)).ToList();
        var done = new List<string>();
        var already = new List<string>();
        foreach (var group in found.SelectMany(f => f.Kinds.Select(k => (f.Path, Media: MediaForKind(k)?.Id))).Where(f => f.Media is not null).GroupBy(f => f.Media!))
        {
            // 前の回の保存で登録がまとめ直されていることがあるので、毎回今のメディアと場所で比べる
            if (_media.FirstOrDefault(m => m.Id == group.Key) is not { } media)
                continue;
            var fresh = new List<MediaFolder>();
            foreach (var path in group.Select(g => g.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (media.Folders.Select(FullPathOfMediaFolder).OfType<string>().Any(f => IsSameOrInside(path, f)))
                    already.Add(NameOfFolder(path));
                else if (ToPickedMediaFolder(path) is { } folder)
                    fresh.Add(folder);
            }
            if (fresh.Count == 0)
                continue;
            if (media.Hidden)
                SetMediaShown(media.Id, true);
            if (await SaveMediaAsync(media.Id, ToRequest(media) with { Folders = [.. media.Folders, .. fresh], ExcludedFolders = null }))
                done.Add(media.Name);
        }
        var said = new List<string>();
        if (done.Count > 0)
            said.Add($"追加したフォルダーは、{string.Join("・", done.Select(d => $"「{d}」"))}に並びます（ファイルは動かしていません）");
        if (already.Count > 0)
            said.Add($"{string.Join("・", already.Distinct().Select(a => $"「{a}」"))}はもう入っています");
        if (unknown.Count > 0)
            said.Add($"{string.Join("・", unknown.Select(u => $"「{u}」"))}には、動画・画像・音声・本・ゲームが見つかりませんでした");
        if (said.Count > 0)
            StatusText = string.Join("。", said);
    }

    private static string NameOfFolder(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    /// <summary>作品がまだ 1 つもない（空の画面に「フォルダーを追加…」を出す）。</summary>
    public bool ShowAddFolders => ShowEmpty && _allWorks.Count == 0;

    // ---- メディア別の右クリック

    private MediaRow? MenuMedia => CardIsMedia && _menuCard is GroupCard { MediaId: { } id } ? MediaRows.FirstOrDefault(r => r.Media.Id == id) : null;

    /// <summary>「並べる位置」を出す（新着の整理のカードでは出さない。2 つ以上並んでいるとき）。</summary>
    public bool CardCanArrangeMedia => ShowMediaTree && CardIsMedia && _media.Count(m => !m.Hidden) > 1;

    public bool CardCanHideMedia => ShowMediaTree && MenuMedia is { CanHide: true };

    public bool CardCanDeleteMedia => ShowMediaTree && MenuMedia is { ShowsDelete: true };

    /// <summary>メディア別から隠したメディア（背景の右クリックの「隠したメディアを出す」）。</summary>
    public IReadOnlyList<MediaRow> HiddenMediaRows => [.. MediaRows.Where(r => !r.IsShown)];

    public bool BackgroundHasHiddenMedia => ShowMediaTree && MediaRows.Any(r => !r.IsShown);

    /// <summary>背景の右クリックの「メディアの設定」（作品がまだなく、カードの出ないメディアも選べる）。</summary>
    [RelayCommand]
    private Task EditMediaRowAsync(MediaRow? row) => EditMediaInDialogAsync(row?.Media.Id);

    [RelayCommand]
    private void HideCardMedia(object? card)
    {
        if (MediaIdOf(card) is { } id)
            SetMediaShown(id, false);
    }

    [RelayCommand]
    private Task DeleteCardMediaAsync(object? card) => DeleteMedia(MediaRows.FirstOrDefault(r => r.Media.Id == MediaIdOf(card)));

    [RelayCommand]
    private void ShowHiddenMedia(MediaRow? row)
    {
        if (row is not null)
            SetMediaShown(row.Media.Id, true);
    }

    [RelayCommand]
    private void MoveCardMediaFirst(object? card) => MoveShownMedia(MediaIdOf(card), int.MinValue);

    [RelayCommand]
    private void MoveCardMediaBack(object? card) => MoveShownMedia(MediaIdOf(card), -1);

    [RelayCommand]
    private void MoveCardMediaOn(object? card) => MoveShownMedia(MediaIdOf(card), 1);

    [RelayCommand]
    private void MoveCardMediaLast(object? card) => MoveShownMedia(MediaIdOf(card), int.MaxValue);

    private string? MediaIdOf(object? card) => (card as GroupCard ?? _menuCard as GroupCard)?.MediaId;

    /// <summary>見えている並びの中で動かす（隠したメディアは飛ばす）。</summary>
    private void MoveShownMedia(string? id, int step)
    {
        var shown = _media.Where(m => !m.Hidden).Select(m => m.Id).ToList();
        if (id is null || shown.IndexOf(id) is not (>= 0 and var from))
            return;
        var to = (int)Math.Clamp((long)from + step, 0, shown.Count - 1);
        if (to != from)
            MoveMediaTo(id, _media.ToList().FindIndex(m => m.Id == shown[to]));
    }
}
