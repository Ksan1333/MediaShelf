using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// ---- エクスプローラーから落として入れる（2026-11-22 ユーザー希望「エクスプローラーからファイルをドラッグアンドドロップして入れることができるようにしてほしい(MediaShelfに)」）----
// 入れる先（同日ユーザー決定「開いている場所」）:
// - フォルダー画面: 落とした先のフォルダー（一覧のフォルダーのカード・行、左のツリーの行）。ほかの場所に落としたら開いているフォルダー
// - 新着の整理: 新着の整理のフォルダー（@tmp など）。メディアのカードに落とした・カードに入っているなら、そのメディアの @tmp。
//   左の入れる先のツリーのフォルダーに落としたら、そのフォルダー（新着の整理の作品をツリーへドラッグして移すのと同じ）
// - ほかの画面（メディア別など）: 新着の整理のフォルダー。メディアを見ている（メディアのカードに入っている・落とした）なら、そのメディアの @tmp（なければ作る）
// - 新着の整理のフォルダーが 2 つ以上あって決まらなければ、落としたあとで選ぶ（前に選んだものを選んでおく）
// 移すか写すか（同日ユーザー決定「エクスプローラーと同じ」）: 同じドライブなら移し、別のドライブなら写す。Shift を押していれば移し、Ctrl を押していれば写す。
// 上書きはしない（入れる先に同じ名前のものがあれば入れない）。移す・写すは整理と同じ部品（MoveExecutor）で、別のドライブへは一時の名前で写して照合してから
// 確定する（移すときは、そのあと元を消す）。ライブラリの作品のファイルを落として移すときは、作品として移す（タグ・お気に入り・続きの位置を保つ）。
// 入れたら、登録したフォルダーの中なら入れた先（移したときは元の場所も）を走査して一覧に出す。移したものは Ctrl+Z で元の場所へ戻せる（写したものは戻さない）。
// ドラッグ中はディスクを読まない（新着の整理のフォルダーは、ドラッグが窓に入ったときに裏で調べる）。
public sealed partial class ShellViewModel
{
    /// <summary>ドラッグ中に下に出す札（落としたら何をするか）。ドラッグしていなければ null。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExternalDragging))]
    public partial ExternalDropPlan? ExternalDrop { get; private set; }

    public bool IsExternalDragging => ExternalDrop is not null;

    /// <summary>新着の整理のフォルダー（裏で調べたもの）と、調べた時刻。ドラッグが窓に入ったときに調べ、しばらくは使い回す。</summary>
    private (Task<IReadOnlyList<InboxDrop>> Read, long At)? _inboxDrops;

    /// <summary>新着の整理のフォルダーを調べ直すまでの時間（ミリ秒）。</summary>
    private const long InboxDropsLifetime = 30_000;

    /// <summary>前に選んだ新着の整理のフォルダー（次に選ぶときに選んでおく）。</summary>
    private string? _lastInboxDrop;

    /// <summary>落としたものを入れる順番（1 回ずつ入れる。あとから落としたものは、前のものが終わるまで待つ）。</summary>
    private readonly SemaphoreSlim _dropGate = new(1, 1);

    /// <summary>
    /// 新着の整理のフォルダー（入れる先の候補。Path はフルパス）。MediaId はそのフォルダーのメディア（メディアの対象フォルダーの外なら null）。
    /// Exists が false ならまだない（そのメディアに落としたときに作る）。
    /// </summary>
    private sealed record InboxDrop(string Path, string? MediaId, bool Exists);

    /// <summary>
    /// 落とす先。Folder が決まっていれば Name（「「名前」」・「新着の整理（メディア）」）へ入れる。決まらなければ Choices（2 つ以上）から落としたあとで選ぶ。
    /// Target は落とす先として目立たせるもの。Problem があれば落とせない（その理由）。Creates なら入れるときに Folder を作る。
    /// </summary>
    private sealed record DropDestination(string? Folder, string Name, IReadOnlyList<InboxDrop> Choices, object? Target, string? Problem = null, bool Creates = false);

    /// <summary>1 つの項目を入れた結果。To は入れた先（入れられなければ null）。Work は作品として移したもの（Ctrl+Z で作品として戻す）。Note は入れられたが気をつけること。</summary>
    private sealed record DroppedItem(string From, string? To, string? Error, WorkSummary? Work = null, string? Note = null);

