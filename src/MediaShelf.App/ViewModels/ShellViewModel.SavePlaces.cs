using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>サイトの「入れるメディア」の選び方 1 つ。MediaId が null なら MediaShelf に任せる。</summary>
public sealed record SaveMediaChoice(string? MediaId, string Name, string Folder);

// ---- フォルダーと保存先を MediaShelf に任せる（2026-12-17）----
// ユーザー希望「フォルダ追加の部分を完全にMediaShelfに任せる形でやりたい。あと保存先のフォルダ指定もこちらで一切考慮せずやりたい。
// ただ例外的に指定することもできるっていうのが良い。設定画面にいって設定するのではなく、メディア画面やサイト画面で設定できると楽」。
// - メディアは名前を決めるだけで足せる。フォルダーは「置き場所」（LibraryHomePath）の中に MediaShelf が作る。
// - サイトは保存先のフォルダーではなく「入れるメディア」で覚える。メディアのフォルダーを動かしても、保存先を直さなくてよい。
// - どちらも、今あるフォルダーや別の場所を例外として指定できる（SettingKeys.SaveFolderFor が先）。
public sealed partial class ShellViewModel
{
    /// <summary>自分で決めた置き場所（分けた窓とも同じものを使う。窓ごとに持つと、あとで設定を書いた窓が前の値に戻してしまう）。</summary>
    internal sealed class ChosenHome
    {
        public string? Path { get; set; }
    }

    private ChosenHome _libraryHome = new();

    /// <summary>
    /// メディアがまだないときの置き場所の選び方（今あるメディアのドライブ → 場所）。本体だけが渡す（AppComposition）。
    /// テスト・見本の画面では渡さないので、本物のドライブにフォルダーを作らない（置き場所が決まらなければ、フォルダーなしで足す）。
    /// </summary>
    public Func<string?, string?>? FallbackLibraryHome { get; init; }

    /// <summary>見本の画面: 架空の置き場所（設定には書かない）。</summary>
    internal void UseLibraryHomeForSnapshot(string path) => _libraryHome.Path = path;

    /// <summary>メディアのフォルダーを作る場所を、自分で決めてあるか。</summary>
    public bool IsLibraryHomeChosen => _libraryHome.Path is not null;

    /// <summary>メディアのフォルダーを作る場所（決めていなければ MediaShelf が選ぶ。決められなければ null）。</summary>
    public string? LibraryHomePath => _libraryHome.Path ?? AutoLibraryHome();

