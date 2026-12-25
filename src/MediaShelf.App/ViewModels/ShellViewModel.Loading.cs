namespace MediaShelf.App.ViewModels;

/// <summary>
/// 読み込み中の印（2026-11-12 ユーザー希望「読み込み中はローディングインジケーターを入れるような処理をすべての画面を対象に入れて」）。
/// 作品を開く・ライブラリを読む・ホームの記録を読むなど、待たせる読み込みの間、画面の上に「〇〇を読み込んでいます」と回る印を出す
/// （0.3 秒以上続いたときだけ。印は押せず、ほかの操作はそのまま使える）。
/// 長い作業（走査・バックアップ・重複など）は今まで通り「裏の作業」（<see cref="BeginActivity"/>）に出す。
/// </summary>
public partial class ShellViewModel
{
    private readonly List<LoadingScope> _loadings = [];

    /// <summary>読み込み中か（1 つ以上）。</summary>
    public bool IsLoading => _loadings.Count > 0;

    /// <summary>出す文（いちばん新しい読み込み）。</summary>
    public string? LoadingText => _loadings.Count > 0 ? _loadings[^1].Text : null;

    /// <summary>読み込みを始める。終わったら Dispose する（using で囲む）。画面のスレッドで呼ぶ。</summary>
    public IDisposable BeginLoading(string text)
    {
        var scope = new LoadingScope(this, text);
        _loadings.Add(scope);
        RaiseLoading();
        return scope;
    }

    private void EndLoading(LoadingScope scope)
    {
        if (_loadings.Remove(scope))
            RaiseLoading();
    }

    private void RaiseLoading()
    {
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(LoadingText));
    }

    private sealed class LoadingScope(ShellViewModel owner, string text) : IDisposable
    {
        public string Text { get; } = text;

        public void Dispose() => owner.EndLoading(this);
    }
}
