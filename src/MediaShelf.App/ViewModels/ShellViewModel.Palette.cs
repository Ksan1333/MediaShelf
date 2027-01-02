using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>新しいタブの窓の 1 行。Run の引数は「新しいタブで開くか」。</summary>
public sealed record PaletteRow(string Glyph, string Title, string Detail, string Hint, Action<bool> Run)
{
    /// <summary>Tab を押したときに、入力欄に入れる続き（フォルダー）。</summary>
    public string? Complete { get; init; }
}

// ---- 新しいタブの窓（2026-12-16 ユーザー希望「タブを追加しようとするとこんなのが出るのが良い」）----
// 入力欄と行だけの小さな窓。何も打たなければ、今のフォルダー・開いているタブ・最近使ったフォルダー・お気に入り。
// 打つと、画面・フォルダー・作者・タグ・作品を探す。パスを打つとその中のフォルダーを、「>」で始めると操作を出す。
public sealed partial class ShellViewModel
{
    private const int MaxRecentFolders = 12;

    private const int MaxPaletteRows = 40;

    [ObservableProperty]
    public partial bool IsPaletteOpen { get; set; }

    [ObservableProperty]
    public partial string PaletteText { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<PaletteRow> PaletteRows { get; private set; } = [];

    [ObservableProperty]
    public partial int PaletteIndex { get; set; }

    /// <summary>Enter で今のタブに開くか（「場所を入力して開く」Ctrl+L のとき。Shift で逆）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PaletteFooter))]
    public partial bool PaletteInPlace { get; private set; }

    public string PaletteFooter => PaletteInPlace ? "Enter 開く　　Shift+Enter 新しいタブで開く　　Tab 続きを入れる　　Esc 閉じる"
        : "Enter 新しいタブで開く　　Shift+Enter 今のタブで開く　　Tab 続きを入れる　　Esc 閉じる";

    /// <summary>「>」の操作を選んだ（中身は、画面がキーを押したときと同じ道で行う）。</summary>
    public event Action<Shortcut>? ShortcutRequested;

    /// <summary>最近使ったフォルダー（新しい順）。</summary>
    private readonly List<string> _recentFolders = [];

    private int _paletteVersion;

    /// <summary>パスの中のフォルダーを読み終わるまで（テスト・画面の書き出し用）。</summary>
    public Task PaletteLoading { get; private set; } = Task.CompletedTask;

    /// <summary>＋・Ctrl+T。</summary>
    [RelayCommand]
    private void OpenPalette() => ShowPalette("", inPlace: false);

    public void ShowPalette(string text, bool inPlace)
    {
        PaletteInPlace = inPlace;
        PaletteText = text;
        RefreshPalette();
        IsPaletteOpen = true;
    }

    /// <summary>Ctrl+L: 今のフォルダーの場所を入れて開く。</summary>
    public void ShowPathPalette() =>
        ShowPalette(IsFolderMode && _location is { IsDisk: true, Path.Length: > 0 } here ? here.Path.TrimEnd('\\') + "\\" : "", inPlace: true);

    partial void OnPaletteTextChanged(string value)
    {
        if (IsPaletteOpen)
            RefreshPalette();
    }

    public void MovePalette(int step)
    {
        if (PaletteRows.Count > 0)
            PaletteIndex = (PaletteIndex + step + PaletteRows.Count) % PaletteRows.Count;
    }

    /// <summary>選んだ行を開く。other は Shift を押している（新しいタブと今のタブが逆になる）。</summary>
    public void RunPalette(bool other)
    {
        if (PaletteRows.ElementAtOrDefault(PaletteIndex) is not { } row)
            return;
        IsPaletteOpen = false;
        row.Run(PaletteInPlace == other || IsMediaListVisible); // 作品を開いている間は、その作品を閉じずに新しいタブで
    }

    public void CompletePalette()
    {
        if (PaletteRows.ElementAtOrDefault(PaletteIndex)?.Complete is { } path)
            PaletteText = path;
    }

    private void RefreshPalette()
    {
        var text = PaletteText.Trim().Trim('"');
        var version = ++_paletteVersion;
        PaletteLoading = Task.CompletedTask;
        if (text.StartsWith('>') || text.StartsWith('＞'))
            SetPaletteRows(CommandRows(text[1..]));
        else if (AsPath(text) is { } path)
            PaletteLoading = LoadPathRowsAsync(path, version);
        else if (WorkCodeOf(text) is { } code)
            PaletteLoading = LoadOwnedRowsAsync(code, version); // 作品の番号・URL: 持っているか（ShellViewModel.Owned.cs）
        else
            SetPaletteRows(text.Length == 0 ? StartRows() : FoundRows(text));
    }

    private void SetPaletteRows(IEnumerable<PaletteRow> rows)
    {
        PaletteRows = [.. rows.Take(MaxPaletteRows)];
        PaletteIndex = 0;
    }

    private IEnumerable<PaletteRow> StartRows()
    {
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (IsFolderMode && _location is { IsDisk: true, Path.Length: > 0 } here)
        {
            shown.Add(here.Path.TrimEnd('\\'));
            yield return FolderRow(here.Path, "今のフォルダー", glyph: "\uE710");
        }
        yield return PageRow(_nav.First(n => n.IsHome), "画面");
        foreach (var tab in ScreenTabs.Where(t => t != _activeTab).Take(6))
            yield return TabRow(tab);
        foreach (var path in _recentFolders.Where(p => shown.Add(p)).Take(5))
            yield return FolderRow(path, "最近使った", glyph: "\uE81C");
        foreach (var pin in _pinned.Where(p => shown.Add(p.Path.TrimEnd('\\'))))
            yield return FolderRow(pin.Path, PinnedGroup, pin.Name, PlaceGlyph(pin.Path));
        foreach (var node in PinnedFolders.Where(n => n.Place is not null))
            yield return new(node.Glyph!, node.Header, "", PinnedGroup, newTab => OpenPin(node, newTab));
    }

    private IEnumerable<PaletteRow> FoundRows(string text)
    {
        var words = SearchWords(text);
        foreach (var tab in ScreenTabs.Where(t => t != _activeTab && MatchesAll($"{t.Title} {t.Path}", words)).Take(5))
            yield return TabRow(tab);
        foreach (var page in _nav.Where(n => IsNavReachable(n) && (!n.IsTab || n.Host == CareLabel) && !n.IsTags && MatchesAll(n.Label, words)))
            yield return PageRow(page, page.IsMedia ? "メディア" : "画面");
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (string Path, string Name, string Hint)[] folders =
        [
            .. _pinned.Select(p => (p.Path, p.Name, PinnedGroup)),
            .. RegisteredFolderPaths().Select(p => (p, DiskName(p), "登録したフォルダー")),
            .. _recentFolders.Select(p => (p, DiskName(p), "最近使った")),
        ];
        foreach (var (path, name, hint) in folders.Where(f => MatchesAll(f.Name, words) && shown.Add(f.Path.TrimEnd('\\'))).Take(8))
            yield return FolderRow(path, hint, name);
        foreach (var name in AuthorNamesForPalette().Where(n => MatchesAll(n, words)).Take(10))
            yield return AuthorRow(name);
        foreach (var tag in TagItems.Where(t => MatchesAll(t.Name, words)).OrderByDescending(t => t.Name.Length == text.Length).Take(8))
            yield return TagRow(tag.Name);
        yield return new("\uE721", $"「{text}」の作品を探す", "ライブラリ全体から", "検索", newTab =>
        {
            if (newTab)
                AddTab(new ScreenTab { NavLabel = MediaHubLabel, Search = text });
            else
            {
                ShowNavPage(MediaHubLabel);
                SearchText = text;
            }
        });
        foreach (var row in CommandRows(text))
            yield return row;
    }

    private IEnumerable<string> AuthorNamesForPalette() =>
        (Creators?.Book.People.Select(p => p.Name) ?? []).Concat(AuthorItems.Select(a => a.Name)).Distinct(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<PaletteRow> CommandRows(string text)
    {
        var words = SearchWords(text);
        if (CanAddRoot() && MatchesAll("フォルダーを追加 読み込む 登録", words))
            yield return new("\uE8F4", "フォルダーを追加…", "中身を見て、動画・画像などに自動で分けます", "", _ => AddFoldersCommand.Execute(null));
        foreach (var shortcut in KeyMap.All.Where(s => s.CanChange && s.Id is not ("go.command" or "tab.new") && MatchesAll($"{s.Group} {s.Text}", words)))
            yield return new("\uE756", shortcut.Text, "", KeyMap.Of(shortcut)?.ToString() ?? "", _ => ShortcutRequested?.Invoke(shortcut));
        foreach (var section in SettingsSections.Where(s => !HidesSettings(s) && MatchesAll($"設定 {s}", words)))
            yield return new("\uE713", $"設定 › {section}", "", "設定", _ => ShowSettings(section));
        foreach (var (place, section) in SettingsPlaces.Where(p => !HidesSettings(p.Value) && MatchesAll($"設定 {p.Value} {p.Key}", words)))
            yield return new("\uE713", $"設定 › {section} › {place}", "", "設定", _ => ShowSettings(place));
    }

    private PaletteRow AuthorRow(string name) => new("\uE77B", name, "", "作者", newTab =>
    {
        if (newTab)
            OpenAuthorNameInNewTab(name);
        else
            OpenAuthorByName(name);
    });

    private PaletteRow TagRow(string name) => new("\uE8EC", name, "", "タグ", newTab =>
    {
        if (newTab)
            AddTab(new ScreenTab { NavLabel = TagViewPrefix + name });
        else
            OpenTagView(name);
    });

    private PaletteRow TabRow(ScreenTab tab) => new(tab.Glyph, tab.Title, tab.Path == tab.Title ? "" : tab.Path, "開いているタブ", _ => ActiveTab = tab);

    private PaletteRow PageRow(NavItem page, string hint) => new(page.Glyph, page.Label, "", hint, newTab =>
    {
        if (newTab)
            OpenNavInNewTab(page);
        else
            SelectedNav = page;
    });

    private PaletteRow FolderRow(string path, string hint, string? name = null, string? glyph = null) =>
        new(glyph ?? "\uE8B7", name ?? DiskName(path), name is null ? Path.GetDirectoryName(path.TrimEnd('\\')) ?? "" : path, hint, newTab => OpenFolderPath(path, newTab))
        {
            Complete = path.TrimEnd('\\') + "\\",
        };

    /// <summary>フォルダーをフォルダーの画面で開く（新しいタブか、今のタブ）。</summary>
    public void OpenFolderPath(string path, bool newTab)
    {
        var location = FolderLocation.OnDisk(path);
        if (newTab && _nav.FirstOrDefault(n => n.IsFolderBrowser) is { } folders)
            AddTab(new ScreenTab { NavLabel = folders.Label, Location = location });
        else
            OpenDiskNodeFromSidebar(location);
    }

    // ---- パス ----

    /// <summary>パスとして読むか（C:\… ・ \\サーバー\… ・ %USERPROFILE% など）。</summary>
    internal static string? AsPath(string text)
    {
        if (text.StartsWith('%'))
            text = Environment.ExpandEnvironmentVariables(text);
        text = text.Replace('/', '\\');
        return text.Length >= 2 && (char.IsAsciiLetter(text[0]) && text[1] == ':' || text.StartsWith(@"\\", StringComparison.Ordinal))
            ? text.Length == 2 && text[1] == ':' ? text + "\\" : text : null;
    }

    /// <summary>打った場所と、その続きのフォルダーを裏で読んで出す（ネットワークの場所で画面を止めない）。</summary>
    private async Task LoadPathRowsAsync(string text, int version)
    {
        var (isFolder, isFile, inside) = await Task.Run(() => ReadPath(text));
        if (version != _paletteVersion)
            return;
        var rows = new List<PaletteRow>();
        if (isFolder)
            rows.Add(FolderRow(text.Length > 3 ? text.TrimEnd('\\') : text, "この場所"));
        if (isFile)
            rows.Add(new("\uE8A5", Path.GetFileName(text), Path.GetDirectoryName(text) ?? "", "ファイルを開く", newTab => { _ = OpenFileAsync(text); }));
        rows.AddRange(inside.Select(p => FolderRow(p, "フォルダー")));
        SetPaletteRows(rows);
    }

    private static (bool IsFolder, bool IsFile, IReadOnlyList<string> Inside) ReadPath(string text)
    {
        try
        {
            var isFolder = Directory.Exists(text);
            var parent = text.EndsWith('\\') ? text : Path.GetDirectoryName(text);
            var typed = text.EndsWith('\\') ? "" : Path.GetFileName(text);
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, IgnoreInaccessible = true };
            IReadOnlyList<string> inside = parent is null || !Directory.Exists(parent) ? []
                : [.. Directory.EnumerateDirectories(parent, "*", options)
                    .Where(d => Path.GetFileName(d).Contains(typed, StringComparison.OrdinalIgnoreCase) && !string.Equals(d, text, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(d => !Path.GetFileName(d).StartsWith(typed, StringComparison.OrdinalIgnoreCase)).ThenBy(d => d, ExplorerOrder.Instance)
                    .Take(MaxPaletteRows - 1)];
            return (isFolder, !isFolder && File.Exists(text), inside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (false, false, []);
        }
    }

    // ---- 最近使ったフォルダー ----

    /// <summary>フォルダーの画面で開けたフォルダーを覚える（新しい順に 12 まで。ドライブのいちばん上は覚えない）。</summary>
    private void RememberRecentFolder(string path)
    {
        path = path.TrimEnd('\\');
        if (path.Length <= 3 || _recentFolders.FirstOrDefault() is { } last && string.Equals(last, path, StringComparison.OrdinalIgnoreCase))
            return;
        _recentFolders.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _recentFolders.Insert(0, path);
        if (_recentFolders.Count > MaxRecentFolders)
            _recentFolders.RemoveRange(MaxRecentFolders, _recentFolders.Count - MaxRecentFolders);
        SaveSettings();
    }
}