    /// <summary>
    /// 置き場所の選び方: 今のメディアのフォルダーがいちばん多く並んでいる場所（2 つ以上）。なければ、今あるメディアのドライブか、空きのいちばん多いドライブの MediaShelf。
    /// </summary>
    private string? AutoLibraryHome()
    {
        var folders = _media.Where(m => !m.Hidden).SelectMany(m => m.Folders).Select(FullPathOfMediaFolder).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var parent = folders.Select(Path.GetDirectoryName).OfType<string>()
            .Where(p => !folders.Any(f => IsSameOrInside(p, f))) // メディアのフォルダーの中には作らない（ほかのメディアに混ざる）
            .GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key.Length)
            .FirstOrDefault()?.Key;
        if (parent is not null)
            return parent;
        return FallbackLibraryHome?.Invoke(folders.Select(Path.GetPathRoot).FirstOrDefault(r => !string.IsNullOrEmpty(r)));
    }

    /// <summary>本体の置き場所の選び方: 今あるメディアのドライブか、空きのいちばん多いドライブの MediaShelf（Windows のドライブならユーザーのフォルダーの中）。</summary>
    public static string DefaultLibraryHome(string? mediaDrive)
    {
        var drive = mediaDrive ?? RoomiestDrive();
        return drive is null || string.Equals(drive, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MediaShelf")
            : Path.Combine(drive, "MediaShelf");
    }

    private static string? RoomiestDrive() => Roomiest.Value;

    /// <summary>ドライブに聞くのは、起動してから 1 回だけ（置き場所は画面に出すたびに読まれ、眠っている HDD は回り出すまで返らない）。</summary>
    private static readonly Lazy<string?> Roomiest = new(ReadRoomiestDrive);

    private static string? ReadRoomiestDrive()
    {
        try
        {
            return DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault()?.Name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>メディアの対象フォルダーの今のフルパス（つながっていない・なくなったなら null）。</summary>
    internal string? FullPathOfMediaFolder(MediaFolder folder) =>
        _roots.FirstOrDefault(r => r.Root.Id == folder.RootId) is { State: RootState.Online, CurrentPath: { } root }
            ? folder.RelativePath.Length == 0 ? root : Path.Combine(root, folder.RelativePath)
            : null;

    /// <summary>新しいメディアのフォルダーを作る場所（同じ名前のフォルダーがあれば、それをそのまま使う）。</summary>
    public string? NewMediaFolderPath(string name) =>
        LibraryHomePath is not { } home ? null : Path.Combine(home, FileNames.Sanitize(name) is { Length: > 0 } safe ? safe : "メディア");

    /// <summary>新しいメディアのフォルダーを作る（できなければ状態欄に理由を出して null）。</summary>
    private async Task<MediaFolder?> CreateMediaFolderAsync(string name)
    {
        if (NewMediaFolderPath(name.Trim()) is not { } path)
            return null;
        try
        {
            await _drives.QueryAsync(() => Directory.CreateDirectory(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            StatusText = $"フォルダーを作れませんでした（{path}）：{e.Message}";
            return null;
        }
        return ToPickedMediaFolder(path);
    }

    /// <summary>「置き場所を変える」: これから作るメディアのフォルダーの場所（今あるフォルダーは動かさない）。</summary>
    [RelayCommand]
    private void PickLibraryHome()
    {
        if (_dialogs.PickFolder("メディアのフォルダーを作る場所を選ぶ") is { } folder)
            SetLibraryHome(folder);
    }

    /// <summary>「おまかせに戻す」。</summary>
    [RelayCommand]
    private void ResetLibraryHome() => SetLibraryHome(null);

    internal void SetLibraryHome(string? folder)
    {
        _libraryHome.Path = string.IsNullOrWhiteSpace(folder) ? null : Path.TrimEndingDirectorySeparator(folder);
        OnPropertyChanged(nameof(LibraryHomePath));
        OnPropertyChanged(nameof(IsLibraryHomeChosen));
        SaveSettings();
        StatusText = $"これから作るメディアのフォルダーは「{LibraryHomePath}」に置きます（今あるフォルダーは動かしません）";
    }

    // ---- サイトの入れるメディア

    /// <summary>入れるメディアを選べる提供元（設定の一覧の並び）と、任せたときに合うメディアの開き方。</summary>
    public static IReadOnlyList<(string Source, string Name, MediaKind Kind)> SaveSources { get; } =
    [
        (Sources.Rule34Video, "Rule34Video", MediaKind.Video),
        (Sources.Hitomi, "hitomi.la", MediaKind.Manga),
        (Sources.Nhentai, "nhentai", MediaKind.Manga),
        (Sources.Pawchive, "Pawchive", MediaKind.Image),
        (Sources.Pixiv, "pixiv", MediaKind.Image),
        (Sources.X, "X", MediaKind.Image),
        (Sources.Misskey, "Misskey", MediaKind.Image),
        (Sources.Dlsite, "DLsite 音声・その他", MediaKind.Audio),
        (Dlsite.SettingSource(Dlsite.Manga), "DLsite マンガ・CG", MediaKind.Manga),
        (Dlsite.SettingSource(Dlsite.Video), "DLsite 動画", MediaKind.Video),
        (Sources.AsmrOne, "ASMR Online", MediaKind.Audio),
        (Sources.Booth, "BOOTH", MediaKind.Manga), // 音声・動画の商品は、中身に合うメディアへ（KindOfSource）
        (Sources.YouTube, "YouTube", MediaKind.Video),
    ];

    /// <summary>出しているメディア（入れるメディアの候補）。</summary>
    public IReadOnlyList<SaveMediaChoice> SaveMediaChoices =>
        [.. _media.Where(m => !m.Hidden).Select(m => new SaveMediaChoice(m.Id, m.Name, MediaHome(m) ?? ""))];

    /// <summary>
    /// 任せたときに入れるメディア: Pawchive はファンサイト、ほかは開き方の合う初めのメディア（基本メディアが先。フォルダーのあるものが先）。
    /// </summary>
    internal MediaDefinition? AutoSaveMedia(string source)
    {
        var shown = _media.Where(m => !m.Hidden).ToList();
        if (source == Sources.Pawchive && shown.FirstOrDefault(m => m.BuiltinKey == BuiltinMedia.Fan) is { } fan)
            return fan;
        if (KindOfSource(source) is not { } kind)
            return null;
        return shown.Where(m => m.OpenAs == kind && m.BuiltinKey != BuiltinMedia.Fan)
            .OrderBy(m => m.Folders.Count == 0).ThenBy(m => !m.IsBuiltin)
            .FirstOrDefault();
    }

    private static MediaKind? KindOfSource(string source) =>
        source == Booth.SettingSource(Booth.Audio) ? MediaKind.Audio
        : source == Booth.SettingSource(Booth.Video) ? MediaKind.Video
        : SaveSources.FirstOrDefault(s => s.Source == source) is { Name: not null } known ? known.Kind : null;

    /// <summary>
    /// 入れるメディアのフォルダー（Store.MediaFolder）。mediaId が null なら任せる。メディアがなければ null。
    /// フォルダーのないメディアなら、これから作る場所を返す（作るのは EnsureSaveFolderAsync）。どのスレッドからも呼ぶ（一覧は読むだけ）。
    /// </summary>
    public string? SaveFolderOf(string source, string? mediaId)
    {
        var media = mediaId is null ? AutoSaveMedia(source) : _media.FirstOrDefault(m => m.Id == mediaId && !m.Hidden);
        return media is null ? null : MediaHome(media);
    }

    /// <summary>
    /// メディアに新しく入れるときの場所: 対象フォルダーのうち、置き場所の中のもの、なければ初めのもの。
    /// 対象フォルダーがないか、どれもなくなっていれば、これから作る場所。ドライブがつながっていなければ前の場所（別の場所へは入れない）。
    /// </summary>
    internal string? MediaHome(MediaDefinition media)
    {
        var online = media.Folders.Select(FullPathOfMediaFolder).OfType<string>().ToList();
        if (online.Count > 0)
            return (LibraryHomePath is { } home ? online.FirstOrDefault(f => IsSameOrInside(f, home)) : null) ?? online[0];
        foreach (var folder in media.Folders)
        {
            if (_roots.FirstOrDefault(r => r.Root.Id == folder.RootId) is { State: RootState.Offline, Root: { LastMountPath: { } mount } root })
                return Path.Combine(mount, root.RelativeRoot, folder.RelativePath);
        }
        return NewMediaFolderPath(media.Name);
    }

    /// <summary>メディアに入れる場所がまだなければ作り、対象フォルダーに足す（保存を始める前・入れるメディアを選んだとき）。</summary>
    public async Task<bool> EnsureMediaFolderAsync(string mediaId)
    {
        if (_media.FirstOrDefault(m => m.Id == mediaId) is not { } media)
            return false;
        if (media.Folders.Any(f => FullPathOfMediaFolder(f) is not null || _roots.Any(r => r.Root.Id == f.RootId && r.State == RootState.Offline)))
            return true;
        if (await CreateMediaFolderAsync(media.Name) is not { } made)
            return false;
        return await SaveMediaAsync(media.Id, ToRequest(media) with { Folders = [.. media.Folders, made], ExcludedFolders = null });
    }

    /// <summary>
    /// 自分では決めておらず、DLsite の入れ先をそのまま使う提供元か（ASMR Online・DLsite のマンガと動画。CreatorFolders.DlsiteRoot・AsmrOneRoot と同じ順）。
    /// </summary>
    internal static bool FollowsDlsite(Store store, string source) =>
        (source == Sources.AsmrOne || source == Dlsite.SettingSource(Dlsite.Manga) || source == Dlsite.SettingSource(Dlsite.Video))
        && !HasOwnPlace(store, source) && HasOwnPlace(store, Sources.Dlsite);

    private static bool HasOwnPlace(Store store, string source) =>
        store.GetSetting(SettingKeys.SaveFolderFor(source)) is not null || store.GetSetting(SettingKeys.SaveMediaFor(source)) is not null;

    private readonly SemaphoreSlim _saveFolderGate = new(1, 1);

    /// <summary>提供元に入れる先のメディアがフォルダーを持っていなければ作る（保存を始めるときに呼ぶ。同時に始まっても 1 つずつ）。</summary>
    public async Task EnsureSaveFolderAsync(Store store, string source)
    {
        await _saveFolderGate.WaitAsync();
        try
        {
            if (FollowsDlsite(store, source))
                source = Sources.Dlsite;
            // BOOTH の設定は 1 つで、中身の種類は任せたときだけ見る
            var setting = source.StartsWith(Sources.Booth + "_", StringComparison.Ordinal) ? Sources.Booth : source;
            if (store.GetSetting(SettingKeys.SaveFolderFor(setting)) is not null)
                return;
            var chosen = store.GetSetting(SettingKeys.SaveMediaFor(setting));
            if (chosen is null && store.GetSetting(SettingKeys.SaveFolder) is not null)
                return;
            var media = chosen is null or SettingKeys.AutoMedia ? AutoSaveMedia(source) : _media.FirstOrDefault(m => m.Id == chosen && !m.Hidden) ?? AutoSaveMedia(source);
            if (media is not null)
                await EnsureMediaFolderAsync(media.Id);
        }
        finally
        {
            _saveFolderGate.Release();
        }
    }

    /// <summary>提供元の入れるメディアを選ぶ（null なら MediaShelf に任せる）。例外として指定していた場所はやめる。</summary>
    public async Task SetSaveMediaAsync(Store store, string source, string? mediaId)
    {
        store.SetSetting(SettingKeys.SaveFolderFor(source), null);
        store.SetSetting(SettingKeys.SaveMediaFor(source), mediaId ?? SettingKeys.AutoMedia);
        await EnsureSaveFolderAsync(store, source);
        var media = mediaId is null ? AutoSaveMedia(source) : _media.FirstOrDefault(m => m.Id == mediaId);
        var name = SaveSources.FirstOrDefault(s => s.Source == source).Name ?? Sources.DisplayName(source);
        StatusText = media is null ? $"{name}：入れる場所がありません"
            : $"{name} で保存したものは「{media.Name}」に入れます（{MediaHome(media)}）";
    }

    /// <summary>今の入れ先の言い方（「エロ同人誌」・「場所を指定: D:\…」）。</summary>
    public string DescribeSavePlace(Store store, string source)
    {
        if (store.GetSetting(SettingKeys.SaveFolderFor(source)) is { } own)
            return own;
        if (FollowsDlsite(store, source))
            return "DLsite と同じ";
        var chosen = store.GetSetting(SettingKeys.SaveMediaFor(source));
        if (chosen is null && store.GetSetting(SettingKeys.SaveFolder) is { } common)
            return common;
        if (chosen is not (null or SettingKeys.AutoMedia) && _media.FirstOrDefault(m => m.Id == chosen && !m.Hidden) is { } media)
            return media.Name;
        return source == Sources.Booth ? "中身に合うメディア（おまかせ）" : AutoSaveMedia(source) is { } auto ? $"{auto.Name}（おまかせ）" : "";
    }

    /// <summary>
    /// 前の版で指定した保存先のうち、メディアのフォルダーと同じ場所のものを、入れるメディアに読み替える（1 回だけ。保存する場所は変わらない）。
    /// </summary>
    internal void AdoptSaveFolders(Store store)
    {
        if (store.GetSetting(SettingKeys.SaveMediaMigrated) is not null || _roots.Count == 0 || _media.Count == 0)
            return; // ライブラリをまだ読んでいなければ、次に開いたときに
        foreach (var (source, _, _) in SaveSources)
        {
            if (store.GetSetting(SettingKeys.SaveFolderFor(source)) is not { } folder)
                continue;
            var same = _media.FirstOrDefault(m => !m.Hidden && MediaHome(m) is { } home
                && string.Equals(Path.TrimEndingDirectorySeparator(home), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase));
            if (same is null)
                continue; // メディアの外（例外として指定した場所）はそのまま
            store.SetSetting(SettingKeys.SaveMediaFor(source), same.Id);
            store.SetSetting(SettingKeys.SaveFolderFor(source), null);
        }
        store.SetSetting(SettingKeys.SaveMediaMigrated, "true");
    }

    // ---- メディアの画面からの設定

    /// <summary>右クリックのメニューに「このメディアの設定…」を出す（メディアの中・メディアのカード）。</summary>
    public bool CardIsMedia => _menuCard is GroupCard { MediaId: { } id } && _media.Any(m => m.Id == id);

    /// <summary>背景のメニューに「このメディアの設定…」を出す（1 つのメディアを開いているとき）。</summary>
    public bool BackgroundHasMediaSettings => !IsInboxPage && OpenedMediaId is not null;

    /// <summary>背景のメニューに「メディアを足す…」を出す（メディア別のカードの一覧）。</summary>
    public bool BackgroundCanAddMedia => ShowMediaTree;

    private string? OpenedMediaId => IsGalleryPage ? _openMedia ?? CurrentMedia?.Id : null;

    [RelayCommand]
    private Task EditOpenedMediaAsync() => EditMediaInDialogAsync(OpenedMediaId);

    [RelayCommand]
    private Task EditCardMediaAsync(object? card) => EditMediaInDialogAsync((card as GroupCard ?? _menuCard as GroupCard)?.MediaId);

    /// <summary>メディアの設定を窓で開いて保存する（設定の画面の行で開くものと同じ中身）。</summary>
    public async Task EditMediaInDialogAsync(string? mediaId)
    {
        if (mediaId is null || MediaRows.FirstOrDefault(r => r.Media.Id == mediaId) is not { } row || BeginMediaEdit(row) is not { } session)
            return;
        if (_dialogs.EditMediaSettings(session.Heading, session.Initial, session.Defaults, session.Validate, session.Options) is { } request)
            await ApplyMediaEditAsync(session, request);
    }
}
