using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Creators;

/// <summary>作者の画面が使う、集めるの部品（どの窓も同じもの）。</summary>
internal sealed class CreatorTools(Store store, CreatorAutoFill avatars, SiteIconLoader siteIcons, CreatorWorksMover mover)
{
    public Store Store => store;
    public CreatorAutoFill Avatars => avatars;
    public SiteIconLoader SiteIcons => siteIcons;
    public CreatorWorksMover Mover => mover;

    /// <summary>作者の登録が変わった（どの窓の一覧も読み直す）。</summary>
    public event Action? Changed;

    public void RaiseChanged() => Changed?.Invoke();
}

/// <summary>
/// 作者別の元になるもの（窓ごとに 1 つ）: 集めるの記録を裏で読んで一覧（<see cref="Book"/>）を作り、登録・編集・統合などの操作を行う。
/// 棚（<see cref="ArtistsPage"/>）・サイドバーの一覧・作者のページの見出しが、同じものを使う。
/// </summary>
internal sealed partial class CreatorDesk
{
    private readonly ShellViewModel shell;
    private readonly CreatorTools tools;
    private readonly Action<string> openUrl;
    private readonly Action<string, string, string> bulk;
    private int version;
    private bool isStale = true;

    /// <param name="openUrl">URL を集めるの画面で開く（対応サイトはそのサイトの画面、ほかはいつものブラウザー）。</param>
    /// <param name="bulk">サイトの画面の「まとめて保存」を始める（提供元・作者ページの URL・名前）。</param>
    public CreatorDesk(ShellViewModel shell, CreatorTools tools, Action<string> openUrl, Action<string, string, string> bulk)
    {
        (this.shell, this.tools, this.openUrl, this.bulk) = (shell, tools, openUrl, bulk);
        Book = new CreatorBook(tools.Avatars.HasAvatar)
        {
            Filter = new CreatorFilter(Review: Saved<CreatorReviewFilter>(SettingKeys.CreatorReview), Sort: Saved<CreatorSort>(SettingKeys.CreatorSort)),
        };
        tools.Changed += Reread;
        // 作品を読み直したら（走査・保存したものの取り込み）、手元の作品の数と絵も
        shell.AuthorsRebuilt += OnAuthorsRebuilt;
        shell.PropertyChanged += OnShellChanged;
    }

    /// <summary>窓を閉じた。</summary>
    public void Close()
    {
        tools.Changed -= Reread;
        shell.AuthorsRebuilt -= OnAuthorsRebuilt;
        shell.PropertyChanged -= OnShellChanged;
        version++;
    }

    public CreatorBook Book { get; }

    /// <summary>確認の窓を出す窓。</summary>
    public Func<Window?> Owner { get; set; } = () => null;

    /// <summary>一覧を作り直した・並べ直した（true なら、棚をいちばん上から出す）。</summary>
    public event Action<bool>? Arranged;

    /// <summary>一覧を 1 度でも作ったか（まだなら、読み込み中の印を出す）。</summary>
    public bool IsLoaded { get; private set; }

    public Store Store => tools.Store;

    /// <summary>大きく見せるときの、細かいアイコン（保存してあるものを裏で読む。なければ null）。</summary>
    public Task<ImageSource?> LargeAvatarAsync(ArtistRow row, int width) => tools.Avatars.DecodeAsync(row.Creator.Id, width);

    /// <summary>アカウントのサイトのアイコン（なければ裏で取りに行き、取れたら渡す）。</summary>
    public void LoadIcon(AccountRef account, Action<ImageSource?> set) => tools.SiteIcons.Load(account, set);

    private void Say(string text) => shell.StatusText = text;

    private T Saved<T>(string key) where T : struct, Enum => Enum.TryParse<T>(Store.GetSetting(key), out var value) ? value : default;

    // ───────────── 読み込み ─────────────

    /// <summary>作者別か、作者のページを出している。</summary>
    private bool IsShown => shell.IsArtistsPage || shell.ShowAuthorParts;

    private void OnAuthorsRebuilt(object? sender, EventArgs e)
    {
        if (waiting != version) // 索引を待っている読み直しがあれば、それがこのあと新しい索引で並べる
            Reread();
    }

    /// <summary>索引ができるのを待っている読み直し（version）。なければ -1。</summary>
    private int waiting = -1;

