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
    /// numbered なら、同じ名前のものが先にあるとき、止めずに「名前 (2)」のように番号を付ける（付属ファイル・束のファイルも同じ番号）。
    /// name は、移した先での作品の名前（番号を付けた作品を、元の場所へ元の名前で戻すとき。null なら今の名前のまま）。
    /// </summary>
    public static MovePreview Plan(string? sourceRoot, string sourcePath, WorkUnit unit, IEnumerable<string> assetPaths,
        string? destFolder, string? subfolder, ISet<string> claimed, bool numbered = false, string? name = null)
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
                var file = Path.GetFileName(asset);
                if (string.Equals(asset, sourcePath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetDirectoryName(asset) ?? "", sourceDir, StringComparison.OrdinalIgnoreCase)
                    || !file.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(Path.Combine(sourceRoot, asset)))
                    continue;
                moves.Add(new PlannedMove(Path.Combine(sourceRoot, asset), Path.Combine(folder, file)));
            }
            if (moves.Count == 0)
                return MovePreview.Invalid("作品が見つかりません。再走査してください", to);
        }

        if (numbered || name is not null)
        {
            // 付属ファイル・束のファイルも、本体の名前の部分だけを同じに変える
            string StemOf(string path) => unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
            var (stem, plainMoves, plainTo) = (StemOf(sourcePath), moves, to);
            var newStem = StemOf(name ?? sourcePath);
            void NameAll(string value)
            {
                string Named(string path) => Path.Combine(folder, value + Path.GetFileName(path)[stem.Length..]);
                (moves, to) = ([.. plainMoves.Select(m => m with { To = Named(m.To) })], Named(plainTo));
            }
            NameAll(newStem);
            for (var n = 2; numbered && moves.Any(m => File.Exists(m.To) || Directory.Exists(m.To) || claimed.Contains(m.To)); n++)
                NameAll($"{newStem} ({n})");
        }

        foreach (var move in moves)
        {
            var file = Path.GetFileName(move.To);
            if (move.To.Length >= 260)
                return MovePreview.Invalid("移動先のパスが長すぎます（260 文字以上になるとほかのアプリで開けないことがあります）", to);
            if (File.Exists(move.To) || Directory.Exists(move.To))
                return MovePreview.Invalid($"移動先に同じ名前の「{file}」があります（上書きしません）", to);
            if (claimed.Contains(move.To))
                return MovePreview.Invalid($"計画のほかの作品と移動先の「{file}」が重なります", to);
        }
        foreach (var move in moves)
            claimed.Add(move.To);
        var crossVolume = !string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase);
        return new MovePreview(to, moves, crossVolume, null);
    }

    /// <summary>
    /// フォルダーの作品の中身（直下のファイル・フォルダー）だけを入れる先へ移す計画（2026-11-22 ユーザー指摘「整理で移動したとき、フォルダごと移動してる節がある。
    /// 中身のファイルだけを移動してほしい」・同日の回答「新着の整理の移動だけ・本はそのまま」）。上書きはしない。To は入れる先のフォルダー。
    /// </summary>
    public static MovePreview PlanContents(string? sourceRoot, string sourcePath, string? destFolder, string? subfolder, ISet<string> claimed)
    {
        if (sourceRoot is null)
            return MovePreview.Invalid("作品のドライブが接続されていません");
        if (destFolder is null)
            return MovePreview.Invalid("移動先のドライブが接続されていません");
        if (subfolder is not null && WorkFileOperations.ValidateName(subfolder) is { } nameError)
            return MovePreview.Invalid($"新しいフォルダーの名前「{subfolder}」: {nameError}");
        var folder = subfolder is null ? destFolder : Path.Combine(destFolder, subfolder);
        var from = Path.Combine(sourceRoot, sourcePath);
        if (string.Equals(Path.TrimEndingDirectorySeparator(from), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
            return MovePreview.Invalid("すでに移動先にあります", folder);
        if (IsUnder(folder, from))
            return MovePreview.Invalid("作品のフォルダーの中へは移せません", folder);
        if (!Directory.Exists(from))
            return MovePreview.Invalid("作品が見つかりません。再走査してください", folder);
        var moves = Directory.EnumerateFileSystemEntries(from).Order(StringComparer.OrdinalIgnoreCase)
            .Select(entry => new PlannedMove(entry, Path.Combine(folder, Path.GetFileName(entry)))).ToList();
        if (moves.Count == 0)
            return MovePreview.Invalid("フォルダーが空です", folder);
        foreach (var move in moves)
        {
            var name = Path.GetFileName(move.To);
            if (move.To.Length >= 260)
                return MovePreview.Invalid("移動先のパスが長すぎます（260 文字以上になるとほかのアプリで開けないことがあります）", folder);
            if (File.Exists(move.To) || Directory.Exists(move.To))
                return MovePreview.Invalid($"移動先に同じ名前の「{name}」があります（上書きしません）", folder);
            if (claimed.Contains(move.To))
                return MovePreview.Invalid($"計画のほかの作品と移動先の「{name}」が重なります", folder);
        }
        foreach (var move in moves)
            claimed.Add(move.To);
        var crossVolume = !string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase);
        return new MovePreview(folder, moves, crossVolume, null);
    }

    /// <summary>
    /// 画像だけのフォルダー（マンガ・CG 集など 1 冊の本）か。中のフォルダーがなく、画像が 1 つ以上あり、ほかは説明・付属のファイルだけ。
    /// 新着の整理で移すとき、本はフォルダーのまま移す（中身をばらさない）。
    /// </summary>
    public static bool IsImageBook(string folder)
    {
        try
        {
            if (Directory.EnumerateDirectories(folder).Any())
                return false;
            var images = 0;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                switch (FileClassifier.Classify(file))
                {
                    case FileCategory.Image:
                        images++;
                        break;
                    case FileCategory.Other or FileCategory.Metadata or FileCategory.Ignored:
                        break;
                    default:
                        return false;
                }
            }
            return images > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true; // 読めなければ今までどおりフォルダーごと移す
        }
    }

    private static bool IsUnder(string path, string folder)
    {
        var p = Path.TrimEndingDirectorySeparator(path);
        var f = Path.TrimEndingDirectorySeparator(folder);
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