    /// <summary>
    /// ドラッグが窓の上を動いた（View から呼ぶ）: 落としたら何をするかを決めて、下の札に出す。paths は落とすもの（フルパス）、
    /// pointed はポインターの下のもの（FolderItem・GroupCard・SideTreeNode・MoveDestination。なければ null）。
    /// ディスクは読まない（新着の整理のフォルダーは裏で調べ、調べ終わるまでは「確かめています」）。
    /// </summary>
    public ExternalDropPlan UpdateExternalDrag(IReadOnlyList<string> paths, object? pointed, DropKeys keys)
    {
        var read = IsFolderMode ? null : InboxDropsRead(); // フォルダー画面では新着の整理のフォルダーを使わない（調べない）
        var plan = PlanDrop(paths, ResolveDrop(pointed, read is { IsCompletedSuccessfully: true } ? read.Result : null), keys);
        ExternalDrop = plan;
        return plan;
    }

    /// <summary>ドラッグが窓から出た・やめた: 札を消す。</summary>
    public void EndExternalDrag() => ExternalDrop = null;

    /// <summary>テスト・画面の書き出し用: 新着の整理のフォルダーを調べ終わるまで待つ。</summary>
    public Task PrepareExternalDragAsync() => InboxDropsRead();

    /// <summary>
    /// 落とした（View の Drop から呼ぶ）。エクスプローラーのドラッグを先に終わらせてから、入れる先を決め（決まらなければ選んでもらい）、裏で入れる。
    /// 入れたら一覧を新しくし、登録したフォルダーの中なら入れた先を走査する。
    /// </summary>
    public async Task DropExternalAsync(IReadOnlyList<string> paths, object? pointed, DropKeys keys)
    {
        EndExternalDrag();
        await Task.Yield(); // ドラッグ元（エクスプローラー）を待たせない。選ぶ画面は、ドラッグが終わってから出す
        var destination = ResolveDrop(pointed, IsFolderMode ? null : await InboxDropsRead());
        _inboxDrops = null; // 次のドラッグでは調べ直す（入れた先に @tmp を作るかもしれない）
        if (destination.Problem is { } problem)
        {
            StatusText = problem;
            return;
        }
        var (folder, name, creates) = (destination.Folder, destination.Name, destination.Creates);
        if (folder is null)
        {
            if (ChooseInboxDrop(destination.Choices, paths.Count) is not { } chosen)
                return; // 選ぶのをやめた
            (folder, name, creates) = (chosen.Path, InboxDropName(chosen.MediaId), !chosen.Exists);
        }
        if (DropProblem(paths, folder) is { } bad)
        {
            StatusText = bad;
            return;
        }
        var action = DropActionFor(paths, folder, keys);
        if (action != DropAction.None)
            await ImportDroppedAsync(paths, folder, name, action == DropAction.Move, creates);
    }

    // ---- 入れる先を決める ----

    /// <summary>新着の整理のフォルダーの調べ（しばらくは前に調べたものを使う）。</summary>
    private Task<IReadOnlyList<InboxDrop>> InboxDropsRead()
    {
        var now = Environment.TickCount64;
        if (_inboxDrops is { } cached && now - cached.At < InboxDropsLifetime)
            return cached.Read;
        var read = ReadInboxDropsAsync();
        _inboxDrops = (read, now);
        return read;
    }

    /// <summary>新着の整理のフォルダーを裏で調べる（ディスクを見るので画面のスレッドでは調べない。新着の整理の再走査と同じ決め方）。</summary>
    private Task<IReadOnlyList<InboxDrop>> ReadInboxDropsAsync()
    {
        var roots = _roots.Where(r => r is { State: RootState.Online, CurrentPath.Length: > 0 }).ToList();
        var medias = InboxMediaNavs.Select(n => n.Media!).ToList();
        var known = _allWorks.Where(w => w.Policy.Handling == FolderHandling.Inbox && w.Policy.HandlingFrom is not null)
            .GroupBy(w => w.RootId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(w => w.Policy.HandlingFrom!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.Ordinal);
        return Task.Run(() =>
        {
            var drops = new List<InboxDrop>();
            foreach (var root in roots)
            {
                var rootId = root.Root.Id;
                var rootPath = root.CurrentPath!;
                try
                {
                    foreach (var relative in _library.InboxFolders(root, known.GetValueOrDefault(rootId) ?? []))
                        drops.Add(new InboxDrop(Path.Combine(rootPath, relative), MediaOfInboxFolder(medias, rootId, relative), Exists: true));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    // 調べられなかったルートの新着の整理のフォルダーは候補にしない
                }
                // メディアの対象フォルダーで、まだ @tmp のないもの（そのメディアだけのものなら、そのメディアに落としたときに作る）
                foreach (var folder in medias.SelectMany(m => m.Folders).Where(f => f.RootId == rootId))
                {
                    var relative = Path.Combine(folder.RelativePath.Replace('/', '\\').Trim('\\'), FolderPolicyResolver.TempFolderName);
                    var path = Path.Combine(rootPath, relative);
                    if (!drops.Any(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)))
                        drops.Add(new InboxDrop(path, MediaOfInboxFolder(medias, rootId, relative), Exists: false));
                }
            }
            return (IReadOnlyList<InboxDrop>)drops;
        });
    }