    /// <summary>作者別と作者のページの間を行き来している間は、読み直さない。ほかの画面へ移ったら、次に戻ったときに（その間に保存したものもあるので）。</summary>
    private void OnShellChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.EventState) && IsLoaded)
        {
            Book.SetEvents(shell.EventState);
            Book.Arrange();
            RaiseArranged(toTop: false);
        }
        if (e.PropertyName != nameof(ShellViewModel.SelectedNav))
            return;
        if (!shell.IsAuthorView)
            viewing = null;
        if (!IsShown)
        {
            isStale = true;
            return;
        }
        if (IsLoaded)
        {
            ShowInList();
            NoteViewed();
        }
        Refresh();
    }

    /// <summary>今開いていて、見た日時をもう残した作者のページの名前。</summary>
    private string? viewing;

    /// <summary>作者のページを開いたら、見た日時を残す（画像の作品は、開いた記録がないので）。棚の場所は、次に並べ直すときに変わる。</summary>
    private void NoteViewed()
    {
        if (!shell.IsAuthorView || shell.AuthorViewName is not { Length: > 0 } name || name == viewing)
            return;
        viewing = name;
        if (Book.FindByName(name) is not { Data.Id: var id } row)
            return;
        row.SeenAt = DateTime.UtcNow;
        if (SynchronizationContext.Current is DispatcherSynchronizationContext)
            _ = Task.Run(() => Store.RecordCreatorViewed(id));
        else
            Store.RecordCreatorViewed(id);
    }

    /// <summary>作者のページの人が絞り込みで隠れていたら、絞り込みをやめる（ほかの画面から開いた人でも、前・次とサイドバーの一覧を使えるように）。</summary>
    private void ShowInList()
    {
        if (shell.IsAuthorView && Book.FindByName(shell.AuthorViewName) is { } row && Book.People.Contains(row) && !Book.Shown.Contains(row))
            SetFilter(new CreatorFilter(Sort: Book.Filter.Sort));
    }

    /// <summary>出しているときは読み直し、出していないときは、次に出すときに読み直す。</summary>
    private void Reread()
    {
        isStale = true;
        Refresh();
    }

    /// <summary>画面に出た: 前に読んでから変わっていれば、裏で読み直す。</summary>
    public void Refresh()
    {
        if (IsShown && isStale)
            _ = LoadAsync();
    }

    /// <summary>
    /// 記録を裏で読んでから、一覧を作り直す（2026-11-20 フリーズ対策 #2。前は画面のスレッドで読んでいて、作者別を開くと止まっていた）。
    /// 手元の作者の索引を裏で作っていれば、できるまで待つ。読んでいる間にもう一度読み直しを始めたら、前の結果は使わない。
    /// </summary>
    public async Task LoadAsync()
    {
        var now = ++version;
        isStale = false;
        var isOnScreen = SynchronizationContext.Current is DispatcherSynchronizationContext; // テスト（画面のスレッドでない）では、その場で読む
        var records = isOnScreen ? await Task.Run(() => CreatorBook.Read(Store, shell.OpenedWorks())) : CreatorBook.Read(Store, shell.OpenedWorks());
        if (now == version)
            shell.UseRegisteredAuthors(records.Creators); // 名前・サークル名が変わっていれば、作品をつなぎ直す
        while (isOnScreen && shell.IsBuildingAuthors && now == version)
        {
            waiting = now;
            await shell.WhenAuthorsBuilt();
        }
        if (waiting == now)
            waiting = -1;
        if (now != version)
            return;
        if (isOnScreen && !IsShown)
        {
            isStale = true; // 待っている間にほかの画面へ移った: 次に出たときに
            return;
        }
        UiActivity.Mark("CreatorDesk.Load"); // 2026-11-20 フリーズ対策の見張り
        Book.Fill(records, shell);
        foreach (var row in Book.People.Where(p => p.IsRegistered))
            tools.Avatars.Apply(row);
        var isFirst = !IsLoaded;
        IsLoaded = true;
        if (isFirst)
            ShowInList();
        NoteViewed();
        RaiseArranged(toTop: false);
    }

    // ───────────── 絞り込み・並べ方 ─────────────

    /// <summary>絞り込みか並べ方を変える。確かめる絞り込みと並べ方は、次に開いたときのために覚える。</summary>
    public void SetFilter(CreatorFilter filter)
    {
        if (filter == Book.Filter)
            return;
        if (filter.Sort != Book.Filter.Sort)
            Store.SetSetting(SettingKeys.CreatorSort, filter.Sort.ToString());
        if (filter.Review != Book.Filter.Review)
            Store.SetSetting(SettingKeys.CreatorReview, filter.Review.ToString());
        Book.Filter = filter;
        Book.Arrange();
        RaiseArranged(toTop: true);
    }

    /// <summary>棚の見出しの右のボタン（ほかの人を見る・見る・畳む）。</summary>
    public void PressSection(ShelfAction action)
    {
        Book.Press(action);
        RaiseArranged(toTop: false);
    }

    private void RaiseArranged(bool toTop)
    {
        // 2026-11-13: 人数は、ほかの画面の件数と同じ場所（下の帯）に出す
        var shown = Book.Shown.Count;
        shell.ArtistsCountText = Book.Filter.Scope == CreatorScope.Unregistered ? $"未登録 {shown:N0} 人"
            : shown == Book.People.Count ? $"{shown:N0} 人" : $"{Book.People.Count:N0} 人（表示 {shown:N0} 人）";
        Arranged?.Invoke(toTop);
        shell.OnCreatorsArranged();
    }

    /// <summary>作者別で、そのタグの作者だけを見る（作者のページのタグを押したとき）。</summary>
    public void ShowTag(string tag)
    {
        SetFilter(new CreatorFilter(Tag: tag, Sort: Book.Filter.Sort));
        shell.ShowNavPage(ShellViewModel.AuthorsLabel);
    }

    // ───────────── 作者のページを開く ─────────────

    public void Open(ArtistRow row) => shell.OpenAuthorByName(row.Name);

    public void OpenInNewTab(ArtistRow row) => shell.OpenAuthorNameInNewTab(row.Name);
}
