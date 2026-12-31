namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの画面に出すブラウザのページ（<see cref="SitePage"/>・<see cref="LoginPage"/>）。上の段の ← → ⟳ と URL の欄・画面の上の帯（<see cref="RouteBar"/>）は、
/// 今出しているページの状態をここから読み、押されたらここへ渡す（2026-12-16。前はページごとに、自分のボタンの段と URL の段を持っていた）。
/// </summary>
internal interface ISiteScreen
{
    /// <summary>下のどれかが変わった。</summary>
    event Action? Changed;

    /// <summary>開いているページの URL（まだなければ空）。</summary>
    string Address { get; }

    bool CanGoBack { get; }
    bool CanGoForward { get; }

    /// <summary>ページを読み込んでいる（リンクを押してから、ページが届くまで）。</summary>
    bool IsLoading { get; }

    /// <summary>「〇〇に戻る」の〇〇（ほかのサイトのリンクから開いたときだけ）。</summary>
    string? ReturnLabel { get; }

    /// <summary>ページの中身。まだ届いていなければ null。</summary>
    PageBarState? Page { get; }

    /// <summary>取込リストを出しているか。</summary>
    bool IsList { get; }

    /// <summary>「見終わったら」のボタンを押してよいか。</summary>
    bool CanFinish { get; }

    /// <summary>作品のページの保存のボタンの文。</summary>
    string ItemLabel { get; }

    /// <summary>保存してある作品のページに出す文。</summary>
    string ItemDone => "保存済み";

    /// <summary>保存済みの作品も、手元のものと比べてからもう一度保存できるか。</summary>
    bool SavesAgain => false;

    /// <summary>保存先がまだ決まっていない。</summary>
    bool NeedsFolder { get; }

    /// <summary>保存先（「…」のメニューに出す）。決まっていなければ空。</summary>
    string FolderText { get; }

    void GoBack();
    void GoForward();
    void Reload();

    /// <summary>「〇〇に戻る」を押した。</summary>
    void ReturnNow();

    /// <summary>開いている作品を保存する（待機中・保存中なら取りやめる）。</summary>
    void PressItem();

    /// <summary>開いている作者のページを、作者に登録する。</summary>
    void RegisterCreator();

    void PickFolder();
    void OpenFolder();

    /// <summary>ページの中へ移る（URL の欄から離れるとき）。</summary>
    void FocusPage();
}
