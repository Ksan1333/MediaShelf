using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>登録したフォルダー（ルート）の行・追加・解除と、すべての走査。</summary>
public sealed partial class ShellViewModel
{
    public ObservableCollection<RootRow> Roots { get; } = [];

    /// <summary>ルートが 1 つもない（設定の「ルート」に案内を出す）。</summary>
    /// <summary>
    /// 走査するフォルダーがない（設定の「まだフォルダーがありません」）。2026-11-22: 裏の登録（ルート）ではなく、メディアの対象フォルダーで見る
    /// （R18 にするためだけに裏で登録したフォルダーしかなければ、まだフォルダーはない）。
    /// </summary>
    public bool HasNoRoots => !_media.Any(m => m.Folders.Count > 0);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRescanMedia))]
    [NotifyCanExecuteChangedFor(nameof(AddRootCommand), nameof(AddFoldersCommand), nameof(RemoveRootCommand), nameof(RenameCommand), nameof(DeleteCommand))]
    public partial bool IsScanning { get; private set; }

    /// <summary>
    /// 設定の「ルート」の行（作品の数・つながっているか）を、今のルートと作品の一覧で作り直す。
    /// counts は裏で数えたルートごとの作品の数（なければここで数える。27 万件で約 0.03 秒）。
    /// </summary>
    private void RefreshRootRows(IReadOnlyDictionary<string, int>? counts = null)
    {
        Roots.Clear();
        counts ??= CountByRoot(_allWorks);
        foreach (var root in _roots)
        {
            Roots.Add(new RootRow(root.Root.DisplayName, root.CurrentPath ?? "", counts.GetValueOrDefault(root.Root.Id), root.State switch
            {
                RootState.Offline => "オフライン",
                RootState.Missing => "見つからない",
                _ => "",
            }, root.Root.Id));
        }
    }

    /// <summary>ルートごとの作品の数。</summary>
    private static Dictionary<string, int> CountByRoot(IEnumerable<WorkSummary> works)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var work in works)
            counts[work.RootId] = counts.GetValueOrDefault(work.RootId) + 1;
        return counts;
    }

    private string? RootPathOf(WorkRow row) => RootPathOf(row.Work);

    private string? RootPathOf(WorkSummary work) =>
        _roots.FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    [RelayCommand(CanExecute = nameof(CanAddRoot))]
    private async Task AddRootAsync()
    {
        // 2026-11-21 ユーザー希望「フォルダを足す画面で複数フォルダを選びたい」: 選んだものを順に登録し、新しく足した分をまとめて走査する
        var folders = _dialogs.PickFolders("ライブラリに追加するフォルダー");
        var added = new List<string>();
        var already = new List<string>();
        foreach (var folder in folders)
        {
            // v0.62.0: 重なるフォルダーは断らずに 1 つの登録にまとめる（中なら何もしない）。基本メディアにも出す
            if (await RegisterFolderAsync(folder, addToBuiltinMedia: true) is not { Root: { } root } result)
                continue;
            if (!result.IsNew)
                already.Add(folder);
            else if (!added.Contains(root.Id))
                added.Add(root.Id);
        }
        if (added.Count == 0)
        {
            if (already.Count > 0)
                StatusText = already.Count == 1 ? $"「{already[0]}」はもう足してあります" : $"選んだ {already.Count:N0} 個のフォルダーはもう足してあります";
            return;
        }
        await ReloadAsync();
        await ScanRootsAsync(added);
    }

    private bool CanAddRoot() => !IsScanning;

    /// <summary>
    /// 設定の「ルート」の「登録を外す…」（v0.59.0。2026-11-04 ユーザー希望「登録したルートを削除したい」）。
    /// 確かめてから、そのルートの作品とアプリの中の記録を消す。フォルダー・ファイルには触れない（もう一度追加すれば作品は走査で戻る。タグ・お気に入りは戻らない）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddRoot))]
    private async Task RemoveRootAsync(RootRow? root)
    {
        if (root is null || root.Id.Length == 0)
            return;
        await ConfirmAndRemoveRootAsync(root, $"「{root.Name}」の登録を外しますか？", "登録を外す");
    }

    /// <summary>登録の中の作品（見つからない作品は除く）。</summary>
    private async Task<IReadOnlyList<WorkSummary>> WorksOfRootAsync(string rootId) =>
        _roots.Any(r => r.Root.Id == rootId && r.State == RootState.Missing)
            ? await Task.Run(() => _library.ListWorksIn(rootId, [""]))
            : [.. _allWorks.Where(w => w.RootId == rootId)];

    /// <summary>確かめてから登録を外す（v0.59.0。v0.62.0 から使われなくなったフォルダーの確認にも使う）。外したら true。</summary>
    private async Task<bool> ConfirmAndRemoveRootAsync(RootRow root, string heading, string confirmText)
    {
        // なくなったフォルダーの作品は一覧にないので、DB から数える
        var marked = await WorksOfRootAsync(root.Id);
        var favorites = marked.Count(w => w.IsFavorite);
        var tagged = marked.Count(w => w.Tags.Count > 0);
        var details = new List<string>
        {
            $"フォルダー: {(root.Path.Length > 0 ? root.Path : root.Name)}",
            $"アプリから消えるもの: 作品 {marked.Count:N0} 件の登録" + (favorites > 0 ? $"・お気に入り {favorites:N0} 件" : "") + (tagged > 0 ? $"・タグを付けた作品 {tagged:N0} 件" : ""),
            "続きから・しおり・フォルダーの設定（扱い・年齢区分・形式）・最近使った入れる先も消えます",
            "フォルダーとファイルはそのまま残ります（消しも動かしもしません）",
        };
        if (!_dialogs.Confirm(heading,
                "もう一度足せば作品は走査で戻りますが、タグ・お気に入り・続きからは戻りません。", details, confirmText))
            return false;
        await Task.Run(() => _library.RemoveRoot(root.Id));
        // v0.81.0 から: 最近使った入れる先のうち、このフォルダーの中のものも忘れる
        ForgetRoot(root.Id);
        await ReloadAsync();
        StatusText = $"「{root.Name}」の登録を外しました（ファイルはそのままです）";
        return true;
    }

    /// <summary>
    /// 走査中に出す場所（「「@KX\1_anime・@KX\1_av」」、4 か所からは「「@KX\1_anime・@KX\1_av」ほか 5 か所」。"" はルートの名前だけ）。
    /// 2026-11-22: ルート全体の走査でも、ルートの名前ではなく実際に読むフォルダーを出す。
    /// </summary>
    public static string ScanPlaceText(string rootName, IReadOnlyList<string> folders)
    {
        var places = folders.Select(f => f.Trim('\\') is { Length: > 0 } relative ? rootName + "\\" + relative : rootName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return places.Count <= 3 ? $"「{string.Join("・", places)}」" : $"「{string.Join("・", places.Take(2))}」ほか {places.Count - 2:N0} か所";
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ScanAllAsync(CancellationToken cancellationToken)
    {
        IsScanning = true;
        _scanFinished = false;
        var scanned = new List<(RootStatus Root, IReadOnlyCollection<string> Folders)>();
        try
        {
            var only = _scanOnly;
            _scanOnly = null;
            var folders = _scanFolders; // v1.15.0: メディアの再走査はそのフォルダーだけ
            _scanFolders = null;
            var auto = _autoRefreshName; // 開いたフォルダーの自動の読み直し
            _autoRefreshName = null;
            var roots = (await Task.Run(_library.GetRoots, cancellationToken)).Where(r => only is null || only.Contains(r.Root.Id)).ToList();
            // v0.79.0: 走査の前からあった作品（新しく登録した作品だけに AI のタグを付けるため。一覧を読む前の走査でも DB から数える）。
            // 2026-11-17: ID だけを読む（前は見つからない作品を含めて、すべての作品をタグごと読んでいた）
            // 2026-11-22: ライブラリの外で AI で読んであった結果を、走査で入った作品へ移すのにも使う（登録したときの AI の設定を切っていても読む）
            var before = await Task.Run(() => AiTagWhenRegistered || _library.HasFileAiResults() ? _library.ListWorkIds() : null, cancellationToken);
            int works = 0, added = 0, missing = 0, issues = 0, skipped = 0;
            int bundled = 0, bundledVolumes = 0;
            var bundleErrors = new List<string>();
            // 2026-12-01。ADR 0015: 「巻をまとめる」を選んだメディア・フォルダーは、走査より先に、すべてのルートの巻をまとめる
            // （2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくい」: 前はルートごとに走査の直前にまとめていたので、
            // 前のルートの走査が終わるまでまとめ始めず、「走査中」しか出なかった。今は何シリーズ目か・どのまんがのどの巻か・段階・大きさを出す）
            var receiving = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 書庫を入れている途中なので、まとめなかったフォルダー
            var mergePlans = new List<(RootStatus Root, MediaShelf.Organizing.VolumeBundlePlan Plan)>();
            foreach (var root in roots.Where(r => r.State == RootState.Online))
            {
                var part = folders?.GetValueOrDefault(root.Root.Id);
                var found = await Task.Run(() => _library.PlanVolumeMerges(root, part, receiving), cancellationToken);
                mergePlans.AddRange(found.Select(plan => (root, plan)));
            }
            if (mergePlans.Count > 0)
            {
                var merged = await MergeVolumesWithProgressAsync(mergePlans, receiving, cancellationToken);
                bundled += merged.Bundles;
                bundledVolumes += merged.Volumes;
                bundleErrors.AddRange(merged.Errors);
            }
            foreach (var root in roots)
            {
                // v0.54.0: 進み具合は走査の欄に出す（AI のタグなどの進み具合と入れ替わらない）。遅れて届いた進み具合は、欄を消したあとは書かない
                var part = folders?.GetValueOrDefault(root.Root.Id);
                // 2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが走査対象になってたり」: ルート全体の走査でも、ルートの名前ではなく実際に読む場所
                // （メディアの対象フォルダー・新着の整理）を出す。読む場所のない登録（R18 にしただけのフォルダーなど）は「走査中」を出さない（ディスクも読まない）
                if (part is null && root.State != RootState.Online && !HasNoScanScope && !IsScanTargetRoot(root.Root.Id))
                    continue; // つながっていない、読む場所のない登録は「未接続」にも数えない
                var targets = part ?? await Task.Run(() => _library.ScanTargets(root), cancellationToken);
                var place = ScanPlaceText(root.Root.DisplayName, targets ?? [""]);
                var activity = part is null && targets is { Count: 0 } ? null : BeginActivity($"{place}を走査中…");
                var progress = activity is null ? null : new ThrottledProgress<int>(count => activity.Text = $"{place}を走査中… {count:N0} ファイル");
                ScanSummary? summary;
                try
                {
                    summary = await Task.Run(() => part is null ? _library.ScanRoot(root, progress, cancellationToken)
                        : _library.ScanFolders(root, part, progress, cancellationToken), cancellationToken);
                }
                finally
                {
                    if (activity is not null)
                        EndActivity(activity);
                }
                if (summary is null)
                {
                    skipped++;
                    continue;
                }
                scanned.Add((root, part ?? [""]));
                if (part is null && _pendingRescans.Remove(root.Root.Id)) // フォルダーだけの走査では、形式の変更のあとの走査の印は残す
                    SaveSettings();
                works += summary.Works;
                added += summary.Added;
                missing += summary.Missing;
                issues += summary.Issues;
            }
            // 2026-11-17: 走査した範囲の作品だけを入れ替える（前はライブラリ全体を読み直し、作品の行もすべて作り直していた。
            // 開いたフォルダーの自動の読み直しでも、そのたびに 2〜3 秒・約 650 MB を使っていた）。ルートの場所・つながりが変わっていたら全体を読み直す
            await MergeScannedAsync(scanned, roots: true);
            if (auto is not null)
            {
                // 開いたフォルダーの自動の読み直し（2026-11-13）: 増えた・消えたものがあったときだけ知らせる
                if (added > 0 || missing > 0)
                    StatusText = $"「{auto}」の変化を読み込みました（新規 {added:N0}、見つからない {missing:N0}）";
            }
            else
                StatusText = $"走査完了: 作品 {works:N0}（新規 {added:N0}、見つからない {missing:N0}）・問題 {issues:N0} 件"
                    + (skipped > 0 ? $"・未接続のルート {skipped} 件は保留" : "");
            if (bundled > 0 || bundleErrors.Count > 0)
            {
                var bundleText = (bundled > 0 ? $"巻を {bundled:N0} 個のフォルダーにまとめました（{bundledVolumes:N0} 巻）" : "")
                    + (bundleErrors.Count > 0 ? $"{(bundled > 0 ? "・" : "")}まとめられなかったシリーズ {bundleErrors.Count:N0} 件" : "");
                StatusText = auto is not null ? bundleText : $"{StatusText}・{bundleText}";
                if (bundleErrors.Count > 0 && auto is null)
                    _dialogs.ShowInfo("まとめられなかったシリーズがあります", "これらのシリーズは元の書庫のまま残しています。", bundleErrors);
            }
            if (receiving.Count > 0)
                StatusText += "・漫画を入れている途中なので、巻はまとめていません（5 分入らなくなってからの走査でまとめます）";
            if (before is not null && added > 0)
                _registeredAiTagging = TagRegisteredWithAiAsync(before); // 裏で付ける（走査は待たない。進み具合は AI のタグの欄）
            _scanFinished = true;
        }
        catch (OperationCanceledException)
        {
            if (scanned.Count > 0)
                await MergeScannedAsync(scanned, roots: true); // 止める前に走査し終えた所は、DB に入っている
            StatusText = "走査を中止しました（中止したルートの DB は変更していません）";
        }
        finally
        {
            IsScanning = false;
        }
    }
}
