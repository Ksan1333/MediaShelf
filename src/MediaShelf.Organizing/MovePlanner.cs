using MediaShelf.Core.Model;

namespace MediaShelf.Organizing;

/// <summary>
/// 移動の計画の 1 件のプレビュー（§5.11 ①②）。To は移動後の作品本体のフルパス、Moves はフルパスの元 → 先（先頭が本体、続きが付属ファイル）。
/// Error があれば実行できない。CrossVolume は別ドライブへの移動（コピー＋照合してから元を消す。P4）。
/// </summary>
public sealed record MovePreview(string? To, IReadOnlyList<PlannedMove> Moves, bool CrossVolume, string? Error)
{
    public bool IsValid => Error is null;

    public static MovePreview Invalid(string error, string? to = null) => new(to, [], false, error);
}

/// <summary>
/// 移動先プリセットで計画に積んだ作品の、移動先の最終パスを作って検査する（P3-2）。ファイルは変えない。
/// 検査: ドライブの接続、未入力の値、使えない文字・予約名、パスの長さ、同じ名前の衝突（上書きしない）、計画のほかの作品との重なり。
/// </summary>
public static class MovePlanner
{
    /// <summary>
    /// 作品 1 件の移動を計画する。destFolder は入れる先のフォルダーのフルパス、subfolder はその中に作るフォルダーの名前（作らないなら null。v0.81.0 の「新しいフォルダーを作って入れる」）。
    /// claimed は計画のほかの作品の移動先（大文字小文字を区別しない集合）。問題がなければ、この作品の移動先を加える。
    /// </summary>
    public static MovePreview Plan(string? sourceRoot, string sourcePath, WorkUnit unit, IEnumerable<string> assetPaths,
        string? destFolder, string? subfolder, ISet<string> claimed)
    {
        if (sourceRoot is null)
            return MovePreview.Invalid("作品のドライブが接続されていません");
        if (destFolder is null)
            return MovePreview.Invalid("移動先のドライブが接続されていません");
        if (subfolder is not null && WorkFileOperations.ValidateName(subfolder) is { } nameError)
            return MovePreview.Invalid($"新しいフォルダーの名前「{subfolder}」: {nameError}");

        var folder = subfolder is null ? destFolder : Path.Combine(destFolder, subfolder);
        var from = Path.Combine(sourceRoot, sourcePath);
        var to = Path.Combine(folder, Path.GetFileName(sourcePath));
        var parent = Path.GetDirectoryName(from) ?? "";
        if (string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
            return MovePreview.Invalid("すでに移動先にあります", to);
        if (unit == WorkUnit.Folder && IsUnder(folder, from))
            return MovePreview.Invalid("作品のフォルダーの中へは移せません", to);
        if (unit != WorkUnit.Group && !File.Exists(from) && !Directory.Exists(from))
            return MovePreview.Invalid("作品が見つかりません。再走査してください", to);

        // ファイルの束（v0.44.0）は束の名前のファイルそのものが無いので、束のファイルだけを移す
        var moves = unit == WorkUnit.Group ? [] : new List<PlannedMove> { new(from, to) };
        if (unit != WorkUnit.Folder)
        {
            // 付属ファイル（本体と同じ名前で始まる字幕・JSON・表紙）も一緒に移す
            var baseName = unit == WorkUnit.Group ? Path.GetFileName(sourcePath) : Path.GetFileNameWithoutExtension(sourcePath);
            var sourceDir = Path.GetDirectoryName(sourcePath) ?? "";
            foreach (var asset in assetPaths)
            {
                var name = Path.GetFileName(asset);
                if (string.Equals(asset, sourcePath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetDirectoryName(asset) ?? "", sourceDir, StringComparison.OrdinalIgnoreCase)
                    || !name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(Path.Combine(sourceRoot, asset)))
                    continue;
                moves.Add(new PlannedMove(Path.Combine(sourceRoot, asset), Path.Combine(folder, name)));
            }
            if (moves.Count == 0)
                return MovePreview.Invalid("作品が見つかりません。再走査してください", to);
        }

        foreach (var move in moves)
        {
            var name = Path.GetFileName(move.To);
            if (move.To.Length >= 260)
                return MovePreview.Invalid("移動先のパスが長すぎます（260 文字以上になるとほかのアプリで開けないことがあります）", to);
            if (File.Exists(move.To) || Directory.Exists(move.To))
                return MovePreview.Invalid($"移動先に同じ名前の「{name}」があります（上書きしません）", to);
            if (claimed.Contains(move.To))
                return MovePreview.Invalid($"計画のほかの作品と移動先の「{name}」が重なります", to);
        }
        foreach (var move in moves)
            claimed.Add(move.To);
        var crossVolume = !string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase);
        return new MovePreview(to, moves, crossVolume, null);
    }

    private static bool IsUnder(string path, string folder)
    {
        var p = Path.TrimEndingDirectorySeparator(path);
        var f = Path.TrimEndingDirectorySeparator(folder);
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
