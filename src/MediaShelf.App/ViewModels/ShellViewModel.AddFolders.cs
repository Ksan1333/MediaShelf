using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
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
    internal static IReadOnlyList<MediaKind> KindsIn(string folder) => ReadContents(folder).Kinds;

    /// <summary>種類ごとに覚える名前の数の上限（名前の形を比べるのに使う。ADR 0021）。</summary>
    private const int NameSampleLimit = 500;

    /// <summary>フォルダーの中身: 合う開き方（多い順）と、開き方ごとのファイルの名前（名前の形で入れるメディアを選ぶ。ADR 0021）。</summary>
    internal static (IReadOnlyList<MediaKind> Kinds, IReadOnlyDictionary<MediaKind, List<string>> Names) ReadContents(string folder)
    {
        var names = new Dictionary<MediaKind, List<string>>();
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
                if (kind is { } named)
                {
                    if (!names.TryGetValue(named, out var list))
                        names[named] = list = [];
                    if (list.Count < NameSampleLimit)
                        list.Add(file.Name);
                }
                if (kind is { } known && known != MediaKind.Game)
                    sizes[known] = sizes.GetValueOrDefault(known) + size;
                else
                    other += size; // ゲームのデータ（exe のほかに、種類の分からない大きなファイルがある）
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ([], names);
        }
        var total = sizes.Values.Sum();
        if (hasGame && other >= total)
            return ([MediaKind.Game], names);
        return ([.. sizes.Where(s => s.Value >= total * KindShare).OrderByDescending(s => s.Value).Select(s => s.Key)], names);
    }

    /// <summary>
    /// 入れるメディアを選ぶ（ADR 0021）。同じ開き方の出しているメディアが 2 つ以上あれば、今それぞれに入っている作品の名前の形に
    /// いちばん似ているほうに入れる（例: 「[サークル (作者)] 題」の並ぶフォルダーは同人誌、品番の並ぶフォルダーは AV）。
    /// 決めきれなければ利用者に選んでもらう（やめたら null）。どれかのメディアにもう入っているフォルダーなら、そのメディア。
    /// </summary>
    private async Task<MediaDefinition?> ChooseMediaForAsync(string path, MediaKind kind, IReadOnlyList<string> names)
    {
        var siblings = _matchers.Where(m => m.Media is { Hidden: false, BuiltinKey: not BuiltinMedia.Fan } media && media.OpenAs == kind && media.Folders.Count > 0).ToList();
        if (siblings.FirstOrDefault(m => m.Media.Folders.Select(FullPathOfMediaFolder).OfType<string>().Any(f => IsSameOrInside(path, f))) is { } holder)
            return holder.Media;
        if (siblings.Count < 2 || NameSignature.Profile(names) is not { } folder)
            return MediaForKind(kind);
        var works = _allWorks;
        var profiles = await Task.Run(() => siblings
            .Select(m => (m.Media, Profile: NameSignature.Profile(works.Where(w => w.Kind == kind && m.Contains(w)).Select(w => Path.GetFileName(w.SourcePath.TrimEnd('\\', '/'))))))
            .Where(p => p.Profile is not null)
            .Select(p => (p.Media, p.Profile!))
            .ToList());
        if (profiles.Count < 2)
            return MediaForKind(kind);
        if (NameSignature.Closest(folder, profiles) is { } closest)
            return closest;
        var options = profiles.Select(p => p.Media.Name).ToList();
        var picked = _dialogs.Choose($"「{NameOfFolder(path)}」をどこに入れますか",
            "名前の形からは、どちらのメディアに近いか決めきれませんでした。選んだメディアに入れます（ファイルは動かしません）。",
            options, MediaForKind(kind)?.Name is { } usual && options.Contains(usual) ? usual : options[0], "入れる");
        return profiles.FirstOrDefault(p => p.Media.Name == picked).Media;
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
        IReadOnlyList<(string Path, IReadOnlyList<MediaKind> Kinds, IReadOnlyDictionary<MediaKind, List<string>> Names)> found;
        using (BeginLoading("フォルダーの中身を調べています…"))
            found = await Task.Run(() => folders.Select(f => ReadContents(f) is var c ? (f, c.Kinds, c.Names) : default).ToList());

        var unknown = found.Where(f => f.Kinds.Count == 0).Select(f => NameOfFolder(f.Path)).ToList();
        var done = new List<string>();
        var already = new List<string>();
        var skipped = new List<string>();
        var picks = new List<(string Path, string? Media)>();
        foreach (var (path, kinds, names) in found)
        {
            foreach (var kind in kinds)
            {
                var media = await ChooseMediaForAsync(path, kind, names.TryGetValue(kind, out var list) ? list : []);
                if (media is null && MediaForKind(kind) is not null)
                    skipped.Add(NameOfFolder(path)); // 選ぶのをやめた
                picks.Add((path, media?.Id));
            }
        }
        foreach (var group in picks.Where(f => f.Media is not null).GroupBy(f => f.Media!))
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
        if (skipped.Count > 0)
            said.Add($"{string.Join("・", skipped.Distinct().Select(a => $"「{a}」"))}は入れませんでした");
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

    /// <summary>「ほかのメディアにまとめる…」: 自分で足したメディアで、同じ開き方のメディアがほかにあるとき（ADR 0021）。</summary>
    public bool CardCanMergeMedia => ShowMediaTree && MenuMedia is { Media: { IsBuiltin: false } media } && MergeTargetsOf(media).Count > 0;

    private List<MediaDefinition> MergeTargetsOf(MediaDefinition media) =>
        [.. _media.Where(m => m.Id != media.Id && m.OpenAs == media.OpenAs && m.BuiltinKey != BuiltinMedia.Fan)];

    private static readonly System.Text.RegularExpressions.Regex AdultName =
        new("エロ|成人|R-?18|18禁|アダルト|hentai|adult", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal const string MergeAsAdult = "R18 にする（成人向けで分けていた）";
    internal const string MergeKeepAge = "変えない";

    /// <summary>
    /// 2026-12-18 ユーザー回答「成人向けは年齢区分にまとめていい」（ADR 0021）: メディアを、同じ開き方のほかのメディアにまとめる。
    /// 対象フォルダーと除外するフォルダーをまとめる先に移し、元のメディアを消す。R18 にするなら、移すフォルダーの既定の年齢区分を R18 にする
    /// （フォルダーに自分で年齢区分を付けていれば変えない）。まとめ方はフォルダーに付いているので、作品の単位は変わらない。ファイルには触れない。
    /// </summary>
    [RelayCommand]
    private async Task MergeCardMediaAsync(object? card)
    {
        if (_media.FirstOrDefault(m => m.Id == MediaIdOf(card)) is not { IsBuiltin: false } source || MergeTargetsOf(source) is not { Count: > 0 } targets)
            return;
        var names = targets.Select(t => t.Name).ToList();
        if (_dialogs.Choose($"「{source.Name}」をどのメディアにまとめますか",
                $"「{source.Name}」の対象フォルダーを選んだメディアに移し、「{source.Name}」を消します。作品・ファイル・タグはそのままです。",
                names, names[0], "次へ") is not { } targetName || targets.FirstOrDefault(t => t.Name == targetName) is not { } target)
            return;
        var age = _dialogs.Choose($"「{source.Name}」の作品の年齢区分",
            $"成人向けで分けていたなら、R18 にすると「{target.Name}」の中で年齢区分で絞り込めます（フォルダーの既定の年齢区分にします。自分で付けた年齢区分は変えません）。",
            [MergeAsAdult, MergeKeepAge], AdultName.IsMatch(source.Name) ? MergeAsAdult : MergeKeepAge, "決める");
        if (age is null)
            return;
        var details = new List<string> { $"対象フォルダー {source.Folders.Count} 個を「{target.Name}」に移します" };
        if (age == MergeAsAdult)
            details.Add("移すフォルダーの既定の年齢区分を R18 にします");
        if (target.MergeVolumes && !source.MergeVolumes)
            details.Add($"「{target.Name}」は巻をフォルダーにまとめるので、移したフォルダーでも次の走査から巻をまとめます（元の書庫はごみ箱へ）");
        details.Add($"「{source.Name}」は左の一覧から消えます（覚えた表示も消えます）");
        if (!_dialogs.Confirm($"「{source.Name}」を「{target.Name}」にまとめる", "ファイルは動かしません。", details, "まとめる"))
            return;

        var folders = target.Folders.Concat(source.Folders).Distinct().ToList();
        var excluded = target.ExcludedFolders.Concat(source.ExcludedFolders).Distinct().ToList();
        if (!await SaveMediaAsync(target.Id, ToRequest(target) with { Folders = folders, ExcludedFolders = excluded }))
            return;
        if (age == MergeAsAdult)
        {
            await Task.Run(() =>
            {
                var policies = _library.GetFolderPolicies();
                foreach (var folder in source.Folders)
                {
                    var own = policies.Own(folder.RootId, folder.RelativePath) ?? new FolderSetting(folder.RootId, folder.RelativePath, null, null);
                    if (own.AgeRating is null)
                        _library.SetFolderSetting(own with { AgeRating = AgeRating.R18 });
                }
            });
        }
        await Task.Run(() =>
        {
            _library.ReplaceMediaInRules(source.Id, target.Id);
            _library.DeleteMediaDefinition(source.Id);
        });
        MoveMediaPlaces(source.Id, target.Id);
        if (_mediaViews.Remove(source.Id))
            SaveSettings();
        ReloadMedia();
        await ReloadAsync();
        StatusText = $"「{source.Name}」を「{target.Name}」にまとめました" + (age == MergeAsAdult ? "（R18 にしました。絞り込みの年齢区分で分けられます）" : "") + "。ファイルには触れていません";
    }

    /// <summary>メディアの対象フォルダーが、どれも R18（フォルダーの既定）。</summary>
    private bool IsAdultMedia(MediaDefinition media) =>
        media.Folders.Count > 0 && media.Folders.All(f => _policies.Resolve(f.RootId, f.RelativePath).AgeRating == AgeRating.R18);

    /// <summary>「このメディアを R18 にする」「R18 をやめる」: 対象フォルダーのあるメディア。</summary>
    public bool CardCanMarkMediaAdult => ShowMediaTree && MenuMedia is { Media.Folders.Count: > 0 };

    public string CardMediaAdultText => MenuMedia is { } row && IsAdultMedia(row.Media) ? "このメディアの R18 をやめる" : "このメディアを R18 にする";

    /// <summary>
    /// 2026-12-21 ユーザー「メディア自体をエロ扱いするっていうのもありかも」: メディアの対象フォルダーの既定の年齢区分を R18 にする（もう一度押すと外す）。
    /// 作品の札・絞り込みと、文字起こしの R18 の書き方（AdultSpeech）がそのメディアの作品に効く。作品に自分で付けた年齢区分とファイルは変えない。
    /// </summary>
    [RelayCommand]
    private async Task ToggleCardMediaAdultAsync(object? card)
    {
        if (_media.FirstOrDefault(m => m.Id == MediaIdOf(card)) is not { Folders.Count: > 0 } media)
            return;
        var adult = !IsAdultMedia(media);
        if (!_dialogs.Confirm(adult ? $"「{media.Name}」を R18 にする" : $"「{media.Name}」の R18 をやめる",
                "対象フォルダーの既定の年齢区分を変えます。作品に自分で付けた年齢区分と、ファイルはそのままです。",
                adult
                    ? [$"対象フォルダー {media.Folders.Count:N0} 個の既定の年齢区分を R18 にします", "カードに R18 の札が出て、年齢区分で絞り込めます", "文字起こしで、エロい言葉と喘ぎ声を拾い、♡ を付けます"]
                    : [$"対象フォルダー {media.Folders.Count:N0} 個の既定の年齢区分（R18）を外します"],
                adult ? "R18 にする" : "やめる"))
            return;
        await Task.Run(() =>
        {
            var policies = _library.GetFolderPolicies();
            foreach (var folder in media.Folders)
            {
                var own = policies.Own(folder.RootId, folder.RelativePath) ?? new FolderSetting(folder.RootId, folder.RelativePath, null, null);
                if (adult && own.AgeRating != AgeRating.R18)
                    _library.SetFolderSetting(own with { AgeRating = AgeRating.R18 });
                else if (!adult && own.AgeRating == AgeRating.R18)
                    _library.SetFolderSetting(own with { AgeRating = null });
            }
        });
        await ReloadAsync();
        StatusText = adult ? $"「{media.Name}」を R18 にしました。文字起こしは、これから起こすもの・起こし直すものに効きます" : $"「{media.Name}」の R18 をやめました";
    }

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
