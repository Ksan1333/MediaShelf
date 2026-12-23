using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;
using MediaShelf.Platform;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.App.ViewModels;

/// <summary>データの救出の画面の、今いる所。</summary>
public enum RecoveryStep
{
    /// <summary>作業のカード。</summary>
    Cards,
    /// <summary>取り出す（残っているファイル）。</summary>
    Files,
    Recycle,
    Deleted,
    Carved,
    /// <summary>複製する（画面は替わらず、カードの下に進み具合が出る）。</summary>
    Clone,
    /// <summary>外部ツールを別の窓で開く。</summary>
    Tool,
}

/// <summary>データの救出の作業のカード 1 枚。使えないときは同じ場所に淡色で残し、Note に理由を出す。</summary>
public sealed record RecoveryCard(string Title, string Glyph, string Note, bool IsUsable, RecoveryStep Step = RecoveryStep.Cards);

/// <summary>選び方の型のボタン。</summary>
public sealed record RecoveryPreset(SalvagePreset Value, string Label, bool IsSelected);

/// <summary>今のフォルダーまでの 1 段。Depth は、押したときに残す段の数。</summary>
public sealed record RecoveryCrumb(string Name, int Depth);

/// <summary>残っているファイル・フォルダーの 1 行。IsChecked が null は、中の一部だけを選んでいる。</summary>
public sealed partial class RecoveryFileRow(string path, NtfsEntry entry) : ObservableObject
{
    public string Path { get; } = path;
    public NtfsEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public bool IsFolder => Entry.IsDirectory;

    /// <summary>ほかの場所を指すもの。中身は元の場所で取り出せるので、選べない。</summary>
    public bool CanCheck => !Entry.IsLink;
    public string SizeText => IsFolder || Entry.IsLink ? "" : WorkRow.FormatSize(Entry.Size);
    public string ModifiedText => Entry.ModifiedUtc.Year < 1980 ? "" : Entry.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string Glyph => IsFolder ? "\uE8B7" : "\uE8A5";

    public string KindText => Entry.IsLink ? "リンク" : IsFolder ? "フォルダー" : FileClassifier.Classify(Name) switch
    {
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        FileCategory.Image => "画像",
        FileCategory.Archive => "書庫",
        FileCategory.Pdf => "PDF",
        _ => System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 and <= 5 } extension ? extension : "ファイル",
    };

    [ObservableProperty]
    public partial bool? IsChecked { get; set; }
}

/// <summary>画面の外へ頼むこと（右下の進み具合・状態欄・フォルダーを開くなど）。</summary>
public sealed record RecoveryHost(
    IDialogService Dialogs,
    Func<string, System.Windows.Input.ICommand?, StatusActivity> Begin,
    Action<StatusActivity> End,
    Action<string> Say,
    Action<string> OpenFolder,
    Func<string, Task> OpenInInbox)
{
    /// <summary>前に選んだ PhotoRec の場所と、その保存。</summary>
    public Func<string?> PhotoRec { get; init; } = () => null;
    public Action<string> SavePhotoRec { get; init; } = _ => { };

    /// <summary>ほかのプログラムを開く（テストでは差し替える）。</summary>
    public Func<System.Diagnostics.ProcessStartInfo, IDisposable?> Start { get; init; } = System.Diagnostics.Process.Start;
}

/// <summary>
/// データの救出の画面（docs/design/data-recovery.md・ADR 0023）。左でディスクか複製（.img）を選ぶと作業のカードが出て、
/// カードを押すと、残っているファイルか、見つけたもの（<see cref="RecoveryFoundViewModel"/>）の一覧に替わる。元のディスクには書かない：読むのは Helper、書くのはこの本体で、別の物理ディスクへだけ。
/// </summary>
public sealed partial class RecoveryViewModel(IRecoveryGateway gateway, RecoveryHost host) : ObservableObject
{
    private const string OpenImageKey = "open-image", DiskKey = "disk:", ImageKey = "image:", PartKey = "part:";

    /// <summary>読めるパーティション 1 つと、その中で選んだもの。</summary>
    internal sealed class Part(int number, string title, ISalvageDisk disk, int partition)
    {
        public int Number => number;
        public string Title => title;
        public SalvageTree Tree => Target.Tree!;
        public RecoveryTarget Target { get; } = new(number, title, disk, partition, new SalvageTree(disk, partition));
        public SalvageSelection Selection { get; set; } = SalvageSelection.None;
        public List<(string Name, NtfsReference Folder)> At { get; } = [(title, NtfsVolume.Root)];
        public string Path => string.Join('\\', At.Skip(1).Select(a => a.Name));
    }

    private IReadOnlyList<PhysicalDisk> _disks = [];
    private readonly List<string> _images = [];
    private IRecoverySession? _administrator, _plain;
    private CancellationTokenSource? _opening, _listing, _counting, _export;
    private string? _source;
    private PhysicalDisk? _disk;
    private OpenedSource? _opened;
    private readonly List<int> _openedIds = [];
    private IReadOnlyList<Part> _parts = [];
    private Part? _part;
    private SalvageCount? _count;
    private long? _free;
    private SalvageReport? _report;
    private readonly Dictionary<RecoveryStep, RecoveryFoundViewModel> _found = [];
    private IReadOnlyList<RecoveryTarget> _carveTargets = [];