    /// <summary>
    /// 新着の整理のフォルダーを含むメディア（対象フォルダーがいちばん深いもの）。どのメディアの対象フォルダーにも入っていない・いちばん深いものが
    /// 2 つ以上のメディアにある（登録したフォルダー全体を対象にした基本のメディアどうしなど）なら、どのメディアのものでもない（null）。
    /// </summary>
    private static string? MediaOfInboxFolder(IReadOnlyList<MediaDefinition> medias, string rootId, string relative)
    {
        var path = relative.Replace('/', '\\').Trim('\\');
        string? best = null;
        var bestLength = -1;
        var shared = false;
        foreach (var media in medias)
        {
            foreach (var folder in media.Folders.Where(f => f.RootId == rootId))
            {
                var top = folder.RelativePath.Replace('/', '\\').Trim('\\');
                var inside = top.Length == 0 || string.Equals(path, top, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(top + "\\", StringComparison.OrdinalIgnoreCase);
                if (!inside || top.Length < bestLength)
                    continue;
                if (top.Length > bestLength)
                    (best, bestLength, shared) = (media.Id, top.Length, false);
                else if (media.Id != best)
                    shared = true;
            }
        }
        return shared ? null : best;
    }

    /// <summary>落とす先を決める（ディスクは読まない）。inbox は新着の整理のフォルダー（まだ調べ終わっていなければ null）。</summary>
    private DropDestination ResolveDrop(object? pointed, IReadOnlyList<InboxDrop>? inbox)
    {
        if (IsFolderMode)
        {
            // フォルダー画面: 落とした先のフォルダー（カード・行・左のツリー）。ほかの場所なら開いているフォルダー
            string? folder;
            object? target = null;
            switch (pointed)
            {
                case FolderItem { Location: { IsDisk: true, Path.Length: > 0 } location } item:
                    (folder, target) = (location.Path, item);
                    break;
                case SideTreeNode { FolderPath: { } path } node when Path.IsPathFullyQualified(path):
                    (folder, target) = (path, node);
                    break;
                default:
                    folder = _location is { IsDisk: true, Path.Length: > 0 } ? _location.Path : null;
                    break;
            }
            return folder is null
                ? new DropDestination(null, "", [], null, "フォルダーを開いてから落としてください（ドライブの一覧には入れられません）")
                : new DropDestination(folder, $"「{DiskName(folder)}」", [], target);
        }
        if (IsInboxPage && pointed is MoveDestination { Kind: DestinationKind.Folder } destination
            && _roots.FirstOrDefault(r => r.Root.Id == destination.RootId) is { State: RootState.Online, CurrentPath: { Length: > 0 } rootPath })
        {
            // 新着の整理の左の入れる先のツリー: そのフォルダー
            var folder = destination.RelativePath.Length == 0 ? rootPath : Path.Combine(rootPath, destination.RelativePath);
            return new DropDestination(folder, $"「{DiskName(folder)}」", [], destination);
        }
        // 新着の整理のフォルダー。メディアのカードに落とした・カードに入っている・メディアの画面なら、そのメディアの @tmp
        var card = pointed is GroupCard { MediaId: not null } mediaCard ? mediaCard : null;
        var mediaId = card?.MediaId ?? _openMedia ?? CurrentMedia?.Id;
        var name = InboxDropName(mediaId);
        if (inbox is null)
            return new DropDestination(null, name, [], card); // まだ調べている
        var choices = InboxDropChoices(inbox, mediaId);
        return choices.Count switch
        {
            0 => new DropDestination(null, name, [], null,
                "新着の整理のフォルダーがありません。登録したフォルダーのすぐ下に「@tmp」フォルダーを作ると、そこが新着の整理になります"),
            1 => new DropDestination(choices[0].Path, name, [], card, Creates: !choices[0].Exists),
            _ => new DropDestination(null, name, choices, card),
        };
    }

    /// <summary>
    /// メディア（Id。null ならメディアを見ていない）に落としたときの新着の整理のフォルダーの候補:
    /// そのメディアの対象フォルダーの中の新着の整理のフォルダー → どのメディアにも属さない新着の整理のフォルダー（ルートのすぐ下の @tmp など。
    /// そこの作品は種類で合うメディアのカードにも出る）→ どちらもなければ、1 つめの対象フォルダーに @tmp を作る。
    /// 「その他」はどのメディアにも属さないもの。メディアを見ていない・対象フォルダーのないメディアは、あるものすべて。
    /// </summary>
    private static List<InboxDrop> InboxDropChoices(IReadOnlyList<InboxDrop> inbox, string? mediaId)
    {
        var existing = inbox.Where(d => d.Exists).ToList();
        var shared = existing.Where(d => d.MediaId is null).ToList();
        if (mediaId is null)
            return existing;
        if (mediaId == OtherMediaId)
            return shared.Count > 0 ? shared : existing;
        if (existing.Where(d => d.MediaId == mediaId).ToList() is { Count: > 0 } mine)
            return mine;
        if (shared.Count > 0)
            return shared;
        return inbox.FirstOrDefault(d => d.MediaId == mediaId) is { } create ? [create] : existing;
    }

    /// <summary>知らせ・札に出す新着の整理の名前（「新着の整理（メディア）」）。</summary>
    private string InboxDropName(string? mediaId) => mediaId switch
    {
        null => "新着の整理",
        OtherMediaId => $"新着の整理（{OtherMediaLabel}）",
        var id => ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id) is { } nav ? $"新着の整理（{nav.Label}）" : "新着の整理",
    };

