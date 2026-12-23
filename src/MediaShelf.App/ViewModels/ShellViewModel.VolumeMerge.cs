using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// 巻をまとめている間の表示（ADR 0015。2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくいので分かるようにしたい」）。
// 右下の作業の欄に、まんがの名前・何シリーズ目か・全部が終わるまでの残り（1 行目）、段階・巻・大きさ（2 行目）、今のシリーズと全体の 2 本のバーを出し、
// 「中止」で止められる（全体のバーだけだと、240 シリーズでは 1 つ終えても 1% も動かない。2026-12-19 ユーザー指摘）。
// 1 シリーズ終えるたびに、できた作品のフォルダーだけを読み直して一覧に出し、状態欄に「「作品名」をまとめました（3 / 27）」を出す（まとめられなかったら理由）。
public sealed partial class ShellViewModel
{
    /// <summary>まとめる（進み具合を作業の欄に出す）。中止したら OperationCanceledException（書きかけは消してある）。</summary>
    private async Task<VolumeMergeSummary> MergeVolumesWithProgressAsync(IReadOnlyList<(RootStatus Root, VolumeBundlePlan Plan)> plans,
        ISet<string> receiving, CancellationToken cancellationToken)
    {
        var activity = BeginActivity($"巻をまとめています（0 / {plans.Count:N0} シリーズ）", ScanAllCancelCommand);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var throttled = new ThrottledProgress<VolumeMergeProgress>(p =>
        {
            activity.Text = VolumeMergeText(p, started.Elapsed);
            activity.Detail = VolumeMergeDetail(p);
            if (p.Count > 1)
                activity.Show(p.OverallTotal > 0 ? Math.Min(100, p.OverallDone * 100.0 / p.OverallTotal) : 0, VolumeMergePercent(p) ?? -1, many: true);
            else
                activity.Percent = VolumeMergePercent(p);
        });
        int bundles = 0, volumes = 0;
        var errors = new List<string>();
        try
        {
            var sizes = await Task.Run(() => plans.Select(p => VolumeMergeWork(p.Plan)).ToList(), cancellationToken);
            var overallTotal = sizes.Sum();
            long before = 0;
            // 1 シリーズずつまとめ、まとめたらすぐその作品のフォルダーを読み直して一覧に出す（2026-12-01 ユーザー指摘「巻まとめても再捜査しないとすぐ反映されない」:
            // 前はまとめた zip が、そのルートの走査（ルートの順でいちばん最後のこともある）まで一覧に出なかった）
            for (var k = 0; k < plans.Count; k++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (root, plan) = plans[k];
                // まとめている間に漫画を入れ始めたら、そのフォルダーの残りは次の走査に回す（同じディスクの取り合いにしない）
                if (receiving.Contains(plan.Folder) || await Task.Run(() => VolumeBundles.IsReceiving(plan.Folder, VolumeBundles.ArrivalWait), cancellationToken))
                {
                    receiving.Add(plan.Folder);
                    before += sizes[k];
                    continue;
                }
                var index = k;
                var offset = before;
                var progress = new ForwardProgress<VolumeMergeProgress>(p => throttled.Report(p with
                {
                    Index = index, Count = plans.Count, OverallDone = offset + p.OverallDone, OverallTotal = overallTotal,
                }));
                var merged = await Task.Run(() => _library.MergeVolumes([(root, plan)], progress, cancellationToken), cancellationToken);
                before += sizes[k];
                bundles += merged.Bundles;
                volumes += merged.Volumes;
                errors.AddRange(merged.Errors);
                var count = $"{k + 1:N0} / {plans.Count:N0} シリーズ";
                if (merged.Bundles == 0)
                {
                    StatusText = $"「{plan.Key}」はまとめられませんでした（{count}）: {string.Join(" ", merged.Errors)}";
                    continue;
                }
                if (root.CurrentPath is { } rootPath)
                {
                    var folder = Path.GetRelativePath(rootPath, plan.Folder);
                    IReadOnlyCollection<string> scope = [folder == "." ? "" : folder];
                    throttled.Report(new VolumeMergeProgress(k, plans.Count, plan.Key, "一覧", "", 0, 0, before, overallTotal));
                    var made = Path.GetRelativePath(rootPath, plan.Target);
                    if (await Task.Run(() => _library.ScanWorkFolder(root, made == "." ? "" : made, cancellationToken), cancellationToken) is not null)
                        await MergeScannedAsync([(root, scope)]);
                }
                StatusText = $"「{plan.Key}」をフォルダー「{Path.GetFileName(plan.Target)}」にまとめました（{count}）";
            }
            return new VolumeMergeSummary(bundles, volumes, errors);
        }
        finally
        {
            EndActivity(activity);
        }
    }