    /// <summary>いちばん下の欄（選んだ数・結果）が、どの作業のものか。</summary>
    private RecoveryStep _counted;

    [ObservableProperty]
    public partial IReadOnlyList<SideTreeNode> Tree { get; private set; } = [];

    /// <summary>選んだディスクの名前（まだなら、すること）。</summary>
    [ObservableProperty]
    public partial string Title { get; private set; } = "左からディスクを選んでください";

    [ObservableProperty]
    public partial IReadOnlyList<string> Badges { get; private set; } = [];

    /// <summary>開けなかった理由・開いている途中など（なければ空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string Message { get; private set; } = "";

    public bool HasMessage => Message.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCloseDisk))]
    public partial bool IsOpening { get; private set; }

    /// <summary>左で選んだ、まだ開いていないディスク。矢印キーで行を動かしただけで Windows の確認が出ないように、「このディスクを開く」で初めて開く。</summary>
    private PhysicalDisk? _pending;

    /// <summary>開いているものの見出し（ほかのディスクを見たあと、戻ってきたときに出す）。</summary>
    private (string Title, IReadOnlyList<string> Badges, string Message) _shown;

    public bool IsPending => _pending is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCards), nameof(ShowFiles), nameof(ShowFound), nameof(ShowOutput), nameof(Found), nameof(StepTitle))]
    public partial RecoveryStep Step { get; private set; }

    public bool ShowCards => Step == RecoveryStep.Cards;

    /// <summary>「取り出す」の中（残っているファイルの一覧）。</summary>
    public bool ShowFiles => Step == RecoveryStep.Files;

    /// <summary>「ごみ箱」「消したファイル」「形で探す」の中。</summary>
    public bool ShowFound => Found is not null;

    public bool ShowOutput => !ShowCards;

    public RecoveryFoundViewModel? Found => _found.GetValueOrDefault(Step);

    public string StepTitle => TitleOf(Step);

    internal static string TitleOf(RecoveryStep step) => step switch
    {
        RecoveryStep.Files => "取り出す",
        RecoveryStep.Recycle => "ごみ箱",
        RecoveryStep.Deleted => "消したファイル",
        RecoveryStep.Carved => "形で探す",
        _ => "",
    };

    public bool IsOpened => _opened is not null && _pending is null;

    private bool CanSalvage => IsOpened && _parts.Count > 0 && !IsCloning;

    private bool CanCarve => IsOpened && _carveTargets.Count > 0 && !IsCloning;

    private string NoteOf(bool usable, string note) =>
        usable ? note : IsCloning ? "複製中は使えません" : IsOpened ? "読めるパーティションがありません" : "先にディスクを開いてください";

    private string SolidStateNote => _disk?.IsSolidState == true ? "（SSD のため、ほぼ戻りません）" : "";

    public IReadOnlyList<RecoveryCard> Cards =>
    [
        new("複製する", "\uE8C8", CloneNote, CanClone, RecoveryStep.Clone),
        new("取り出す", "\uE896", NoteOf(CanSalvage, "残っているファイルを別のディスクへ写す"), CanSalvage, RecoveryStep.Files),
        new("ごみ箱", "\uE74D", NoteOf(CanSalvage, "ごみ箱に残っているものを写す"), CanSalvage, RecoveryStep.Recycle),
        new("消したファイル", "\uE7A7", NoteOf(CanSalvage, "ごみ箱を空にしたものも探す" + SolidStateNote), CanSalvage, RecoveryStep.Deleted),
        new("形で探す", "\uE721", NoteOf(CanCarve, "名前が消えた画像・動画などを探す" + SolidStateNote), CanCarve, RecoveryStep.Carved),
        new("以前の版", "\uE823", "まだ使えません", false),
        new("外部ツール", "\uE8A7", ToolNote, CanUseTool, RecoveryStep.Tool),
    ];

    public IReadOnlyList<RecoveryPreset> Presets =>
        [.. new[] { (SalvagePreset.UserFolders, "ユーザーのフォルダー"), (SalvagePreset.MediaOnly, "メディアだけ"), (SalvagePreset.Everything, "全部") }
            .Select(p => new RecoveryPreset(p.Item1, p.Item2, _parts.Any(x => x.Selection.Preset == p.Item1)))];

    public IReadOnlyList<RecoveryCrumb> Crumbs => _part is null ? [] : [.. _part.At.Select((a, i) => new RecoveryCrumb(a.Name, i + 1))];

    [ObservableProperty]
    public partial IReadOnlyList<RecoveryFileRow> Rows { get; private set; } = [];

    /// <summary>一覧の代わりに出す文（読んでいる・空・読めない。なければ空）。</summary>
    [ObservableProperty]
    public partial string RowsMessage { get; private set; } = "";

    [ObservableProperty]
    public partial string SelectionText { get; private set; } = "";

    /// <summary>書き出し先（この取り出しのためのフォルダー）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DestinationText))]
    public partial string? Destination { get; private set; }

    public string DestinationText => Destination is null ? "書き出し先を選んでください"
        : _free is { } free ? $"{Destination}（空き {WorkRow.FormatSize(free)}）" : Destination;

    /// <summary>「書き出す」を押せない理由（押せるなら空）。</summary>
    public string ExportHint =>
        IsExporting ? "取り出しています"
        : IsCloning ? "複製している間は書き出せません"
        : IsSearching ? "調べている間は書き出せません（中止すると、見つかった分を書き出せます）"
        : !HasSelection ? "取り出すものを選んでください"
        : Destination is null ? "書き出し先を選んでください"
        : _count is not { } count ? "選んだものを数えています…"
        : count.Files == 0 ? "選んだ中に、取り出すファイルがありません"
        : _free is { } free && free < count.Bytes ? $"書き出し先の空きが {WorkRow.FormatSize(count.Bytes - free)} 足りません"
        : "";

    public bool CanExport => ExportHint.Length == 0;

    private bool HasSelection => Found is { } found ? found.HasChecks : _parts.Any(p => !p.Selection.IsEmpty);

    private bool IsSearching => _found.Values.Any(f => f.IsSearching);

    /// <summary>読めない所があるファイルも、読めた分だけ「名前.partial.拡張子」で置くか。</summary>
    [ObservableProperty]
    public partial bool KeepPartial { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCloseDisk))]
    public partial bool IsExporting { get; private set; }

    /// <summary>「ディスクを閉じる」を押せるか（読んでいる間は閉じない）。</summary>
    public bool CanCloseDisk => _opened is not null && !IsExporting && !IsOpening && !IsCloning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    public partial string ResultText { get; private set; } = "";

    public bool HasResult => ResultText.Length > 0;

    public bool HasProblems => _report is { } r && r.Failed.Count + r.Partial.Count > 0;

    /// <summary>パンくずが変わった（画面の 1 段目と 2 段目の行き来）。</summary>
    public event Action? PageChanged;

    partial void OnStepChanged(RecoveryStep value)
    {
        PageChanged?.Invoke();
        if (value == RecoveryStep.Cards || value == _counted)
            return; // カードへ行って戻っただけなら、数え直さない
        _counted = value;
        OnSelected();
    }

    /// <summary>今の数え直しが終わるまで（テスト・描画用）。</summary>
    internal Task Counting { get; private set; } = Task.CompletedTask;

    // ---- ディスクの一覧 ----

    /// <summary>つながっているディスクを読み直す（画面を開いたとき・「読み直す」）。</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (Tree.Count == 0)
            Tree = [new SideTreeNode(SideNodeKind.Group, "つながっているディスク", "disks", loadChildren: () => Task.FromResult<IReadOnlyList<SideTreeNode>>([])) { Glyph = "\uE8CE" }];
        _disks = await Task.Run(gateway.ListDisks);
        BuildTree();
    }

    private void BuildTree()
    {
        var disks = new SideTreeNode(SideNodeKind.Group, "つながっているディスク", "disks") { IsExpanded = true, Glyph = "\uE8CE" };
        foreach (var disk in _disks)
            disks.Children.Add(SourceNode(DiskKey + disk.Number, DiskName(disk), disk.IsSystem ? "選べません" : DiskDetail(disk), "\uEDA2", disk.IsSystem ? "Windows が入っているディスクは選べません" : string.Join(' ', disk.Mounts)));
        var images = new SideTreeNode(SideNodeKind.Group, "複製（.img）", "images") { IsExpanded = true, Glyph = "\uE8CE" };
        foreach (var image in _images)
            images.Children.Add(SourceNode(ImageKey + image, Path.GetFileName(image), null, "\uE8A5", image));
        images.Children.Add(new SideTreeNode(SideNodeKind.Group, ".img を開く…", OpenImageKey) { Glyph = "\uE710" });
        Tree = [disks, images];
    }

    private SideTreeNode SourceNode(string key, string name, string? detail, string glyph, string toolTip)
    {
        var isOpen = key.Equals(_source, StringComparison.OrdinalIgnoreCase) && _opened is not null;
        var node = new SideTreeNode(SideNodeKind.Group, name, key, toolTip: toolTip.Length > 0 ? toolTip : null) { SubHeader = detail, Glyph = glyph, IsSelected = _pending is { } p ? key == DiskKey + p.Number : isOpen && !ShowFiles, IsExpanded = isOpen };
        if (isOpen)
            foreach (var part in _parts)
                node.Children.Add(new SideTreeNode(SideNodeKind.Group, part.Title, PartKey + part.Number) { Glyph = "\uE8B7", IsSelected = _pending is null && ShowFiles && ReferenceEquals(part, _part) });
        return node;
    }

    private static string DiskName(PhysicalDisk disk) =>
        $"{(disk.Model.Length > 0 ? disk.Model : $"ディスク {disk.Number}")}{(disk.Mounts.Count > 0 ? $"（{string.Join(' ', disk.Mounts.Select(m => m.TrimEnd('\\')))}）" : "")}";

    private static string DiskDetail(PhysicalDisk disk) =>
        $"{disk.IsSolidState switch { true => "SSD ", false => "HDD ", null => "" }}{WorkRow.FormatSize(disk.Size)}{(disk.Bus.Length > 0 ? "・" + disk.Bus : "")}";

    /// <summary>左の一覧の行を押した。</summary>
    public void OpenNode(SideTreeNode node)
    {
        switch (node.Key)
        {
            case OpenImageKey:
                if (host.Dialogs.PickDiskImage("ディスクの複製（.img）を選ぶ") is { } picked)
                    _ = OpenImageAsync(picked);
                break;
            case { } key when key.StartsWith(DiskKey, StringComparison.Ordinal):
                if (_disks.FirstOrDefault(d => DiskKey + d.Number == key) is { } disk)
                    SelectDisk(disk);
                break;
            case { } key when key.StartsWith(ImageKey, StringComparison.Ordinal):
                _ = OpenImageAsync(key[ImageKey.Length..]);
                break;
            case { } key when key.StartsWith(PartKey, StringComparison.Ordinal):
                if (_parts.FirstOrDefault(p => PartKey + p.Number == key) is { } part)
                    _ = ShowPartAsync(part);
                break;
        }
    }

    // ---- 開く・閉じる ----

    internal Task OpenImageAsync(string path)
    {
        if (!_images.Contains(path, StringComparer.OrdinalIgnoreCase))
            _images.Add(path);
        return OpenAsync(ImageKey + path, Path.GetFileName(path), null);
    }

    /// <summary>ディスクを選ぶ（まだ開かない）。開いているディスクなら、そのカードに戻る。</summary>
    internal void SelectDisk(PhysicalDisk disk)
    {
        if (IsOpening)
            return;
        if (_opened is not null && _source == DiskKey + disk.Number)
        {
            ShowOpened();
            return;
        }
        if (disk.IsSystem)
        {
            host.Say(RecoverySafety.RefuseSource([disk.Number], [disk.Number])!);
            return;
        }
        Step = RecoveryStep.Cards;
        _pending = disk;
        (Title, Badges) = (DiskName(disk), BadgesOf(disk));
        Message = "開くと、Windows の確認（管理者の許可）が出ます。読むだけで、ディスクには書き込みません。";
        RaiseOpened();
    }

    private void ShowOpened()
    {
        _pending = null;
        Step = RecoveryStep.Cards;
        (Title, Badges, Message) = _shown;
        RaiseOpened();
    }

    /// <summary>「このディスクを開く」。</summary>
    [RelayCommand]
    internal Task OpenPendingAsync() => _pending is { } disk ? OpenAsync(DiskKey + disk.Number, DiskName(disk), disk) : Task.CompletedTask;

    private static IReadOnlyList<string> BadgesOf(PhysicalDisk disk) =>
        [.. new[] { disk.IsSolidState switch { true => "SSD", false => "HDD", null => "" }, WorkRow.FormatSize(disk.Size), disk.Bus, disk.IsSolidState == true ? "SSD のため、消したファイルはほぼ戻りません" : "" }.Where(b => b.Length > 0)];

    private async Task OpenAsync(string source, string title, PhysicalDisk? disk)
    {
        if (IsExporting || IsCloning)
        {
            host.Say($"{(IsCloning ? "複製している" : "取り出している")}間は、ほかのディスクを開けません");
            return;
        }
        if (_opened is not null && source.Equals(_source, StringComparison.OrdinalIgnoreCase))
        {
            ShowOpened();
            return;
        }
        _pending = null;
        _opening?.Cancel();
        var opening = _opening = new CancellationTokenSource();
        await CloseSourceAsync();
        if (opening.IsCancellationRequested)
            return;
        (_source, _disk, Title, IsOpening) = (source, disk, title, true);
        Badges = disk is null ? ["複製"] : BadgesOf(disk);
        Message = disk is null ? "開いています…" : "開いています…（Windows の確認が出たら「はい」を押してください。読むだけで、書き込みません）";
        try
        {
            var session = await SessionAsync(disk is not null, opening.Token);
            var opened = await session.OpenAsync(source, opening.Token);
            _openedIds.Add(opened.Id);
            var parts = await ReadPartsAsync(session, opened, disk, opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            (_opened, _parts, _carveTargets) = (opened, parts, CarveTargets(session, opened, parts));
            // Windows の管理用の領域は、読めなくて当たり前なので知らせない（読めなかったように見えてしまう）
            var unread = opened.Partitions.Where(p => p.Problem is not null && !p.IsManagement && parts.All(x => x.Number != p.Number)).ToList();
            Message = string.Join("\n", unread.Select(p => $"{PartTitle(p)}: {p.Problem}"));
            if (opened.Partitions.Count == 0)
                Message = "パーティションが見つかりません。ディスクの先頭が壊れているか、初期化されています";
            else if (parts.Count == 0 && unread.Count == 0)
                Message = "Windows の管理用の領域だけがあり、ファイルの入った領域が見つかりません。ディスクが初期化されているか、その領域が削除されています";
            _shown = (Title, Badges, Message);
        }
        catch (OperationCanceledException)
        {
            return; // ほかのディスクを選んだ
        }
        catch (Exception ex) when (ex is RecoveryHelperException or SalvageReadException or SalvageSourceLostException)
        {
            if (!ReferenceEquals(opening, _opening))
                return;
            Message = ex.Message;
            _source = null;
            _pending = disk; // 「このディスクを開く」を残して、もう一度試せるようにする
        }
        finally
        {
            if (ReferenceEquals(opening, _opening))
            {
                IsOpening = false;
                BuildTree();
                RaiseOpened();
            }
        }
    }

    private async Task<IRecoverySession> SessionAsync(bool asAdministrator, CancellationToken ct)
    {
        var current = asAdministrator ? _administrator : _plain;
        if (current is { IsOpen: true })
            return current;
        if (current is not null)
            await current.DisposeAsync();
        current = await gateway.StartAsync(asAdministrator, ct);
        if (asAdministrator)
            _administrator = current;
        else
            _plain = current;
        return current;
    }

    private async Task<IReadOnlyList<Part>> ReadPartsAsync(IRecoverySession session, OpenedSource opened, PhysicalDisk? disk, CancellationToken ct)
    {
        var parts = opened.Partitions.Where(p => p.Problem is null).Select(p => new Part(p.Number, PartTitle(p), session.DiskOf(opened.Id), p.Number)).ToList();
        // BitLocker は、Windows でロックを解除してあれば、ドライブの側から読める。どの文字がどのパーティションかは、大きさで決める
        var locked = opened.Partitions.Where(p => p.Problem is not null && p.FileSystem == FileSystemKind.BitLocker).ToList();
        foreach (var mount in locked.Count == 0 ? [] : disk?.Mounts ?? [])
        {
            OpenedSource volume;
            try
            {
                volume = await session.OpenAsync("volume:" + mount[0], ct);
            }
            catch (RecoveryHelperException) when (session.IsOpen)
            {
                continue;
            }
            if (volume.Partitions is [{ Problem: null } inside] && locked.FirstOrDefault(p => Math.Abs(p.Length - volume.Length) < 1 << 20) is { } match && parts.All(p => p.Number != match.Number))
            {
                _openedIds.Add(volume.Id);
                parts.Add(new(match.Number, PartTitle(match with { Label = inside.Label }), session.DiskOf(volume.Id), inside.Number));
            }
            else
            {
                await session.CloseAsync(volume.Id);
            }
        }
        return [.. parts.OrderBy(p => p.Number)];
    }

    /// <summary>形で探すところ。一覧の読めないパーティションも探せる。パーティションが 1 つもなければ、ディスク全体。暗号化（BitLocker）のままの所は、形が分からない。</summary>
    private static IReadOnlyList<RecoveryTarget> CarveTargets(IRecoverySession session, OpenedSource opened, IReadOnlyList<Part> parts)
    {
        var disk = session.DiskOf(opened.Id);
        List<RecoveryTarget> targets = [.. parts.Select(p => p.Target), .. opened.Partitions
            .Where(p => p.Problem is not null && !p.IsManagement && p.FileSystem != FileSystemKind.BitLocker && parts.All(x => x.Number != p.Number))
            .Select(p => new RecoveryTarget(p.Number, PartTitle(p), disk, p.Number, null))];
        if (targets.Count == 0 && opened.Partitions.All(p => p.FileSystem != FileSystemKind.BitLocker))
            targets.Add(new(0, $"ディスク全体（{WorkRow.FormatSize(opened.Length)}）", disk, 0, null));
        return targets;
    }

    private static string PartTitle(OpenedPartition p) =>
        $"{(p.Label.Length > 0 ? p.Label : p.Name.Length > 0 ? p.Name : $"パーティション {p.Number}")}（{WorkRow.FormatSize(p.Length)}）";

    /// <summary>ディスクを閉じる（取り外せるようにする）。管理者の Helper も終わらせる。</summary>
    [RelayCommand]
    private async Task CloseDiskAsync()
    {
        if (!CanCloseDisk)
            return;
        var name = _shown.Title; // ほかのディスクを見ていても、閉じるのは開いているほう
        _pending = null;
        _opening?.Cancel();
        await CloseSourceAsync();
        await EndSessionsAsync();
        Title = "左からディスクを選んでください";
        BuildTree();
        RaiseOpened();
        host.Say($"「{name}」を閉じました。取り外せます");
    }

    private async Task CloseSourceAsync()
    {
        _listing?.Cancel();
        _counting?.Cancel();
        StopSearching();
        ForgetClone();
        ToolFolder = null;
        var session = _disk is null ? _plain : _administrator;
        var ids = _openedIds.ToList();
        _openedIds.Clear();
        (_opened, _source, _disk, _part, _parts, _carveTargets, _count, _free, _report) = (null, null, null, null, [], [], null, null, null);
        Step = RecoveryStep.Cards;
        _counted = RecoveryStep.Cards;
        _found.Clear();
        (Badges, Rows, Message, RowsMessage, SelectionText, ResultText, Destination) = ([], [], "", "", "", "", null);
        RaiseOpened();
        if (session is not null)
            foreach (var id in ids)
                await session.CloseAsync(id);
    }

    /// <summary>アプリを終えるとき・ディスクを閉じたとき。</summary>
    public async Task EndSessionsAsync()
    {
        _export?.Cancel();
        StopSearching();
        _cloning?.Cancel();
        await Cloning; // 地図を書き終えてから Helper を閉じる
        var (administrator, plain) = (_administrator, _plain);
        (_administrator, _plain) = (null, null);
        if (administrator is not null)
            await administrator.DisposeAsync();
        if (plain is not null)
            await plain.DisposeAsync();
    }

    private void StopSearching()
    {
        foreach (var found in _found.Values)
            found.Stop();
    }

    private void RaiseOpened()
    {
        OnPropertyChanged(nameof(IsOpened));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(Cards));
        OnPropertyChanged(nameof(CanCloseDisk));
        OnPropertyChanged(nameof(HasProblems));
        RaiseSelection();
    }

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(Presets));
        OnPropertyChanged(nameof(Crumbs));
        OnPropertyChanged(nameof(DestinationText));
        OnPropertyChanged(nameof(ExportHint));
        OnPropertyChanged(nameof(CanExport));
    }

    // ---- 取り出すものを選ぶ ----

    /// <summary>作業のカードを押した。「取り出す」は、はじめに「ユーザーのフォルダー」を選んでおく（なければ「メディアだけ」）。</summary>
    [RelayCommand]
    internal async Task OpenCardAsync(RecoveryCard? card)
    {
        if (card is { IsUsable: true, Step: RecoveryStep.Clone })
        {
            await StartCloneAsync();
            return;
        }
        if (card is { IsUsable: true, Step: RecoveryStep.Tool })
        {
            await OpenToolAsync();
            return;
        }
        if (card is not { IsUsable: true } || !(card.Step == RecoveryStep.Carved ? CanCarve : CanSalvage))
            return;
        if (card.Step != RecoveryStep.Files)
        {
            await OpenFoundAsync(card.Step);
            return;
        }
        var parts = _parts;
        await ShowPartAsync(_part ?? parts.MaxBy(SizeOf)!);
        if (!ReferenceEquals(parts, _parts) || parts.Any(p => p.Selection.Preset is not null || !p.Selection.IsEmpty))
            return;
        await ChoosePresetAsync(SalvagePreset.UserFolders);
        if (ReferenceEquals(parts, _parts) && parts.All(p => p.Selection.IsEmpty))
            await ChoosePresetAsync(SalvagePreset.MediaOnly);
    }

    private Task OpenFoundAsync(RecoveryStep step)
    {
        if (!_found.TryGetValue(step, out var found))
        {
            _found[step] = found = new(step, _shown.Title, _disk?.IsSolidState == true, step == RecoveryStep.Carved ? _carveTargets : [.. _parts.Select(p => p.Target)], host,
                () => IsExporting ? "取り出している間は調べられません" : IsCloning ? "複製している間は調べられません" : IsSearching ? "ほかの調べものが終わってから始めてください" : "");
            found.SelectionChanged += () =>
            {
                if (_counted == step)
                    OnSelected();
            };
            found.SearchingChanged += RaiseSelection;
        }
        Step = step;
        BuildTree();
        return found.OpenAsync();
    }

    private long SizeOf(Part part) => _opened?.Partitions.FirstOrDefault(p => p.Number == part.Number)?.Length ?? 0;

    /// <summary>カードへ戻る（選んだもの・見つけたものは残り、調べている途中のものは続く）。</summary>
    [RelayCommand]
    public void BackToCards()
    {
        Step = RecoveryStep.Cards;
        BuildTree();
    }

    private Task ShowPartAsync(Part part)
    {
        if (_pending is not null)
            ShowOpened();
        _part = part;
        Step = RecoveryStep.Files;
        BuildTree();
        return ListAsync();
    }

    [RelayCommand]
    private Task ChoosePreset(RecoveryPreset? preset) => preset is null ? Task.CompletedTask : ChoosePresetAsync(preset.Value);

    internal async Task ChoosePresetAsync(SalvagePreset preset)
    {
        var parts = _parts;
        foreach (var part in parts)
        {
            IReadOnlyList<(string, IReadOnlyList<string>)> users = [];
            if (preset == SalvagePreset.UserFolders)
            {
                try
                {
                    users = await Task.Run(() => part.Tree.UsersAsync(CancellationToken.None));
                }
                catch (Exception ex) when (ex is SalvageReadException or SalvageSourceLostException)
                {
                    host.Say($"{part.Title}: {ex.Message}");
                }
            }
            part.Selection = SalvageSelection.From(preset, users);
        }
        if (ReferenceEquals(parts, _parts))
            OnSelected();
    }

    /// <summary>行のチェックを押した。全部を選んでいれば外し、一部か外れていれば全部を選ぶ。</summary>
    [RelayCommand]
    internal void Toggle(RecoveryFileRow? row)
    {
        if (row is not { CanCheck: true } || _part is null)
            return;
        _part.Selection = _part.Selection.With(row.Path, row.IsChecked != true);
        OnSelected();
    }

    private void OnSelected()
    {
        ResultText = "";
        ShowChecks();
        Counting = CountAsync();
        RaiseSelection();
    }

    private void ShowChecks()
    {
        if (_part is null)
            return;
        foreach (var row in Rows)
            row.IsChecked = row.CanCheck ? _part.Selection.StateOf(row.Path, row.IsFolder) : false;
    }

    /// <summary>選んだ数と大きさを裏で数える（選び直したら、前のはやめる）。</summary>
    private async Task CountAsync()
    {
        _counting?.Cancel();
        var counting = _counting = new CancellationTokenSource();
        _count = null;
        var chosen = ChosenParts();
        if (chosen.Count == 0)
        {
            SelectionText = "まだ選んでいません";
            return;
        }
        SelectionText = "数えています…";
        long files = 0, bytes = 0;
        var unread = 0;
        try
        {
            foreach (var part in chosen)
            {
                var (filesBefore, bytesBefore) = (files, bytes);
                var progress = new ThrottledProgress<SalvageCount>(c =>
                {
                    if (!counting.IsCancellationRequested && _count is null)
                        SelectionText = $"数えています… {filesBefore + c.Files:N0} 件・{WorkRow.FormatSize(bytesBefore + c.Bytes)}";
                });
                var count = await Task.Run(() => part.Files.CountAsync(progress, counting.Token), counting.Token);
                files += count.Files;
                bytes += count.Bytes;
                unread += count.Unread;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is SalvageReadException or SalvageSourceLostException)
        {
            if (!counting.IsCancellationRequested)
                SelectionText = ex.Message;
            return;
        }
        if (counting.IsCancellationRequested)
            return;
        _count = new(files, bytes, unread);
        SelectionText = $"{files:N0} 件・{WorkRow.FormatSize(bytes)}{(unread > 0 ? $"（読めなかったフォルダー {unread:N0}）" : "")}";
        RaiseSelection();
    }

    // ---- 今のフォルダー ----

    /// <summary>行を開く（フォルダーだけ。ファイルはチェックを切り替える）。</summary>
    [RelayCommand]
    internal Task OpenRowAsync(RecoveryFileRow? row)
    {
        if (row is null || _part is null || row.Entry.IsLink)
            return Task.CompletedTask;
        if (!row.IsFolder)
        {
            Toggle(row);
            return Task.CompletedTask;
        }
        _part.At.Add((row.Name, row.Entry.Reference));
        return ListAsync();
    }

    [RelayCommand]
    private Task GoToCrumb(RecoveryCrumb? crumb)
    {
        if (crumb is null || _part is null || crumb.Depth >= _part.At.Count)
            return Task.CompletedTask;
        _part.At.RemoveRange(crumb.Depth, _part.At.Count - crumb.Depth);
        return ListAsync();
    }

    /// <summary>1 つ上へ（いちばん上なら、カードへ戻る）。</summary>
    public void GoUp()
    {
        if (ShowFiles && _part is { At.Count: > 1 } part)
        {
            part.At.RemoveAt(part.At.Count - 1);
            _ = ListAsync();
        }
        else
        {
            BackToCards();
        }
    }

    private async Task ListAsync()
    {
        if (_part is not { } part)
            return;
        _listing?.Cancel();
        var listing = _listing = new CancellationTokenSource();
        var folder = part.Path;
        (Rows, RowsMessage) = ([], "読んでいます…");
        OnPropertyChanged(nameof(Crumbs));
        try
        {
            var found = await Task.Run(() => part.Tree.ListAsync(part.At[^1].Folder, listing.Token), listing.Token);
            if (listing.IsCancellationRequested)
                return;
            Rows = [.. found.Entries.OrderBy(e => !e.IsDirectory).Select(e => new RecoveryFileRow(folder.Length == 0 ? e.Name : folder + "\\" + e.Name, e))];
            RowsMessage = Rows.Count == 0 ? "このフォルダーは空です" : found.Damaged > 0 ? "一覧の一部が壊れていて、足りないものがあるかもしれません" : "";
            ShowChecks();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SalvageReadException or SalvageSourceLostException)
        {
            if (!listing.IsCancellationRequested)
                RowsMessage = ex.Message;
        }
    }

    // ---- 書き出す ----

    [RelayCommand]
    private async Task ChooseDestination()
    {
        if (!IsExporting && _opened is not null && host.Dialogs.PickFolder("書き出し先のフォルダーを選ぶ（救出するディスクとは別のディスク）") is { } folder)
            await SetDestinationAsync(folder);
    }

    internal async Task SetDestinationAsync(string folder)
    {
        var (disk, name) = (_disk, _disk?.Model is { Length: > 0 } model ? model : Path.GetFileNameWithoutExtension(Title));
        var (refused, destination, free) = await Task.Run(() => (
            disk is null ? null : RecoverySafety.RefuseDestination([disk.Number], gateway.DisksOf(folder)),
            DestinationIn(folder, name, DateTime.Now),
            gateway.FreeSpace(folder)));
        if (refused is not null)
        {
            host.Say(refused);
            return;
        }
        (_free, Destination, ResultText) = (free, destination, "");
        RaiseSelection();
    }

    /// <summary>
    /// 「選んだフォルダー\救出\ディスクの名前_日付」。前に同じディスクから取り出したフォルダーがあれば、日付が違ってもそれを使う（続きから進められるように）。
    /// </summary>
    internal static string DestinationIn(string folder, string name, DateTime now)
    {
        if (File.Exists(Path.Combine(folder, SalvageCopier.RecordName)))
            return folder; // 前の書き出し先そのものを選んだ
        var parent = Path.Combine(folder, "救出");
        var head = SalvageNames.Safe(name) + "_";
        try
        {
            if (Directory.Exists(parent) && Directory.EnumerateDirectories(parent, head + "????????").Where(d => Path.GetFileName(d)[head.Length..].All(char.IsAsciiDigit)).Max(StringComparer.Ordinal) is { } before)
                return before;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読めなければ新しく作る（書けるかは、始めるときに分かる）
        }
        return Path.Combine(parent, head + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
    }

    /// <summary>選んだものと、書き出し先の中の段。調べるところが 2 つ以上あるディスクは、パーティションごとのフォルダーに分ける（同じ名前が混ざらないように）。</summary>
    private IReadOnlyList<SalvagePart> ChosenParts()
    {
        var (chosen, split) = Found is { } found
            ? (found.Chosen(), found.TargetCount > 1)
            : ([.. _parts.Where(p => !p.Selection.IsEmpty).Select(p => (p.Number, p.Title, p.Tree.Choose(p.Selection)))], _parts.Count > 1);
        var names = chosen.Select(c => split ? c.Title[..c.Title.LastIndexOf('（')].Replace('\\', '_') : "").ToList();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Count)
            names = [.. chosen.Select((c, i) => $"{c.Number}_{names[i]}")];
        var head = Found is null ? "" : StepTitle + "\\"; // 残っているファイルと混ざらないように
        return [.. chosen.Select((c, i) => new SalvagePart(c.Files, (head + names[i]).TrimEnd('\\')))];
    }

    [RelayCommand]
    internal async Task ExportAsync()
    {
        if (!CanExport || Destination is not { } destination || _count is not { } count || _source is not { } source)
            return;
        var session = _disk is null ? _plain : _administrator;
        var parts = ChosenParts();
        var title = _shown.Title;
        using var stop = _export = new CancellationTokenSource();
        IsExporting = true;
        ResultText = "";
        RaiseSelection();
        var activity = host.Begin($"「{title}」から取り出しています", new RelayCommand(stop.Cancel));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var progress = new ThrottledProgress<SalvageProgress>(p =>
        {
            var left = clock.Elapsed.TotalSeconds >= 10 && p.Bytes > 0 && p.Bytes < count.Bytes
                ? $"・残り {ShellViewModel.FormatRemaining(clock.Elapsed * ((double)(count.Bytes - p.Bytes) / p.Bytes))}" : "";
            activity.Text = $"「{title}」から取り出しています（{p.Files:N0} / {count.Files:N0} 件{left}）";
            activity.Detail = $"{(p.IsChecking ? "読み直して確認中: " : "")}{Path.GetFileName(p.Current)}{(p.Problems > 0 ? $"（読めなかったもの {p.Problems:N0}）" : "")}";
            activity.Show(count.Bytes == 0 ? null : p.Bytes * 100.0 / count.Bytes, p.File, count.Files > 1);
        });
        try
        {
            // 選んだあとにディスクをつなぎ替えて番号が変わっていないか、読む側でも確かめる
            if (session is null || await session.RefuseDestinationAsync(source, Path.GetPathRoot(destination)!, stop.Token) is { } refused && Refuse(refused))
                return;
            var copier = new SalvageCopier();
            var report = await Task.Run(() => copier.CopyAsync(parts, destination, KeepPartial, progress, stop.Token));
            _report = report;
            ResultText = Describe(report) + (_disk is not null && report.Partial.Count > 0 ? "。傷んだディスクは、読むほど悪くなることがあります。先に「複製する」で写してから取り出すのが安全です" : "");
            host.Say($"「{title}」: {ResultText}");
        }
        catch (Exception ex) when (ex is RecoveryHelperException or OperationCanceledException)
        {
            host.Say(ex is OperationCanceledException ? "取り出しを中止しました" : ex.Message);
        }
        finally
        {
            host.End(activity);
            _export = null;
            IsExporting = false;
            _free = await Task.Run(() => gateway.FreeSpace(destination));
            OnPropertyChanged(nameof(HasProblems));
            RaiseSelection();
        }

        bool Refuse(string why)
        {
            host.Say(why);
            Destination = null;
            return true;
        }
    }

    internal static string Describe(SalvageReport report)
    {
        var text = report.Cancelled ? "中止しました。" : report.Stopped is { } why ? $"途中で止まりました（{why}）。" : "";
        text += $"{report.Copied:N0} 件・{WorkRow.FormatSize(report.CopiedBytes)} を取り出しました";
        if (report.Skipped > 0)
            text += $"・前に取り出してあった {report.Skipped:N0} 件は飛ばしました";
        if (report.Partial.Count > 0)
            text += $"・読めた分だけ {report.Partial.Count:N0} 件";
        if (report.Failed.Count > 0)
            text += $"・取り出せなかった {report.Failed.Count:N0} 件";
        return text;
    }

    [RelayCommand]
    private void ShowProblems()
    {
        if (_report is not { } report)
            return;
        const int Most = 500;
        var lines = report.Failed.Select(f => $"{f.Path} … {f.Reason}").Concat(report.Partial.Select(p => $"{p.Path} … 読めた分だけ取り出しました: {p.Reason}")).ToList();
        host.Dialogs.ShowInfo("取り出せなかったもの", $"全部の一覧は、書き出し先の「{SalvageCopier.RecordName}」にもあります。",
            lines.Count > Most ? [.. lines.Take(Most), $"ほか {lines.Count - Most:N0} 件"] : lines);
    }

    [RelayCommand]
    private void OpenDestination()
    {
        if (Destination is { } folder)
            host.OpenFolder(folder);
    }

    [RelayCommand]
    private Task OpenInInbox() => Destination is { } folder ? host.OpenInInbox(folder) : Task.CompletedTask;
}
