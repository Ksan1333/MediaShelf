namespace MediaShelf.App.ViewModels;

/// <summary>
/// ビュワーだけのモード（v1.13.0。2026-11-11 ユーザー希望「このように起動した場合は起動時のバックグラウンド処理を省略してください。
/// 完全ビュワーモードにしてください。戻るボタンかホームボタンを押したらMediaShelfとして動かしてください」）。
/// エクスプローラーなどからファイルを渡されて起動したときは、ライブラリの読み込み・再走査・自動のタグを始めず、渡されたファイルだけを開く。
/// 「一覧に戻る」・Esc・プレイヤーを閉じる・左上の MediaShelf を押したら、ふつうの MediaShelf として動き始める。
/// </summary>
public partial class ShellViewModel
{
    private Func<Task>? _startLibrary;

    /// <summary>ビュワーだけのモードか（ライブラリをまだ読み込んでいない）。</summary>
    public bool IsViewerOnly => _startLibrary is not null;

    /// <summary>ビュワーだけのモードにする。start はふつうの MediaShelf として動き始める処理（ライブラリの読み込みなど）。</summary>
    public void EnterViewerOnly(Func<Task> start)
    {
        _startLibrary = start;
        OnPropertyChanged(nameof(IsViewerOnly));
    }

    /// <summary>ビュワーだけのモードを終えて、ふつうの MediaShelf として動き始める（一度だけ）。</summary>
    public Task LeaveViewerOnlyAsync()
    {
        if (_startLibrary is not { } start)
            return Task.CompletedTask;
        _startLibrary = null;
        OnPropertyChanged(nameof(IsViewerOnly));
        return start();
    }

    /// <summary>ビュワーだけのモードで開いたあと、アプリ内で何も開けなかった（既定のアプリで開いた・見つからない）ときは、ふつうの MediaShelf にする。</summary>
    public Task LeaveViewerOnlyIfNothingOpenAsync() =>
        IsViewerOnly && Viewer is null && !IsVideoOpen && !IsContentsOpen ? LeaveViewerOnlyAsync() : Task.CompletedTask;

    /// <summary>左上の MediaShelf: 開いているビューア・プレイヤーを閉じてホームへ（ビュワーだけのモードなら、ふつうの MediaShelf として動き始める）。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task GoHome()
    {
        if (IsContentsOpen)
            LeaveContents();
        if (IsVideoOpen)
            ClosePlayerToList();
        if (Viewer is not null)
            CloseViewer();
        ShowHome();
        await LeaveViewerOnlyAsync();
    }
}
