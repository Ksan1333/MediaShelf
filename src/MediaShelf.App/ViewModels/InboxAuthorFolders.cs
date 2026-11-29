using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>@tmp の作者のフォルダーの中での作品の場所（<see cref="InboxAuthorFolders.PlaceOf"/>）。</summary>
/// <param name="Name">作者の名前（@tmp のすぐ下のフォルダーの名前。「作者^」の目印が付いていれば外す）。</param>
/// <param name="Inside">作品が入っているフォルダーの、作者のフォルダーからの相対パス（作者のフォルダーのすぐ下なら空）。</param>
/// <param name="IsWholeFolder">作品が作者のフォルダーそのもの（投稿が 1 つだけの作者。中身を「作者^名前」に入れる）。</param>
public sealed record TmpAuthorPlace(string Name, string Inside, bool IsWholeFolder);

/// <summary>
/// 新着の整理からメディアのフォルダーそのもの（入れる先のいちばん上）へ移すとき、@tmp の作者の作品を「作者^名前」のフォルダーに、
/// 投稿のフォルダーのまま入れる（2026-11-29 ユーザー希望「フォルダに入れてしまうと裸のファイルが入れられてしまう。
/// 親フォルダに入れた場合のみ作者^フォルダごとうつしてほしい」・回答「メディアのフォルダーだけ」「投稿のフォルダーのまま」）。
/// 中のフォルダー（作者^○○・シリーズのフォルダーなど）へ移すときは今までどおり（新着の整理のフォルダーの作品は中身だけ。2026-11-22）。
/// </summary>
public static class InboxAuthorFolders
{
    /// <summary>
    /// 作品が @tmp の作者のフォルダーの中（「…\@tmp\名前\…」）か、作者のフォルダーそのもの（「…\@tmp\名前」のフォルダーの作品）なら、その場所。
    /// 新着の整理の作者の見出し（<see cref="AutoGrouping.InboxAuthorLabel"/>）と同じく、いちばん深い @tmp のすぐ下のフォルダーを作者にする。
    /// @tmp のすぐ下のファイル・束（作者が分からない。見出しは「作者のフォルダーなし」）と、@tmp の外の作品は null。
    /// </summary>
    public static TmpAuthorPlace? PlaceOf(WorkSummary work) => PlaceOf(work.SourcePath, work.Unit);

    /// <summary><see cref="PlaceOf(WorkSummary)"/> を作品のパス（ルートからの相対パス）と単位で。</summary>
    public static TmpAuthorPlace? PlaceOf(string sourcePath, WorkUnit unit)
    {
        var parts = sourcePath.Replace('/', '\\').Trim('\\').Split('\\');
        var tmp = Array.FindLastIndex(parts, p => string.Equals(p, FolderPolicyResolver.TempFolderName, StringComparison.OrdinalIgnoreCase));
        if (tmp < 0 || parts.Length - tmp < 2)
            return null; // @tmp の外か、@tmp そのもの
        // 投稿が 1 つだけの作者は、@tmp のすぐ下の作者のフォルダーごと 1 つの作品になる
        var whole = parts.Length - tmp == 2;
        if (whole && unit != WorkUnit.Folder)
            return null;
        if (NameOf(parts[tmp + 1]) is not { } name)
            return null;
        // 作者のフォルダーから作品の入っているフォルダーまで（投稿のフォルダーなど）
        var inside = whole ? "" : string.Join('\\', parts[(tmp + 2)..^1]);
        return new(name, inside, whole);
    }

    /// <summary>
    /// 入れる先（フルパス）の中の、その作者のフォルダーの名前。同じ名前（全角半角・大文字小文字・空白を問わない）の「作者^…」があれば
    /// その名前、なければ「作者^名前」（無いフォルダーは移すときに作る）。入れる先が読めないときも「作者^名前」。
    /// </summary>
    public static string FolderNameIn(string? destination, string name)
    {
        var key = AuthorFolders.Key(name);
        if (destination is not null)
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(destination))
                {
                    var folder = Path.GetFileName(dir);
                    if (AuthorFolders.NameOf(folder) is { } existing && AuthorFolders.Key(existing) == key)
                        return folder;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めなければ新しく作る名前にする（移すときに同じ名前のものがあれば、上書きせずに止まる）
            }
        }
        return AuthorFolders.Prefix + name;
    }

    /// <summary>@tmp のフォルダーの名前を作者の名前にする（「作者^」が付いていれば外す。空なら null）。</summary>
    private static string? NameOf(string folder)
    {
        var name = AuthorFolders.NameOf(folder) ?? folder.Trim();
        return name.Length == 0 ? null : name;
    }
}