    /// <summary>新着の整理のフォルダーが 2 つ以上あって決まらないとき、どこへ入れるかを選んでもらう（前に選んだものを選んでおく）。やめたら null。</summary>
    private InboxDrop? ChooseInboxDrop(IReadOnlyList<InboxDrop> choices, int count)
    {
        var options = choices.Select(d => (Drop: d, Text: InboxDropOption(d))).ToList();
        var preferred = PreferredInboxDrop(choices);
        var answer = _dialogs.Choose("入れる先を選んでください",
            (count == 1 ? "落とした項目" : $"落とした {count:N0} 個の項目") + "を、どの新着の整理のフォルダーに入れますか？",
            [.. options.Select(o => o.Text)], options.FirstOrDefault(o => o.Drop == preferred).Text, "入れる");
        if (options.FirstOrDefault(o => o.Text == answer).Drop is not { } chosen)
            return null;
        _lastInboxDrop = chosen.Path;
        return chosen;
    }

    /// <summary>選ぶ画面の 1 行（「メディア: フルパス」）。</summary>
    private string InboxDropOption(InboxDrop drop) =>
        (drop.MediaId is { } id && ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id) is { } nav ? nav.Label : "新着の整理")
        + ": " + drop.Path + (drop.Exists ? "" : "（新しく作ります）");

    /// <summary>候補のうち、前に選んだもの（なければ 1 つめ）。</summary>
    private InboxDrop? PreferredInboxDrop(IReadOnlyList<InboxDrop> choices) =>
        choices.FirstOrDefault(d => string.Equals(d.Path, _lastInboxDrop, StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();

    /// <summary>落としたら何をするか（札の文と、カーソルの形）。</summary>
    private ExternalDropPlan PlanDrop(IReadOnlyList<string> paths, DropDestination destination, DropKeys keys)
    {
        if (destination.Problem is { } problem)
        {
            // 札は 1 文目を 1 行目、続きを 2 行目に出す（落としたときの知らせは全部を 1 行で）
            var cut = problem.IndexOf('。', StringComparison.Ordinal);
            return cut > 0 ? new ExternalDropPlan(DropAction.None, problem[..cut], problem[(cut + 1)..], null) : new ExternalDropPlan(DropAction.None, problem, "", null);
        }
        if (DropProblem(paths, destination.Folder) is { } bad)
            return new ExternalDropPlan(DropAction.None, bad, destination.Folder is { } at ? ShortPath(at) : "", destination.Target);
        var action = DropActionFor(paths, destination.Folder ?? PreferredInboxDrop(destination.Choices)?.Path, keys);
        if (action == DropAction.None)
            return new ExternalDropPlan(DropAction.None, "ここには入れられません（ドラッグ元が、移すことも写すことも許していません）", "", null);
        var where = destination.Folder is { } folder ? ShortPath(folder) + (destination.Creates ? "（新しく作ります）" : "")
            : destination.Choices.Count > 0 ? $"落としたあとで、入れるフォルダーを選びます（{destination.Choices.Count:N0} か所）"
            : "入れる先を確かめています…";
        var tip = !keys.CanMove || !keys.CanCopy ? null : action == DropAction.Move ? "Ctrl でコピー" : "Shift で移動";
        return new ExternalDropPlan(action, $"{destination.Name}へ{(action == DropAction.Move ? "移動" : "コピー")}",
            tip is null ? where : $"{where} ・ {tip}", destination.Target);
    }

    /// <summary>札に出すパス。長ければ途中を「…」にして、入れる先に近い終わりのほう（ドライブと最後のいくつかのフォルダー）を残す。</summary>
    public static string ShortPath(string path, int max = 56)
    {
        if (path.Length <= max)
            return path;
        var root = Path.GetPathRoot(path) ?? "";
        var head = root.Length == 0 || root.EndsWith('\\') ? root : root + "\\";
        var parts = path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var tail = "";
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            var next = tail.Length == 0 ? parts[i] : parts[i] + "\\" + tail;
            if (tail.Length > 0 && head.Length + 2 + next.Length > max)
                break;
            tail = next;
        }
        return head + "…\\" + tail;
    }

    /// <summary>
    /// 移すか写すか（エクスプローラーと同じ）: 同じドライブなら移し、別のドライブなら写す。Shift を押していれば移し、Ctrl を押していれば写す。
    /// ドラッグ元が許していないほうはしない。folder が決まっていなければ（選ぶ前）写す。
    /// </summary>
    private DropAction DropActionFor(IReadOnlyList<string> paths, string? folder, DropKeys keys)
    {
        var move = !keys.Ctrl && (keys.Shift || (folder is not null && paths.All(p => _library.MoveEnvironment.SameVolume(p, folder))));
        if (move ? !keys.CanMove : !keys.CanCopy)
            move = !move;
        return (move ? keys.CanMove : keys.CanCopy) ? move ? DropAction.Move : DropAction.Copy : DropAction.None;
    }

    /// <summary>落とせない理由（ドライブそのもの・同じフォルダー・フォルダーをその中へ）。folder が決まっていなければ、落とすものだけを見る。</summary>
    private static string? DropProblem(IReadOnlyList<string> paths, string? folder)
    {
        if (paths.Count == 0)
            return "入れるものがありません";
        if (paths.Any(p => Path.GetFileName(Path.TrimEndingDirectorySeparator(p)).Length == 0))
            return "ドライブはそのまま入れられません";
        if (folder is null)
            return null;
        var target = Path.TrimEndingDirectorySeparator(folder);
        if (paths.All(p => IsSameFolder(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)), target)))
            return "同じフォルダーにあります";
        if (paths.Any(p => IsSameOrInside(target, Path.TrimEndingDirectorySeparator(p))))
            return "フォルダーをその中へは入れられません";
        return null;
    }

    private static bool IsSameFolder(string? a, string b) =>
        a is not null && string.Equals(Path.TrimEndingDirectorySeparator(a), b, StringComparison.OrdinalIgnoreCase);

    /// <summary>path が folder そのものか、その中か。</summary>
    private static bool IsSameOrInside(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    // ---- 入れる ----

    /// <summary>落としたものを folder（フルパス）へ入れる（1 つずつ裏で）。name は知らせに出す入れる先の名前。creates なら先に folder を作る。</summary>
    private async Task ImportDroppedAsync(IReadOnlyList<string> paths, string folder, string name, bool move, bool creates)
    {
        var verb = move ? "移動" : "コピー";
        var cancel = new CancellationTokenSource();
        var activity = BeginActivity($"{name}へ{verb}する順番を待っています…", new RelayCommand(cancel.Cancel));
        List<DroppedItem> results;
        var entered = false;
        try
        {
            await _dropGate.WaitAsync(cancel.Token);
            entered = true;
            activity.Text = $"{name}へ{verb}しています…";
            var roots = _roots;
            var busy = BusyWorkIds();
            var into = LibraryLocationOf(folder);
            // ライブラリの作品のファイル・フォルダーそのものを移すときは、作品として移す。元か入れる先が登録したフォルダーの中なら、走査の書き込みと重ねない
            var works = move ? ExactWorksAt(paths) : [];
            var items = paths.Select(p => (Path: p, Work: works.GetValueOrDefault(p), InLibrary: into is not null || LibraryLocationOf(p) is not null)).ToList();
            var progress = new ThrottledProgress<(int Index, CopyProgress Copy)>(p =>
                ShowDropProgress(activity, name, verb, items.Count, p.Index, Path.GetFileName(Path.TrimEndingDirectorySeparator(items[p.Index].Path)), p.Copy));
            results = await Task.Run(() => ImportDroppedItems(items, folder, move, creates, into, roots, busy, progress, cancel.Token), CancellationToken.None);
        }
        catch (OperationCanceledException) when (!entered)
        {
            StatusText = $"{name}へ{verb}するのをやめました";
            return;
        }
        finally
        {
            EndActivity(activity);
            if (entered)
                _dropGate.Release();
        }

        var done = results.Where(r => r.To is not null).ToList();
        var failed = results.Where(r => r.To is null).ToList();
        // 一覧を新しくする: 作品として移したものは DB の場所を付け替え済み。フォルダー画面は読み直す
        if (done.Where(r => r.Work is not null).Select(r => r.Work!.Id).ToList() is { Count: > 0 } ids)
            await MergeWorksAsync(ids);
        if (IsFolderMode)
            await RereadFolderAsync();
        var text = DropResultText(done, failed, name, move);
        StatusText = text;
        if (done.Count == 0)
            return;
        // 登録したフォルダーの中なら走査して一覧に出す（移したものは元の場所も。作品として移したものは走査しなくてよい）
        var scan = DropScanFolders(folder, done);
        if (move)
            RememberDroppedMoves(done, name, scan);
        if (scan.Count > 0)
        {
            await ScanDroppedAsync(scan, name);
            StatusText = text;
        }
    }

    /// <summary>落としたもの 1 つずつを入れる（裏のスレッドで動く）。取り消したら、残りは入れない。</summary>
    private List<DroppedItem> ImportDroppedItems(IReadOnlyList<(string Path, WorkSummary? Work, bool InLibrary)> items, string folder, bool move, bool creates,
        FolderLocation? into, IReadOnlyList<RootStatus> roots, IReadOnlySet<string> busy, IProgress<(int Index, CopyProgress Copy)> progress, CancellationToken cancellationToken)
    {
        if (creates)
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [.. items.Select(i => new DroppedItem(i.Path, null, $"入れる先のフォルダーを作れません: {ex.Message}"))];
            }
        }
        var results = new List<DroppedItem>();
        for (var i = 0; i < items.Count; i++)
        {
            var (from, work, inLibrary) = items[i];
            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(new DroppedItem(from, null, "取り消しました"));
                continue;
            }
            var index = i;
            results.Add(ImportDroppedItem(from, folder, move, work, inLibrary, into, roots, busy,
                new ProgressRelay<CopyProgress>(p => progress.Report((index, p))), cancellationToken));
        }
        return results;
    }

    /// <summary>1 つを入れる（裏のスレッドで動く）。上書きはしない。</summary>
    private DroppedItem ImportDroppedItem(string from, string folder, bool move, WorkSummary? work, bool inLibrary, FolderLocation? into,
        IReadOnlyList<RootStatus> roots, IReadOnlySet<string> busy, IProgress<CopyProgress> progress, CancellationToken cancellationToken)
    {
        var source = Path.TrimEndingDirectorySeparator(from);
        var to = Path.Combine(folder, Path.GetFileName(source));
        if (IsSameFolder(Path.GetDirectoryName(source), Path.TrimEndingDirectorySeparator(folder)))
            return new DroppedItem(from, null, "同じフォルダーにあります");
        if (IsSameOrInside(Path.TrimEndingDirectorySeparator(folder), source))
            return new DroppedItem(from, null, "フォルダーをその中へは入れられません");
        if (!File.Exists(source) && !Directory.Exists(source))
            return new DroppedItem(from, null, "見つかりません");
        if (File.Exists(to) || Directory.Exists(to))
            return new DroppedItem(from, null, "入れる先に同じ名前のものがあります（上書きしません）");
        if (work is not null && into is { RootId: { } rootId, Path: var relative })
        {
            // ライブラリの作品をそのまま移す: 作品として移す（タグ・お気に入り・続きの位置を保つ。字幕などの付属のファイルもいっしょに移る）
            var size = work.SizeBytes;
            var moved = _library.MoveWorkTo(work, rootId, relative, roots, busy.Contains(work.Id),
                new ProgressRelay<long>(copied => progress.Report(new CopyProgress(CopyPhase.Copy, copied, size))), cancellationToken);
            return new DroppedItem(from, moved.Succeeded ? to : null, moved.Error, work, moved.Leftover);
        }
        var result = _library.ImportItem(source, to, move, inLibrary, progress, cancellationToken);
        return new DroppedItem(from, result.Succeeded ? to : null, result.Error, null, result.Leftover);
    }

    /// <summary>落としたパスのうち、ライブラリの作品（1 つのファイル・フォルダーの作品）そのものにあたるもの（パス → 作品）。</summary>
    private Dictionary<string, WorkSummary> ExactWorksAt(IReadOnlyList<string> paths)
    {
        var wanted = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (LibraryLocationOf(Path.TrimEndingDirectorySeparator(path)) is not { RootId: { } rootId, Path: { Length: > 0 } relative })
                continue;
            if (!wanted.TryGetValue(rootId, out var inRoot))
                wanted[rootId] = inRoot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            inRoot[relative] = path;
        }
        var found = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return found;
        foreach (var work in _allWorks)
        {
            if (work.Unit is WorkUnit.File or WorkUnit.Folder && work.Availability == Availability.Online
                && wanted.TryGetValue(work.RootId, out var inRoot) && inRoot.TryGetValue(work.SourcePath, out var path))
                found[path] = work;
        }
        return found;
    }

    /// <summary>入れている途中の進み具合を、「裏の作業」に出す。</summary>
    internal static void ShowDropProgress(StatusActivity activity, string name, string verb, int count, int index, string item, CopyProgress progress)
    {
        activity.Text = count == 1 ? $"「{item}」を{name}へ{verb}しています…" : $"{name}へ{verb}しています… {index + 1:N0} / {count:N0}";
        var phase = progress.Phase switch
        {
            CopyPhase.Flush => "書き込みを確定しています",
            CopyPhase.Verify => "照合しています",
            _ => count == 1 ? "" : $"「{item}」",
        };
        activity.Detail = progress.Total > 0 ? $"{phase} {MoveExecutor.FormatBytes(progress.Done)} / {MoveExecutor.FormatBytes(progress.Total)}".Trim() : phase;
        var percent = progress.Total > 0 ? progress.Done * 100.0 / progress.Total : (double?)null;
        if (count == 1)
        {
            activity.Percent = percent;
            return;
        }
        // 写す・確定させる・照合するを通して 1 本にする（段階ごとに 0 へ戻さない）
        var file = progress.Phase switch
        {
            CopyPhase.Flush => 50,
            CopyPhase.Verify => 50 + ((percent ?? 0) / 2),
            _ => (percent ?? 0) / 2,
        };
        activity.Show((index + (file / 100)) * 100 / count, file, many: true);
    }

    /// <summary>知らせ・Ctrl+Z に出す入れる先の名前（「」で囲んだフォルダーの名前は、長ければ先頭だけにする。フォルダー画面で移したときと同じ）。</summary>
    private static string ShortDropName(string name) =>
        name.Length > 2 && name[0] == '「' && name[^1] == '」' ? $"「{UndoName(name[1..^1])}」" : name;

    /// <summary>入れた結果の知らせ。</summary>
    private static string DropResultText(IReadOnlyList<DroppedItem> done, IReadOnlyList<DroppedItem> failed, string name, bool move)
    {
        static string NameOf(DroppedItem item) => UndoName(Path.GetFileName(Path.TrimEndingDirectorySeparator(item.From)));
        var verb = move ? "移しました" : "コピーしました";
        var text = done.Count switch
        {
            0 => "",
            1 => $"「{NameOf(done[0])}」を{ShortDropName(name)}へ{verb}",
            _ => $"{done.Count:N0} 個の項目を{ShortDropName(name)}へ{verb}",
        };
        if (move && done.Count > 0)
            text += "（Ctrl+Z で元に戻せます）";
        if (failed.Count > 0)
        {
            var could = move ? "移せませんでした" : "コピーできませんでした";
            text += (text.Length > 0 ? "。" : "") + (failed.Count == 1 && done.Count == 0
                ? $"「{NameOf(failed[0])}」を{could}: {failed[0].Error}"
                : $"{failed.Count:N0} 個は{could}（「{NameOf(failed[0])}」: {failed[0].Error}）");
        }
        if (done.Select(d => d.Note).OfType<string>().FirstOrDefault() is { } note)
            text += $"。注意: {note}";
        return text;
    }

    /// <summary>
    /// 入れたあとに走査するフォルダー（ルートの Id → ルートからの相対）: 入れた先と、移したものの元の場所（登録したフォルダーの中だけ）。
    /// 作品として移したものは DB を付け替え済みなので、それだけなら走査しない。
    /// </summary>
    private Dictionary<string, IReadOnlyList<string>> DropScanFolders(string folder, IReadOnlyList<DroppedItem> done)
    {
        var folders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string? path)
        {
            if (path is null || LibraryLocationOf(Path.TrimEndingDirectorySeparator(path)) is not { RootId: { } rootId, Path: var relative })
                return;
            if (!folders.TryGetValue(rootId, out var list))
                folders[rootId] = list = [];
            if (!list.Contains(relative, StringComparer.OrdinalIgnoreCase))
                list.Add(relative);
        }
        var loose = done.Where(d => d.Work is null).ToList();
        if (loose.Count > 0 || (done.Count > 0 && IsInsideShownWork(folder)))
            Add(folder);
        foreach (var item in loose)
            Add(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(item.From)));
        return folders.ToDictionary(f => f.Key, f => (IReadOnlyList<string>)f.Value, StringComparer.Ordinal);
    }

    /// <summary>フォルダーが、フォルダーの作品（かその中）か。</summary>
    private bool IsInsideShownWork(string folder) =>
        LibraryLocationOf(Path.TrimEndingDirectorySeparator(folder)) is { RootId: { } rootId, Path: { Length: > 0 } relative }
        && _allWorks.Any(w => w.Unit == WorkUnit.Folder && w.RootId == rootId && CatalogStore.IsUnder(relative, w.SourcePath));

    /// <summary>入れた先などを走査する（ほかの走査をしていれば、終わるのを待ってから。走査の範囲を差し替えない）。</summary>
    private Task ScanDroppedAsync(Dictionary<string, IReadOnlyList<string>> folders, string name) => ScanAsync(folders, auto: name.Trim('「', '」'));

    /// <summary>移したものを覚える（Ctrl+Z で元の場所へ戻す。作品は作品として戻す）。scan は入れたあとに走査したフォルダー（戻したあとも走査する）。</summary>
    private void RememberDroppedMoves(IReadOnlyList<DroppedItem> moved, string name, Dictionary<string, IReadOnlyList<string>> scan)
    {
        var first = UndoName(Path.GetFileName(Path.TrimEndingDirectorySeparator(moved[0].From)));
        var label = moved.Count == 1 ? $"「{first}」を{ShortDropName(name)}へ移した" : $"{moved.Count:N0} 個の項目を{ShortDropName(name)}へ移した";
        var undone = moved.Count == 1 ? $"「{first}」を元の場所へ戻しました" : $"{moved.Count:N0} 個の項目を元の場所へ戻しました";
        var ids = moved.Where(m => m.Work is not null).Select(m => m.Work!.Id).ToHashSet();
        PushUndo(new UndoStep(label, undone, async () =>
        {
            var roots = _roots;
            var inLibrary = moved.Select(m => LibraryLocationOf(m.To!) is not null || LibraryLocationOf(m.From) is not null).ToList();
            var errors = await Task.Run(() =>
            {
                var current = ids.Count == 0 ? new Dictionary<string, WorkSummary>() : _library.ListWorks(ids).ToDictionary(w => w.Id);
                return moved.Select((m, i) => MoveDroppedBack(m, current, roots, inLibrary[i])).ToList();
            });
            if (ids.Count > 0)
                await MergeWorksAsync(ids);
            await AfterFilesReturnedAsync();
            if (scan.Count > 0)
                await ScanDroppedAsync(scan, name);
            return errors.FirstOrDefault(e => e is not null);
        }, Works: ids));
    }

    /// <summary>移したもの 1 つを元の場所へ戻す（裏のスレッドで動く）。戻せなければ理由を返す。上書きはしない。</summary>
    private string? MoveDroppedBack(DroppedItem item, IReadOnlyDictionary<string, WorkSummary> current, IReadOnlyList<RootStatus> roots, bool inLibrary)
    {
        if (item.To is not { } to)
            return null;
        // 作品のフォルダーの中へ移すと、走査でその作品の中身になる（作品ではなくなる）。そのときはファイルとして戻す
        if (item.Work is { } work && current.TryGetValue(work.Id, out var now))
        {
            return _library.MoveWorkTo(now, work.RootId, Path.GetDirectoryName(work.SourcePath) ?? "", roots).Error;
        }
        var back = Path.TrimEndingDirectorySeparator(item.From);
        if (File.Exists(back) || Directory.Exists(back))
            return $"元の場所に「{Path.GetFileName(back)}」があります（上書きしません）";
        return _library.ImportItem(to, back, move: true, inLibrary).Error;
    }
}

/// <summary>落としたときの操作（ドラッグ中のカーソルの形）。</summary>
public enum DropAction { None, Copy, Move }

/// <summary>ドラッグの状態: 押しているキー（Shift で移す・Ctrl で写す）と、ドラッグ元が許す操作。</summary>
public sealed record DropKeys(bool Shift = false, bool Ctrl = false, bool CanMove = true, bool CanCopy = true);

/// <summary>
/// 落としたら何をするかの見込み（ドラッグ中に下の札に出す）。Text・Detail は札の 1 行目・2 行目。
/// Target は落とす先として目立たせるもの（ポインターの下のフォルダー・メディアのカード・ツリーの行。なければ null）。
/// </summary>
public sealed record ExternalDropPlan(DropAction Action, string Text, string Detail, object? Target)
{
    public bool CanDrop => Action != DropAction.None;

    public bool IsMove => Action == DropAction.Move;
}
