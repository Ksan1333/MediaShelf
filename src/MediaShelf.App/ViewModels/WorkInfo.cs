using System.Globalization;
using System.IO;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>情報の欄の 1 行（見出しと値）。CanCopy はコピーのボタンを付ける（プロンプト・シード）。</summary>
public sealed record InfoRow(string Label, string Value, bool CanCopy = false);

/// <summary>ファイル（フォルダー）の日時。読めなかったときは null（オフラインのドライブなど）。</summary>
public sealed record FileStamp(DateTime Created, DateTime Modified);

/// <summary>
/// ビューア・動画の「情報」の欄（v0.67.0。2026-11-04 ユーザー希望「ビュワーを開いたときにファイルの情報も見れるようにしてほしい
/// （タグとかファイル名とかサイズとか作成日時とかそのほかも）」）。見ている作品の情報を見出しと値の行にする。
/// ファイルの日時は裏のスレッドで読む（<see cref="ReadStamp"/>。読むだけで、ファイルは変えない）。
/// </summary>
public static class WorkInfo
{
    private static readonly CultureInfo Ja = CultureInfo.GetCultureInfo("ja-JP");

    /// <summary>ファイル・フォルダーの作成日時と更新日時を読む（なければ null）。</summary>
    public static FileStamp? ReadStamp(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        try
        {
            FileSystemInfo info = File.Exists(path) ? new FileInfo(path) : Directory.Exists(path) ? new DirectoryInfo(path) : null!;
            return info is null ? null : new FileStamp(info.CreationTime, info.LastWriteTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string FormatTime(DateTime time) => time.ToString("yyyy/MM/dd HH:mm", Ja);

    /// <summary>作品の行。fullPath はファイル・フォルダーの実際のパス（ドライブがつながっていなければ null）。</summary>
    public static IReadOnlyList<InfoRow> Build(WorkRow row, string? fullPath, FileStamp? stamp)
    {
        var work = row.Work;
        var path = fullPath ?? work.SourcePath;
        var rows = new List<InfoRow>
        {
            new(work.Unit == WorkUnit.File ? "ファイル名" : "フォルダー名", Path.GetFileName(path.TrimEnd('\\', '/'))),
            // 場所はほかの画面と同じ「ルートの名前 › フォルダー」（実際のパスは下の帯の「場所を開く」「その他」のパスのコピーで）
            new("場所", row.LocationLabel),
            new("種類", string.Join("・", new[] { row.KindLabel, row.UnitLabel, work.Extension?.ToUpperInvariant() }.Where(s => !string.IsNullOrEmpty(s)))),
            new("容量", work.SizeBytes >= 1024 ? $"{row.SizeText}（{work.SizeBytes.ToString("N0", Ja)} バイト）" : row.SizeText),
        };
        if (stamp is not null)
        {
            rows.Add(new("作成日時", FormatTime(stamp.Created)));
            rows.Add(new("更新日時", FormatTime(stamp.Modified)));
        }
        else if (fullPath is null)
            rows.Add(new("日時", "ドライブがつながっていないので読めません"));
        Add(rows, "作者", row.Author);
        Add(rows, "日付", row.DateText);
        Add(rows, "版", row.EditionText);
        Add(rows, "遊んだ時間", row.PlayTimeText.Replace("遊んだ時間 ", ""));
        Add(rows, "年齢区分", row.AgeLabel); // ライブラリの外のファイルは空
        if (work.IsFavorite)
            rows.Add(new("お気に入り", "★"));
        Add(rows, "判定", row.Reason);
        return rows;
    }

    /// <summary>ビューアで見ているページの行（本・画像の束のとき。ページのファイル名と画像の大きさ）。</summary>
    public static IReadOnlyList<InfoRow> PageRows(ViewerViewModel? viewer)
    {
        if (viewer is null || viewer.DisplayedPages.Count == 0)
            return [];
        var rows = new List<InfoRow>();
        if (viewer.PageCount > 1)
            rows.Add(new("ページ", viewer.PageText));
        foreach (var page in viewer.DisplayedPages)
        {
            if (viewer.PageCount > 1 && page.Name.Length > 0)
                rows.Add(new("ページのファイル", page.Name));
            if (page.PixelSize is var (width, height))
                rows.Add(new("画像の大きさ", $"{width:N0} × {height:N0} px"));
        }
        return rows;
    }

    private static void Add(List<InfoRow> rows, string label, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            rows.Add(new(label, value));
    }
}
