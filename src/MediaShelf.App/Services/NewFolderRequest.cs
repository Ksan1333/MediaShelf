namespace MediaShelf.App.Services;

/// <summary>
/// 「新しいフォルダーを作って入れる…」で聞くこと。What は移すもの（「「作品の名前」」か「3 件」）、Places は作れる場所の表示名、
/// Start ははじめに選んでおく場所、Name ははじめに入れておく名前。
/// </summary>
public sealed record NewFolderRequest(string What, IReadOnlyList<string> Places, int Start, string Name)
{
    /// <summary>名前の候補（作者・サイトのタグ）。押すと名前の欄に入る。</summary>
    public IReadOnlyList<string> Ideas { get; init; } = [];
}

/// <summary>選んだ場所（NewFolderRequest.Places の番号）と、フォルダーの名前。</summary>
public sealed record NewFolderAnswer(int Place, string Name);
