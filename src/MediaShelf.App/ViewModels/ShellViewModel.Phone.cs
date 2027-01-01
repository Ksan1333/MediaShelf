using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.ViewModels;

// スマホ（MediaShelf Go）からの整理（2026-12-17 ユーザー希望「MediaShelfGOでもPCと同じ操作ができるようにしたい。新着の整理、集める、今ある操作、
// メディア別の操作」）。PC の画面の選択・開いているビューアには触れず、作品の ID で頼まれたものだけを変える。移す・ごみ箱・元に戻すは
// PC の画面と同じ処理を通すので、PC の Ctrl+Z でも、スマホの「元に戻す」でも戻せる。
public sealed partial class ShellViewModel
{
    /// <summary>1 回に返す作品の数の上限。</summary>
    private const int PhonePage = 60;

    /// <summary>返事を待たせる長さ。別のドライブへの移動など、これより長い操作は途中で返し、終わったら status で知らせる。</summary>
    internal TimeSpan PhoneWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>番号を付けた頼みごとの返事を待たせる長さ（スマホは画面に先に反映しているので、届いたことが分かればよい）。</summary>
    private static readonly TimeSpan PhoneTicketWait = TimeSpan.FromSeconds(1.5);

    /// <summary>覚えておく番号の数。</summary>
    private const int PhoneTicketLimit = 200;

    /// <summary>ライブラリを変える頼みごとは 1 つずつ。</summary>
    private readonly SemaphoreSlim _phoneChanges = new(1, 1);

    /// <summary>
    /// スマホが番号（ticket）を付けた頼みごと。スマホは終わるのを待たずに次を頼み、終わったかと「元に戻す」は番号で聞く。
    /// 返事が届かずに同じ番号でもう一度頼まれても、2 回はしない。
    /// </summary>
    private sealed class PhoneJob
    {
        public Task<DeskReply> Running { get; set; } = null!;

        /// <summary>順番が来て、変え始めた（ここからは、やめずに、終わってから戻す）。</summary>
        public bool Started { get; set; }

        public bool CalledOff { get; set; }

        public DeskReply? Reply => Running.IsCompletedSuccessfully ? Running.Result : null;
    }

    private readonly Dictionary<string, PhoneJob> _phoneJobs = new(StringComparer.Ordinal);
    private readonly Queue<string> _phoneTickets = new();

    private int _phoneRunning;
    private int _phoneResultNumber;
    private string? _phoneResult;

    /// <summary>スマホから頼まれた操作の途中か（窓を出さない本体を終えてよいかを決める）。</summary>
    internal bool IsPhoneBusy => _phoneRunning > 0 || _phoneHearing.Any(_transcribing.Contains);

