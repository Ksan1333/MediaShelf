using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 一覧の行を、ライブラリの読み込みと一緒に裏で作っておく（2026-12-15）----
// ユーザー「1~8はなおしてほしい」の 5（画面が止まる時間）: 起動してから初めて「メディア別」を開くと 0.5〜1.3 秒止まっていた。
// 作品 21 万件で測ると 0.65 秒のうち、行を作るのに 0.23 秒、日付で並べる値を名前から読むのに 0.2 秒（ガベージコレクションの停止を含む）。
// どちらも作品だけで決まるので、読み込むスレッドで先に作り、出すときに受け取る。全部を読み直して差し替えるとき（走査のあとなど）も同じ。
// 日付の並べ方（ByDate）と実行時の設定（csproj の TieredPGO）も直し、同じ測り方で 0.12 秒になった。
public sealed partial class ShellViewModel
{
    /// <summary>作品がこれより少なければ作っておかない（出すときに作っても止まらない。テストでは 0 にして確かめる）。</summary>
    internal int PreparedRowsFrom { get; set; } = 20_000;

    /// <summary>裏で作った行。Blur は作ったときのぼかしの設定（作っている間に変えられたら、受け取るときに当て直す）。</summary>
    internal sealed record PreparedRows(Dictionary<string, WorkRow> Rows, (bool Enabled, AgeRating From, double Radius) Blur);

    private (bool Enabled, AgeRating From, double Radius) BlurSettings => (BlurEnabled, BlurFrom, BlurRadius);

    /// <summary>作品の行を作っておく（裏のスレッドで呼ぶ。今の一覧・画面には触らない）。</summary>
    internal PreparedRows? PrepareRows(IReadOnlyList<RootStatus> roots, IReadOnlyList<WorkSummary> works)
    {
        if (works.Count < PreparedRowsFrom)
            return null;
        var blur = BlurSettings;
        var byRoot = roots.ToDictionary(r => r.Root.Id, StringComparer.Ordinal);
        var rows = new Dictionary<string, WorkRow>(works.Count);
        foreach (var work in works)
        {
            var row = NewRow(work, byRoot.GetValueOrDefault(work.RootId), roots);
            _ = row.SortDateText; // 日付で並べる値も先に読んでおく
            rows[work.Id] = row;
        }
        return new PreparedRows(rows, blur);
    }

    /// <summary>
    /// 行の入れ物を替える（全部を読み直したとき）。作っておいた行があればそれを使い、なければ空にして、出すときに作る。
    /// 前の行に読み込んであったサムネイル（_thumbnailCarry）は、作っておいた行にはここで渡す（なければ RowFor が渡す）。
    /// </summary>
    internal void ReplaceRows(PreparedRows? prepared)
    {
        _rowCache = prepared?.Rows ?? [];
        if (prepared is null)
            return;
        if (prepared.Blur != BlurSettings)
        {
            foreach (var row in _rowCache.Values)
                ApplyBlur(row);
        }
        foreach (var id in _thumbnailCarry.Keys.ToList())
        {
            if (_rowCache.TryGetValue(id, out var row))
                TakeCarriedThumbnail(row);
        }
    }

    /// <summary>
    /// 作品の行を作る。裏のスレッドでも呼ぶ（PrepareRows）ので、作品・ルート・設定の値のほかは使わない。
    /// </summary>
    private WorkRow NewRow(WorkSummary work, RootStatus? root, IReadOnlyList<RootStatus> roots)
    {
        var row = root is null
            ? new WorkRow(work, "?", RootState.Offline)
            : new WorkRow(work, RootNameIn(root, roots), root.State, _thumbnails is null ? null : RequestThumbnail, _thumbnailBudget);
        ApplyBlur(row);
        return row;
    }

    private void ApplyBlur(WorkRow row) => (row.IsBlurred, row.BlurRadius) = (ShouldBlur(row.Work), BlurRadius);

    /// <summary>行がサムネイルを頼む先（行ごとに作らず、1 つを使い回す）。</summary>
    private Action<WorkRow> RequestThumbnail => _requestThumbnail ??= row => _ = LoadThumbnailAsync(row);

    private Action<WorkRow>? _requestThumbnail;

    /// <summary>全部を読み直す前に読み込んであったサムネイルを、同じ作品（場所と大きさが同じ）の新しい行に渡す。</summary>
    private void TakeCarriedThumbnail(WorkRow row)
    {
        var work = row.Work;
        if (_thumbnailCarry.Remove(work.Id, out var carried) && carried.Work.RootId == work.RootId
            && carried.Work.SourcePath == work.SourcePath && carried.Work.SizeBytes == work.SizeBytes && carried.Work.ThumbnailPath == work.ThumbnailPath)
            row.SetThumbnail(carried.Image);
    }
}
