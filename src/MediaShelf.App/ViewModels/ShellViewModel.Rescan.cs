namespace MediaShelf.App.ViewModels;

// v0.52.0: 作品の分け方が変わる設定（フォルダーの形式・音楽フォルダー）のあとの走査を、途中で終わっても次の起動で続ける
// （2026-10-30 ユーザー指摘「ファンのやつはファイル名をもとにグルーピングしてほしい」: 形式を付けたあとの走査が終わらず、
// 5 万枚の画像が 1 枚ずつの作品のままだった）。走査し終えたルートは印を外す。
public sealed partial class ShellViewModel
{
    /// <summary>走査し直す必要のあるルート（settings.json に残し、走査を終えたら外す）。</summary>
    private readonly HashSet<string> _pendingRescans = new(StringComparer.Ordinal);

    /// <summary>次の「すべて再走査」で走査するルート（null ならすべて）。</summary>
    private HashSet<string>? _scanOnly;

    /// <summary>走査し直すまで残す印を付ける（設定を変えた直後。走査が途中で終わったら次の起動で続ける）。</summary>
    private void MarkRescan(IEnumerable<string> rootIds)
    {
        var count = _pendingRescans.Count;
        _pendingRescans.UnionWith(rootIds);
        if (_pendingRescans.Count != count)
            SaveSettings();
    }

    /// <summary>まだ走査し終えていないルート（印のあるルートと、形式を付けたあと走査していないルート）。</summary>
    public IReadOnlyList<string> RootsNeedingRescan() =>
        [.. _pendingRescans.Union(_library.GetRootsNeedingRescan()).Distinct()];

    /// <summary>
    /// 起動したとき: 形式・音楽フォルダーを変えたあと走査し終えていないルートだけを走査する（つながっていないルートは次に持ち越す）。
    /// </summary>
    public async Task ResumePendingRescansAsync()
    {
        if (IsScanning)
            return;
        var roots = await Task.Run(RootsNeedingRescan);
        if (roots.Count == 0)
            return;
        MarkRescan(roots);
        var names = (await Task.Run(_library.GetRoots)).Where(r => roots.Contains(r.Root.Id)).Select(r => $"「{r.Root.DisplayName}」").ToList();
        _scanOnly = [.. roots];
        await ScanAllCommand.ExecuteAsync(null);
        if (!StatusText.StartsWith("走査を中止", StringComparison.Ordinal))
            StatusText = $"フォルダーの形式の変更を反映するため、{string.Join("・", names)}を走査しました。" + StatusText;
    }
}