    /// <summary>ライブラリの頼みごとに答える（画面のスレッドで呼ぶ）。知らない頼みごとなら null。</summary>
    internal async Task<DeskReply?> AnswerPhoneAsync(DeskRequest request)
    {
        var args = request.Args;
        switch (request.Op)
        {
            case "status":
                return Answer(Text(args, "ticket") is { Length: > 0 } ticket ? PhoneJobState(ticket) : await PhoneStatusAsync(request.HideR18));
            case "works":
                return Answer(await PhoneWorksAsync(args, request.HideR18));
            case "authors":
                return Answer(await PhoneAuthorsAsync(args, request.HideR18));
            case "collections":
                return Answer(await PhoneCollectionsAsync(request.HideR18));
            case "collect":
                return await ChangeAsync(request, CollectForPhoneAsync);
            case "uncollect":
                return await ChangeAsync(request, UncollectForPhoneAsync);
            case "places":
                return await PhonePlacesAsync(args);
            case "move":
                return await ChangeAsync(request, MoveForPhoneAsync);
            case "delete":
                return await ChangeAsync(request, DeleteForPhoneAsync);
            case "reviewed":
            case "unreview":
                return await ChangeAsync(request, async (works, _) =>
                {
                    var done = request.Op == "reviewed";
                    var targets = works.Where(w => (w.Policy.Handling == FolderHandling.Inbox || w.AwaitsReview) && w.ReviewedAt is null == done).ToList();
                    if (targets.Count == 0)
                        return Failed(done ? "新着の整理にある作品ではありません" : "新着の整理に戻せる作品ではありません");
                    var roots = _roots;
                    await Task.Run(() => _library.SetReviewed(targets, done ? _library.UtcNow() : null, roots));
                    await MergeWorksAsync(Ids(targets));
                    return Done(done ? $"{Named(targets)}を確認済みにしました" : $"{Named(targets)}を新着の整理に戻しました");
                });
            case "favorite":
                return await ChangeAsync(request, async (works, a) =>
                {
                    var on = a["on"]?.GetValue<bool>() ?? true;
                    await Task.Run(() => _library.SetFavorite(works, on));
                    await RefreshWorksAsync(Ids(works), select: false);
                    return Done(on ? $"{Named(works)}をお気に入りに入れました" : $"{Named(works)}をお気に入りから外しました");
                });
            case "rating":
                return await ChangeAsync(request, async (works, a) =>
                {
                    var rating = Math.Clamp(a["value"]?.GetValue<int>() ?? 0, 0, 5);
                    await Task.Run(() => _library.SetRating(works, rating));
                    await RefreshWorksAsync(Ids(works), select: false);
                    return Done(rating > 0 ? $"{Named(works)}を★{rating}にしました" : $"{Named(works)}の評価を外しました");
                });
            case "color":
                return await ChangeAsync(request, async (works, a) =>
                {
                    if (!Enum.TryParse<ColorLabel>(Text(a, "value"), ignoreCase: true, out var color) || !Enum.IsDefined(color))
                        return Failed("その色はありません");
                    await Task.Run(() => _library.SetColorLabel(works, color));
                    await RefreshWorksAsync(Ids(works), select: false);
                    return Done(color != ColorLabel.None ? $"{Named(works)}に色ラベル「{ColorLabelVisuals.NameOf(color)}」を付けました" : $"{Named(works)}の色ラベルを外しました");
                });
            case "age":
                return await ChangeAsync(request, async (works, a) =>
                {
                    AgeRating? rating = null;
                    if (Text(a, "value") is var value && value != "inherit")
                    {
                        if (!Enum.TryParse<AgeRating>(value, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                            return Failed("その年齢区分はありません");
                        rating = parsed;
                    }
                    await Task.Run(() => _library.SetWorkAgeRatings(works, rating));
                    await RefreshWorksAsync(Ids(works), select: false);
                    return Done(rating is { } r ? $"{Named(works)}の年齢区分を{AgeLabels.For(r)}にしました" : $"{Named(works)}の年齢区分を、フォルダーの設定に従うようにしました");
                });
            case "tags":
                return await ChangeAsync(request, TagForPhoneAsync);
            case "rename":
                return await ChangeAsync(request, RenameForPhoneAsync);
            case "play":
                return await ChangeAsync(request, (works, a) => LaunchForPhoneAsync(works[0], Text(a, "exe")));
            case "play-state":
                return Answer(PlayStateForPhone(args));
            case "play-setup":
                return await ChangeAsync(request, (works, _) => PlaySetupForPhoneAsync(works[0]));
            case "play-keys":
                return await ChangeAsync(request, (works, a) => Task.FromResult(PlayKeysForPhone(works[0], a)));
            case "play-stop":
                return await ChangeAsync(request, (works, a) => StopGameForPhoneAsync(works[0], a["force"] is JsonValue f && f.TryGetValue<bool>(out var force) && force));
            case "play-restart":
                return await ChangeAsync(request, (works, _) => RestartGameForPhoneAsync(works[0]));
            case "play-window":
                return Answer(await PlayWindowForServerAsync(args));
            case "hear":
                return await HearForPhoneAsync(Text(args, "path"), args["start"] is JsonValue s && s.TryGetValue<bool>(out var start) && start);
            case "undo":
                return await UndoForPhoneAsync(args);
            default:
                return null;
        }
    }

    // ---- 返事 ----

    private static DeskReply Answer(JsonObject json) => new(200, json);

    private static DeskReply Done(string text) => Answer(new JsonObject { ["message"] = text });

    /// <summary>元に戻せる操作の返事（undo は、戻すときにスマホが送り返す操作の名前）。</summary>
    private DeskReply Undoable(string text) => Answer(new JsonObject { ["message"] = text, ["undo"] = CanUndo ? NextUndoLabel : null });

    private static DeskReply Failed(string text) => DeskChannel.Refuse(text);

    private static string Text(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static int Number(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

    private static HashSet<string> Ids(IEnumerable<WorkSummary> works) => works.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);

    private static string Named(IReadOnlyList<WorkSummary> works) => works.Count == 1 ? $"「{UndoName(works[0].Title)}」" : $"{works.Count:N0} 件";

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray list ? [.. list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];

    /// <summary>スマホに見せる作品: 見つかっていて、隠したメディアのものでなく、「R18 を出さない」なら R18 でないもの（棚と同じ決まり）。</summary>
    private static bool IsForPhone(WorkSummary work, PhoneMedia matchers, bool hideR18) =>
        work.Availability == Availability.Online && !(hideR18 && work.EffectiveAgeRating == AgeRating.R18)
        && (work.IsInInbox || matchers.Any(m => m.Contains(work))) && !matchers.IsLocked(work);

    private PhoneMedia PhoneMatchers() => new(_matchers.Where(m => !m.Media.Hidden), _library);

    /// <summary>スマホに見せるメディア。鍵付きのコレクションの作品は、PC で鍵を開けている間も見せない（読むのは使うとき）。</summary>
    private sealed class PhoneMedia(IEnumerable<MediaMatcher> shown, LibraryService library) : List<MediaMatcher>(shown)
    {
        private readonly Lazy<Func<WorkSummary, bool>> _locked = new(() => library.LockedWorks(evenOpened: true));

        public bool IsLocked(WorkSummary work) => _locked.Value(work);
    }

    /// <summary>
    /// ライブラリを変える頼みごと。頼まれた作品を DB から読み直し、見せてよいものだけを渡す。PhoneWait までに終わらなければ、先に「続けています」と返す。
    /// </summary>
    private async Task<DeskReply> ChangeAsync(DeskRequest request, Func<IReadOnlyList<WorkSummary>, JsonObject, Task<DeskReply>> change)
    {
        var ids = Strings(request.Args["ids"]).Distinct(StringComparer.Ordinal).Take(500).ToList();
        if (ids.Count == 0)
            return Failed("作品が選ばれていません");
        return await RunForPhoneAsync(request.Args, async () =>
        {
            var matchers = PhoneMatchers();
            var works = await Task.Run(() => _library.ListWorks(ids).Where(w => IsForPhone(w, matchers, request.HideR18)).ToList());
            if (works.Count == 0)
                return Failed("作品が見つかりません（PC で移したか、消したのかもしれません）");
            return await change(works, request.Args);
        });
    }

    private async Task<DeskReply> RunForPhoneAsync(JsonObject args, Func<Task<DeskReply>> change)
    {
        var ticket = Text(args, "ticket");
        if (!_phoneJobs.TryGetValue(ticket, out var job))
        {
            job = new PhoneJob();
            if (ticket.Length > 0)
            {
                _phoneJobs[ticket] = job;
                _phoneTickets.Enqueue(ticket);
                if (_phoneTickets.Count > PhoneTicketLimit)
                    _phoneJobs.Remove(_phoneTickets.Dequeue());
            }
            job.Running = RunAsync();
        }
        if (await Task.WhenAny(job.Running, Task.Delay(ticket.Length > 0 && PhoneTicketWait < PhoneWait ? PhoneTicketWait : PhoneWait)) == job.Running)
            return Copy(await job.Running);
        if (ticket.Length == 0)
            _ = NoteWhenDoneAsync(job.Running);
        return Answer(new JsonObject { ["running"] = true, ["message"] = "PC で続けています。終わったら知らせます" });

        async Task<DeskReply> RunAsync()
        {
            _phoneRunning++;
            try
            {
                await _phoneChanges.WaitAsync();
                try
                {
                    // PC の画面で移している途中なら、終わるのを待つ
                    for (var i = 0; i < 600 && (IsExecuting || !FileWork.IsCompleted); i++)
                        await Task.Delay(500);
                    if (IsExecuting || !FileWork.IsCompleted)
                        return Failed("PC がほかの作品を移している途中です。少し待ってから、もう一度してください");
                    if (job.CalledOff)
                        return Failed("取りやめました");
                    job.Started = true;
                    return await change();
                }
                finally
                {
                    _phoneChanges.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                return Failed($"できませんでした: {ex.Message}");
            }
            finally
            {
                _phoneRunning--;
            }
        }

        async Task NoteWhenDoneAsync(Task<DeskReply> task)
        {
            _phoneResult = (await task).Json["message"]?.GetValue<string>();
            _phoneResultNumber++;
        }
    }

    /// <summary>覚えてある返事の写し（返す JSON は、1 度ずつ別のものにする）。</summary>
    private static DeskReply Copy(DeskReply reply) => reply with { Json = (JsonObject)reply.Json.DeepClone() };

    /// <summary>番号を付けた頼みごとの様子。known が false なら、この番号は届いていない（本体を起こし直したときも）。</summary>
    private JsonObject PhoneJobState(string ticket)
    {
        if (!_phoneJobs.TryGetValue(ticket, out var job))
            return new JsonObject { ["known"] = false };
        var json = job.Reply is { } reply ? Copy(reply).Json : [];
        json["known"] = true;
        json["done"] = job.Reply is not null;
        json["ok"] = job.Reply?.Status == 200;
        return json;
    }

    // ---- 今の様子と一覧 ----

    private async Task<JsonObject> PhoneStatusAsync(bool hideR18)
    {
        var (works, matchers) = (_allWorks, PhoneMatchers());
        var inbox = await Task.Run(() => works.Count(w => w.IsInInbox && IsForPhone(w, matchers, hideR18)));
        return new JsonObject
        {
            ["inbox"] = inbox,
            ["undo"] = CanUndo ? NextUndoLabel : null,
            ["busy"] = IsPhoneBusy || IsExecuting || !FileWork.IsCompleted,
            ["result"] = _phoneResult,
            ["resultNumber"] = _phoneResultNumber,
        };
    }

    /// <summary>
    /// 一覧。place が inbox なら新着の整理、media ならそのメディア（media と、その中のフォルダー root・path）、author ならその作者（author はキー）、all なら全部のメディアと新着。ids なら、その作品だけ。
    /// q は題名・作者・タグの言葉（空白で区切るとすべてを含むもの）。sort は new・name・rating。offset から 60 件ずつ。
    /// </summary>
    private async Task<JsonObject> PhoneWorksAsync(JsonObject args, bool hideR18)
    {
        var (all, matchers, roots) = (_allWorks, PhoneMatchers(), _roots);
        var owners = matchers.Where(m => m.Media.Folders.Count > 0).ToList();
        var (place, mediaId, rootId, path) = (Text(args, "place"), Text(args, "media"), Text(args, "root"), Text(args, "path").Trim('\\'));
        var words = Text(args, "q").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var authors = place == "author" ? await AuthorsForPhoneAsync(hideR18) : null;
        var authorKey = Text(args, "author");
        var opened = place == "collection" ? await Task.Run(() => PhoneCollection(Text(args, "collection"), MediaCheck())) : null;
        var (sort, offset, wanted) = (Text(args, "sort"), Math.Max(0, Number(args, "offset")), Strings(args["ids"]).ToHashSet(StringComparer.Ordinal));
        return await Task.Run(() =>
        {
            var media = new JsonArray();
            var folders = new JsonArray();
            IEnumerable<WorkSummary> list;
            string? current = null;
            if (wanted.Count > 0)
            {
                list = all.Where(w => wanted.Contains(w.Id) && IsForPhone(w, matchers, hideR18));
            }
            else if (authors is not null)
            {
                // その人の作品。media はメディアの名前（作者のページの枝と同じ）
                var works = authors.Index.GetValueOrDefault(authorKey) ?? [];
                foreach (var m in AuthorItemSpec.CountMedia(works))
                    media.Add(new JsonObject { ["id"] = m.Label, ["name"] = m.Label, ["count"] = m.Count });
                list = works.Where(w => mediaId.Length == 0 || w.Label == mediaId).Select(w => w.Work);
            }
            else if (place == "collection")
            {
                list = opened is null ? [] : all.Where(w => opened.Contains(w) && IsForPhone(w, matchers, hideR18));
            }
            else if (place == "all")
            {
                list = all.Where(w => w.Availability == Availability.Online && IsForPhone(w, matchers, hideR18));
            }
            else if (place == "inbox")
            {
                // PC の新着の整理と同じ分け方（いちばん近いフォルダーのメディア。どれでもなければ「その他」）
                var fresh = all.Where(w => w.IsInInbox && IsForPhone(w, matchers, hideR18)).Select(w => (Work: w, Owners: InboxMediaOwners(owners, w))).ToList();
                foreach (var m in owners)
                    if (fresh.Count(f => f.Owners.Contains(m.Media.Id)) is > 0 and var n)
                        media.Add(new JsonObject { ["id"] = m.Media.Id, ["name"] = m.Media.Name, ["count"] = n });
                if (fresh.Count(f => f.Owners.Count == 0) is > 0 and var other)
                    media.Add(new JsonObject { ["id"] = OtherMediaId, ["name"] = "その他", ["count"] = other });
                list = fresh.Where(f => mediaId.Length == 0 || (mediaId == OtherMediaId ? f.Owners.Count == 0 : f.Owners.Contains(mediaId))).Select(f => f.Work);
            }
            else
            {
                foreach (var m in matchers)
                    media.Add(new JsonObject { ["id"] = m.Media.Id, ["name"] = m.Media.Name });
                var matcher = matchers.FirstOrDefault(m => m.Media.Id == mediaId) ?? matchers.FirstOrDefault();
                current = matcher?.Media.Id;
                if (matcher is null)
                {
                    list = [];
                }
                else
                {
                    var inMedia = all.Where(w => !w.IsInInbox && w.Availability == Availability.Online && !(hideR18 && w.EffectiveAgeRating == AgeRating.R18) && matcher.Contains(w));
                    if (rootId.Length > 0)
                        inMedia = inMedia.Where(w => w.RootId == rootId && (path.Length == 0 || w.SourcePath.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)));
                    var shown = inMedia.ToList();
                    list = shown;
                    if (words.Length == 0)
                    {
                        // すぐ下のフォルダー。いちばん上では、対象フォルダーが 1 つならその中、いくつもあれば対象フォルダー
                        var tops = rootId.Length > 0 ? [(Root: rootId, Path: path)] : matcher.Media.Folders.Select(f => (Root: f.RootId, Path: f.RelativePath)).Distinct().ToList();
                        if (tops.Count == 1)
                        {
                            foreach (var group in shown.Where(w => w.RootId == tops[0].Root).Select(w => ChildFolder(w.SourcePath, tops[0].Path)).OfType<string>()
                                .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, ExplorerOrder.Instance))
                                folders.Add(Folder(tops[0].Root, tops[0].Path.Length == 0 ? group.Key : tops[0].Path + "\\" + group.Key, group.Key, group.Count()));
                            list = shown.Where(w => w.RootId == tops[0].Root && ChildFolder(w.SourcePath, tops[0].Path) is null);
                        }
                        else if (tops.Count > 1)
                        {
                            foreach (var top in tops)
                                if (shown.Count(w => w.RootId == top.Root && ChildFolder(w.SourcePath + "\\.", top.Path) is not null) is > 0 and var n)
                                    folders.Add(Folder(top.Root, top.Path, top.Path.Length > 0 ? Path.GetFileName(top.Path)
                                        : roots.FirstOrDefault(r => r.Root.Id == top.Root)?.Root.DisplayName ?? "", n));
                            list = [];
                        }
                    }
                }
            }
            if (words.Length > 0)
                list = list.Where(w => words.All(word => w.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
                    || w.FirstFact(NameFields.Author)?.Contains(word, StringComparison.OrdinalIgnoreCase) == true
                    || w.Tags.Any(t => t.Contains(word, StringComparison.OrdinalIgnoreCase))));
            // 同じ走査で入った作品は時刻も同じなので、名前の順にする（曲がでたらめに並ばない）。数の多い一覧は、比べるのに時間がかかるので ID の順
            var found = list.ToList();
            list = found;
            var byPlace = found.Count <= 5000;
            var sorted = (sort switch
            {
                "hand" when opened?.Positions is { } at => list.OrderBy(w => at[w.Id]),
                "name" => list.OrderBy(w => w.Title, ExplorerOrder.Instance),
                "rating" => list.OrderByDescending(w => w.Rating).ThenByDescending(w => w.CreatedAt),
                _ => list.OrderByDescending(w => w.CreatedAt),
            }).ThenBy(w => byPlace ? w.SourcePath : "", ExplorerOrder.Instance).ThenBy(w => w.Id, StringComparer.Ordinal).ToList();
            var items = new JsonArray();
            foreach (var work in sorted.Skip(offset).Take(wanted.Count > 0 ? 500 : PhonePage))
            {
                var item = PhoneWork(work, roots);
                if (work.Unit == WorkUnit.Group)
                    item["files"] = new JsonArray([.. _library.GetWorkFileNames(work).Select(n => (JsonNode)n)]);
                items.Add(item);
            }
            return new JsonObject { ["total"] = sorted.Count, ["offset"] = offset, ["items"] = items, ["media"] = media, ["current"] = current, ["folders"] = folders };
        });

        static JsonObject Folder(string root, string path, string name, int count) => new() { ["root"] = root, ["path"] = path, ["name"] = name, ["count"] = count };

        // path のすぐ下のフォルダーの名前（作品が path に直接あるか、path の外なら null）
        static string? ChildFolder(string source, string path)
        {
            if (path.Length > 0)
            {
                if (!source.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))
                    return null;
                source = source[(path.Length + 1)..];
            }
            return source.IndexOf('\\') is > 0 and var i ? source[..i] : null;
        }
    }

    // ---- 作者別（2026-12-17） ----

    /// <summary>スマホに見せる作品だけで作った作者の索引。作品・メディアの設定・「R18 を出さない」が変わるまで使い回す。</summary>
    private (IReadOnlyList<WorkSummary>? Works, IReadOnlyList<MediaDefinition>? Media, RegisteredAuthors? Registered, bool HideR18, Task<AuthorsSnapshot>? Snapshot) _phoneAuthors;

    private Task<AuthorsSnapshot> AuthorsForPhoneAsync(bool hideR18)
    {
        var (works, media, roots, registered, matchers) = (_allWorks, _media, _roots, _registered, PhoneMatchers());
        if (_phoneAuthors is { Snapshot: { IsFaulted: false } ready } && ReferenceEquals(_phoneAuthors.Works, works) && ReferenceEquals(_phoneAuthors.Media, media) && ReferenceEquals(_phoneAuthors.Registered, registered) && _phoneAuthors.HideR18 == hideR18)
            return ready;
        var build = Task.Run(() => AuthorsSnapshotOf([.. works.Where(w => IsForPhone(w, matchers, hideR18))], media, roots, registered));
        _phoneAuthors = (works, media, registered, hideR18, build);
        return build;
    }

    /// <summary>作者の一覧。q は名前の言葉、sort は name・new（最後に届いた順）・count。offset から 60 人ずつ。</summary>
    private async Task<JsonObject> PhoneAuthorsAsync(JsonObject args, bool hideR18)
    {
        var (q, sort, offset) = (Text(args, "q").Trim(), Text(args, "sort"), Math.Max(0, Number(args, "offset")));
        var snapshot = await AuthorsForPhoneAsync(hideR18);
        return await Task.Run(() =>
        {
            var found = snapshot.Items.Concat(snapshot.TmpAuthors).Where(a => q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
            var sorted = (sort switch
            {
                "new" => found.OrderByDescending(a => a.LastArrived).ThenBy(a => a.Name, ExplorerOrder.Instance),
                "count" => found.OrderByDescending(a => a.Count).ThenBy(a => a.Name, ExplorerOrder.Instance),
                _ => found.OrderBy(a => a.Name, ExplorerOrder.Instance),
            }).ToList();
            var items = sorted.Skip(offset).Take(PhonePage).Select(a => (JsonNode)new JsonObject
            {
                ["key"] = a.Key, ["name"] = a.Name, ["count"] = a.Count, ["tmp"] = IsTmpAuthorKey(a.Key),
                ["media"] = string.Join("・", a.Media.Take(3).Select(m => m.Label)),
                ["cover"] = a.Covers is [var cover, ..] ? new JsonObject { ["id"] = cover.Id, ["kind"] = cover.Kind.ToString().ToLowerInvariant(), ["v"] = PhoneVersion(cover) } : null,
            });
            return new JsonObject { ["total"] = sorted.Count, ["offset"] = offset, ["items"] = new JsonArray([.. items]) };
        });
    }

    private static string PhoneVersion(WorkSummary w) => $"{w.SizeBytes:x}-{w.UpdatedAt.Ticks:x}";

    private static JsonObject PhoneWork(WorkSummary w, IReadOnlyList<RootStatus> roots)
    {
        static JsonArray List(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);
        var folder = Path.GetDirectoryName(w.SourcePath) ?? "";
        var status = roots.FirstOrDefault(r => r.Root.Id == w.RootId);
        var root = status?.Root.DisplayName ?? "";
        return new JsonObject
        {
            // 中身を開くための実際の場所。サーバーが仮の公開フォルダーの番号に替え、スマホには送らない（WorkPlaces）
            ["place"] = status is { State: RootState.Online, CurrentPath: { } current } && w.Availability == Availability.Online ? Path.Combine(current, w.SourcePath) : null,
            ["id"] = w.Id,
            ["title"] = w.Title,
            ["author"] = AuthorTags.NamesOf(w) is { Count: > 0 } authors ? string.Join("、", authors) : null,
            ["kind"] = w.Kind.ToString().ToLowerInvariant(),
            ["single"] = w.Unit == WorkUnit.File,
            ["name"] = w.Unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(w.SourcePath) : Path.GetFileName(w.SourcePath),
            ["ext"] = w.Extension,
            ["folder"] = folder.Length == 0 ? root : root + "\\" + folder,
            ["size"] = w.SizeBytes,
            ["added"] = DateTime.SpecifyKind(w.CreatedAt, DateTimeKind.Utc).ToString("O"),
            ["age"] = w.EffectiveAgeRating.ToString().ToLowerInvariant(),
            ["ownAge"] = w.AgeRatingIsManual,
            ["rating"] = w.Rating,
            ["color"] = w.ColorLabel.ToString().ToLowerInvariant(),
            ["favorite"] = w.IsFavorite,
            ["tags"] = List(AuthorTags.First(w.Tags)),
            ["candidates"] = List(w.TagCandidates.DistinctBy(TagNames.Key).Take(20)),
            ["inbox"] = w.IsInInbox,
            ["review"] = w.AwaitsReview && w.ReviewedAt is null,
            ["kept"] = w.IsKept,
            ["v"] = PhoneVersion(w),
        };
    }

    /// <summary>作品のサムネイル（裏で呼ぶ）。なければ null。</summary>
    internal byte[]? PhoneThumbnail(string id, bool hideR18)
    {
        if (_thumbnails is null || _library.ListWorks([id]).FirstOrDefault() is not { } work || !IsForPhone(work, PhoneMatchers(), hideR18))
            return null;
        if (_roots.FirstOrDefault(r => r.Root.Id == work.RootId) is not { State: RootState.Online, CurrentPath: { } root })
            return null;
        try
        {
            if (_thumbnails.Load(work, root) is not { } image)
                return null;
            var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>このパス（フルパス）の作品の ID。作品の中のファイルなら、その作品（フォルダー 2 つ上まで）。スマホに見せない作品は入れない。</summary>
    internal async Task<Dictionary<string, string>> WorksAtAsync(IReadOnlyList<string> paths, bool hideR18)
    {
        var (all, matchers, roots) = (_allWorks, PhoneMatchers(), _roots);
        return await Task.Run(() =>
        {
            var wanted = new Dictionary<(string, string), List<(string Path, int Up)>>();
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var root in roots)
                {
                    if (root.CurrentPath is not { } top || !path.StartsWith(top.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var relative = path[(top.TrimEnd('\\').Length + 1)..];
                    for (var up = 0; up < 3 && !string.IsNullOrEmpty(relative); up++, relative = Path.GetDirectoryName(relative))
                    {
                        var key = (root.Root.Id, relative.ToUpperInvariant());
                        if (!wanted.TryGetValue(key, out var list))
                            wanted[key] = list = [];
                        list.Add((path, up));
                    }
                }
            }
            var found = new Dictionary<string, (string Id, int Up)>(StringComparer.Ordinal);
            if (wanted.Count > 0)
                foreach (var work in all)
                    if (wanted.TryGetValue((work.RootId, work.SourcePath.ToUpperInvariant()), out var list) && IsForPhone(work, matchers, hideR18))
                        foreach (var (path, up) in list)
                            if (!found.TryGetValue(path, out var best) || up < best.Up)
                                found[path] = (work.Id, up);
            return found.ToDictionary(f => f.Key, f => f.Value.Id, StringComparer.Ordinal);
        });
    }

    // ---- 入れる先 ----

    /// <summary>
    /// 入れる先: 何も付けなければ、ids の作品をしまうメディアの名前（shelf。新着の整理の作品だけ）と作者のフォルダー（own。何件もあれば、全部に共通のもの）と、最近使った先とメディアのフォルダー。
    /// root・path ならその中のフォルダー。q なら名前で探す。作者のフォルダーは、own と名前で探したときだけ出す（新着の整理と同じ）。
    /// </summary>
    private async Task<DeskReply> PhonePlacesAsync(JsonObject args)
    {
        var tops = MakeTops(MoveToCommand, everyMedia: true);
        var (rootId, path, q) = (Text(args, "root"), Text(args, "path").Trim('\\'), Text(args, "q").Trim());
        var places = new JsonArray();
        if (q.Length > 0)
        {
            var words = q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            IReadOnlyList<(string RootId, string RelativePath, string FolderText, string PathText)> index = _destinationMediaId is null ? await DestinationIndex()
                : await Task.Run(() => IndexDestinations([.. tops.Select(t => (t.RootId, t.RelativePath, t.FolderText, t.PathText, FullPathOf(t.RootId, t.RelativePath)))]));
            foreach (var (root, relative, _, text) in index.Where(e => words.All(w => e.PathText.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => Path.GetFileName(e.RelativePath).StartsWith(words[^1], StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(e => e.PathText.Length).Take(30))
                places.Add(Place(root, relative, text, null));
            return Answer(new JsonObject { ["places"] = places });
        }
        if (rootId.Length > 0)
        {
            if (DescribeSafely(tops, rootId, path) is not { } here || FullPathOf(rootId, path) is not { } full)
                return Failed("そのフォルダーには入れられません");
            foreach (var (name, more) in await Task.Run(() => MoveDestination.ListFolders(full, hidesAuthors: true).Take(1000)
                .Select((n, i) => (n, i >= 200 || MoveDestination.HasFolders(Path.Combine(full, n), hidesAuthors: true))).ToList()))
                places.Add(Place(rootId, path.Length == 0 ? name : path + "\\" + name, name, more));
            return Answer(new JsonObject { ["here"] = here.PathText, ["places"] = places });
        }
        var own = new JsonArray();
        var ids = Strings(args["ids"]).ToHashSet(StringComparer.Ordinal);
        var shelves = ids.Count == 0 ? [] : _allWorks.Where(w => ids.Contains(w.Id) && w.IsInInbox).Select(ShelfPlaceOf).OfType<MoveDestination>().Select(p => p.Header).Distinct().ToList();
        if (ids.Count > 0 && _allWorks.Where(w => ids.Contains(w.Id)).Select(w => AuthorFoldersOf(RowFor(w), MoveToCommand)).ToList() is [var first, .. var others])
        {
            var shared = first.Where(f => others.All(o => o.Any(x => string.Equals(x.FullPath, f.FullPath, StringComparison.OrdinalIgnoreCase)))).ToList();
            foreach (var (_, author) in await Task.Run(() => shared.Where(f => Directory.Exists(f.FullPath)).ToList()))
                own.Add(Place(author.RootId, author.RelativePath, author.PathText, null));
        }
        var recent = new JsonArray();
        foreach (var r in _recentDestinations.Where(r => AuthorFolders.Find(r.Path) is null))
            if (DescribeSafely(tops, r.RootId, r.Path) is { } d)
                recent.Add(Place(r.RootId, r.Path, d.PathText, null));
        foreach (var top in tops)
            places.Add(Place(top.RootId, top.RelativePath, top.Header, true));
        return Answer(new JsonObject { ["shelf"] = shelves switch { [] => null, [var one] => one, _ => "それぞれのメディア" }, ["own"] = own, ["recent"] = recent, ["places"] = places });

        static JsonObject Place(string root, string path, string text, bool? more) => new() { ["root"] = root, ["path"] = path, ["text"] = text, ["more"] = more };
    }

    private string? FullPathOf(string rootId, string relative) =>
        _roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } root } ? Path.Combine(root, relative) : null;

    /// <summary>入れる先の中のフォルダーか（「..」などで外へ出る道は断る）。</summary>
    private static (string PathText, string FolderText)? DescribeSafely(IReadOnlyList<MoveDestination> tops, string rootId, string path) =>
        path.Length > 0 && (Path.IsPathRooted(path) || path.Contains('/') || path.Contains(':')
            || path.Split('\\').Any(part => part.Length == 0 || part.Trim('.', ' ').Length == 0))
            ? null : DescribeDestination(tops, rootId, path);

    // ---- 変える ----

    private async Task<DeskReply> MoveForPhoneAsync(IReadOnlyList<WorkSummary> works, JsonObject args)
    {
        var (rootId, path) = (Text(args, "root"), Text(args, "path").Trim('\\'));
        var destination = ShelfDestination;
        if (rootId != PhoneShelf)
        {
            var tops = MakeTops(MoveToCommand, everyMedia: true);
            if (DescribeSafely(tops, rootId, path) is not { } place || FullPathOf(rootId, path) is not { } full)
                return Failed("そのフォルダーには入れられません");
            if (!await Task.Run(() => Directory.Exists(full)))
                return Failed("入れる先のフォルダーが見つかりません");
            destination = MoveDestination.Leaf(DestinationKind.Found, place.PathText, rootId, path, place.FolderText, MoveToCommand);
        }
        var blocked = await Task.Run(() => works.Select(_library.MoveBlockReason).ToList());
        var allowed = works.Where((_, i) => blocked[i] is null).ToList();
        if (allowed.Count == 0)
            return Failed(blocked.First(b => b is not null)!);
        var text = await RunMovesAsync(allowed, destination, -1, works.Count - allowed.Count);
        var old = allowed.ToDictionary(w => w.Id);
        var left = await Task.Run(() => _library.ListWorks(Ids(allowed)).Count(w => old[w.Id] is var o && (o.RootId, o.SourcePath, o.ReviewedAt) == (w.RootId, w.SourcePath, w.ReviewedAt)));
        return left < allowed.Count ? Undoable(ForPhone(text)) : Failed(ForPhone(text));
    }

    private async Task<DeskReply> DeleteForPhoneAsync(IReadOnlyList<WorkSummary> works, JsonObject args)
    {
        for (var i = 0; i < 30 && IsScanning; i++)
            await Task.Delay(500); // PC の画面でも、走査の間は消せない
        if (IsScanning)
            return Failed("PC がライブラリを読み直している途中です。終わってから、もう一度してください");
        var steps = _undoSteps.LastOrDefault();
        if (await PrepareDeleteAsync([.. works.Select(RowFor)]) is not { } change)
            return Failed(ForPhone(StatusText));
        await change.Run();
        return ReferenceEquals(steps, _undoSteps.LastOrDefault()) ? Failed(ForPhone(StatusText)) : Undoable(ForPhone(StatusText));
    }

    private async Task<DeskReply> TagForPhoneAsync(IReadOnlyList<WorkSummary> works, JsonObject args)
    {
        var (add, remove) = (Strings(args["add"]), Strings(args["remove"]).Select(TagNames.Key).ToHashSet());
        if (add.Count == 0 && remove.Count == 0)
            return Failed("変えるタグがありません");
        // PC の「タグを編集…」と同じ形（全部に付いているタグ・一部に付いているタグ）にして、足す・外すだけを重ねる
        var keys = works.Select(w => w.Tags.Select(TagNames.Key).ToHashSet()).ToList();
        var tags = works.SelectMany(w => w.Tags).DistinctBy(TagNames.Key).ToList();
        var common = tags.Where(t => keys.All(k => k.Contains(TagNames.Key(t)))).ToList();
        var everyone = common.Concat(add).DistinctBy(TagNames.Key).Where(t => !remove.Contains(TagNames.Key(t))).ToList();
        var some = tags.Except(common).Where(t => !remove.Contains(TagNames.Key(t)) && !everyone.Any(e => TagNames.Key(e) == TagNames.Key(t))).ToList();
        if (await Task.Run(() => _library.SetTagsForWorks(works, everyone, some)) is { } error)
            return Failed(error);
        await RefreshWorksAsync(Ids(works), select: false);
        return Done(works.Count == 1 && everyone.Count == 0 ? $"{Named(works)}のタグをすべて外しました" : $"{Named(works)}のタグを変えました");
    }

    private async Task<DeskReply> RenameForPhoneAsync(IReadOnlyList<WorkSummary> works, JsonObject args)
    {
        if (works.Count != 1)
            return Failed("名前は 1 つずつ変えてください");
        if (works[0].IsKept)
            return Failed("保管フォルダーの作品なので、名前を変えません");
        if (IsScanning)
            return Failed("PC がライブラリを読み直している途中です。終わってから、もう一度してください");
        var (work, name, roots) = (works[0], Text(args, "name").Trim(), _roots);
        var error = await Task.Run(() =>
        {
            var plan = _library.PlanRename(work, roots, name);
            return plan.IsValid ? _library.Rename(work, plan) : plan.Error ?? "その名前には変えられません";
        });
        await MergeWorksAsync([work.Id]);
        return error is null ? Done($"名前を「{UndoName(name)}」に変えました") : Failed(error);
    }

    /// <summary>
    /// 元に戻す。スマホが見ていた操作（label）がいちばん新しいときだけ（PC であとからした操作を、知らずに戻さない）。
    /// of は、戻す操作の番号: まだ始めていなければやめ、途中なら、終わってから戻す。
    /// </summary>
    private async Task<DeskReply> UndoForPhoneAsync(JsonObject args)
    {
        const string Later = "PC で、あとからほかの操作をしています。PC の MediaShelf で確かめてください";
        if (Text(args, "of") is { Length: > 0 } of)
        {
            if (!_phoneJobs.TryGetValue(of, out var job))
                return Failed("元に戻せる操作がありません");
            if (!job.Started && job.Reply is null)
            {
                job.CalledOff = true;
                return Done("取りやめました");
            }
            return await RunForPhoneAsync(args, async () =>
            {
                var reply = await job.Running; // 順番が来たときには、もう終わっている
                if (reply.Status != 200)
                    return Done("元のままです"); // できていなかった
                if (Text(reply.Json, "undo") is not { Length: > 0 } label || !CanUndo || NextUndoLabel != label)
                    return Failed(Later);
                await UndoAsync();
                return Done(ForPhone(StatusText));
            });
        }
        if (!CanUndo)
            return Failed("元に戻せる操作がありません");
        if (NextUndoLabel != Text(args, "label"))
            return Failed(Later);
        return await RunForPhoneAsync(args, async () =>
        {
            if (!CanUndo || NextUndoLabel != Text(args, "label"))
                return Failed(Later); // 順番を待つ間に変わった
            await UndoAsync();
            return Done(ForPhone(StatusText));
        });
    }

    /// <summary>PC の画面向けの書き方を、スマホ向けに直す。</summary>
    private static string ForPhone(string text) => text.Replace("（Ctrl+Z で元に戻せます）", "", StringComparison.Ordinal);
}
