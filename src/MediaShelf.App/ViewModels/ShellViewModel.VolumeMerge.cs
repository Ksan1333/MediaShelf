using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// 巻をまとめている間の表示（ADR 0015。2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくいので分かるようにしたい」）。
// 右下の作業の欄に、何シリーズ目か・まんがの名前（1 行目）、段階・巻・このシリーズと全体の大きさ（2 行目）、全体の進み具合のバーを出し、「中止」で止められる。
// 1 シリーズ終えるたびに、状態欄に「「作品名」をまとめました（3 / 27）」を出す（まとめられなかったら理由）。
public sealed partial class ShellViewModel
{
    /// <summary>まとめる（進み具合を作業の欄に出す）。中止したら OperationCanceledException（書きかけの zip は消してある）。</summary>
    private async Task<VolumeMergeSummary> MergeVolumesWithProgressAsync(IReadOnlyList<(RootStatus Root, VolumeBundlePlan Plan)> plans,
        CancellationToken cancellationToken)
    {
        var activity = BeginActivity($"巻をまとめています（0 / {plans.Count:N0} シリーズ）", ScanAllCancelCommand);
        activity.Percent = 0;
        var throttled = new ThrottledProgress<VolumeMergeProgress>(p =>
        {
            activity.Text = $"巻をまとめています（{p.Index + 1:N0} / {p.Count:N0} シリーズ）「{p.Series}」";
            activity.Detail = VolumeMergeDetail(p);
            activity.Percent = p.OverallTotal == 0 ? 100 : p.OverallDone * 100.0 / p.OverallTotal;
        });
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        var progress = new ForwardProgress<VolumeMergeProgress>(p =>
        {
            if (p.Finished)
            {
                // 終えた知らせは間引かずに、状態欄へ出す
                var text = p.Error is null
                    ? $"「{p.Series}」を {p.Entry} にまとめました（{p.Index + 1:N0} / {p.Count:N0} シリーズ）"
                    : $"「{p.Series}」はまとめられませんでした（{p.Index + 1:N0} / {p.Count:N0} シリーズ）: {p.Error}";
                if (dispatcher is null)
                    StatusText = text;
                else
                    dispatcher.BeginInvoke(() => StatusText = text);
            }
            throttled.Report(p);
        });
        try
        {
            return await Task.Run(() => _library.MergeVolumes(plans, progress, cancellationToken), cancellationToken);
        }
        finally
        {
            EndActivity(activity);
        }
    }

    /// <summary>
    /// 作業の欄の 2 行目（「書き込み中: v02-03.rar（1.2 GB / 5.2 GB）」。欄が狭いので、巻の名前の頭のシリーズ名は除き、全体の割合は 1 行目の右に任せる）。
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

    /// <summary>呼んだスレッドでそのまま渡す進み具合。</summary>
    private sealed class ForwardProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