    /// <summary>作業の欄の 1 行目（「「作品名」の巻をまとめています（3 / 240 シリーズ・残り 約 2 時間）」。残りは、始めて 30 秒たって 1 シリーズ終えてから出す）。</summary>
    public static string VolumeMergeText(VolumeMergeProgress p, TimeSpan elapsed)
    {
        var count = $"{p.Index + 1:N0} / {p.Count:N0} シリーズ";
        if (p.Index > 0 && elapsed.TotalSeconds >= 30 && p.OverallDone > 0 && p.OverallDone < p.OverallTotal)
            count += $"・残り {FormatRemaining(elapsed * ((double)(p.OverallTotal - p.OverallDone) / p.OverallDone))}";
        return $"「{p.Series}」の巻をまとめています（{count}）";
    }

    /// <summary>今のシリーズの進み具合（0〜100）。量の分からない段階は null（バーは動き続ける）。</summary>
    public static double? VolumeMergePercent(VolumeMergeProgress p) =>
        p.Step is "書き込み" or "確認" or "同じ巻を飛ばす" && p.Total > 0 ? p.Done * 100.0 / p.Total : null;

    /// <summary>
    /// 作業の欄の 2 行目（「書き込み中: v02-03.rar（1.2 GB / 5.2 GB）」。欄が狭いので、巻の名前の頭のシリーズ名は除く）。
    /// </summary>
    public static string VolumeMergeDetail(VolumeMergeProgress p)
    {
        var step = p.Step switch
        {
            "書き込み" => "書き込み中",
            "確認" => "読み直して確認中",
            "ごみ箱へ" => "元の書庫をごみ箱へ",
            "同じ巻を飛ばす" => "同じ巻なので飛ばした",
            "準備" => "準備中",
            "一覧" => "一覧に出しています",
            var other => other,
        };
        var entry = p.Entry;
        if (entry.Length > p.Series.Length && entry.StartsWith(p.Series, StringComparison.OrdinalIgnoreCase)
            && entry[p.Series.Length..].TrimStart(' ', '_', '-', '.', '　') is { Length: > 0 } rest)
            entry = rest;
        var named = entry.Length > 0 ? $"{step}: {entry}" : step;
        if (p.Step is not ("書き込み" or "確認"))
            return named;
        // 仕事は書く分と読み直す分の 2 回。大きさは、いまの段階でどこまで進んだかをファイルの大きさで出す
        var size = p.Total / 2;
        var shown = p.Step == "確認" ? Math.Clamp(p.Done - size, 0, size) : Math.Min(p.Done, size);
        return $"{named}（{WorkRow.FormatSize(shown)} / {WorkRow.FormatSize(size)}）";
    }

    /// <summary>シリーズの仕事のバイト数（書く分と読み直す分。LibraryService.MergeVolumes と同じ数え方）。</summary>
    private static long VolumeMergeWork(VolumeBundlePlan plan) =>
        plan.Members.Sum(m => File.Exists(m) ? new FileInfo(m).Length * 2 : 0);

    /// <summary>呼んだスレッドでそのまま渡す進み具合。</summary>
    private sealed class ForwardProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
