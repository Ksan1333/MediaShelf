using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>コレクションの一覧のカード。</summary>
/// <param name="Name">鍵がかかっていて、名前を伏せる設定なら「鍵付きのコレクション」。</param>
/// <param name="Row">表紙の作品（なければ null）。</param>
/// <param name="Detail">「93 件 ・ 2024/7/12 〜 7/15」。</param>
/// <param name="Kinds">「写真 86・動画 4・書類 3」。</param>
public sealed record CollectionCard(string Id, string Name, WorkRow? Row, string Detail, string Kinds, bool IsRule, bool HasLock, bool IsLocked)
{
    public bool IsOpened => HasLock && !IsLocked;
    public bool IsPlain => !HasLock;
    /// <summary>絵の真ん中に出す印（鍵・空のとき）。</summary>
    public string Glyph => IsLocked ? "\uE72E" : "\uE81E";
    public string Badge => IsOpened ? "鍵を開けています" : IsRule ? "条件で作成" : "";
    public bool HasBadge => Badge.Length > 0;
    /// <summary>並べ替えに使う、件数と、中のいちばん新しい日付（鍵がかかっていれば空）。</summary>
    public int Count { get; init; }
    public DateOnly? Latest { get; init; }
}

// コレクション（docs/design/features/collections.md）。一覧（カード）・作る・入れる・鍵。1 つの中身の画面は ShellViewModel.CollectionView.cs。
public partial class ShellViewModel
{
    public const string CollectionsLabel = "コレクション";

    public bool IsCollectionsPage => SelectedNav?.IsCollections == true;

    public ObservableCollection<CollectionCard> Collections { get; } = [];

    /// <summary>読み終えるまで（テスト・見本の絵）。</summary>
    internal Task CollectionsLoading { get; private set; } = Task.CompletedTask;

    /// <summary>真ん中に出す文（カードがあれば空）。</summary>
    [ObservableProperty]
    public partial string CollectionsMessage { get; private set; } = "";

    /// <summary>右クリックに「コレクションに入れる…」を出すか。</summary>
    public bool CanCollect => IsFeatureOn(Feature.Collections);

    private int _collectionsVersion;

    /// <summary>一覧を読み直す（見ていなければ何もしない）。</summary>
    private void RefreshCollections()
    {
        ReadPlaceNames();
        if (IsCollectionsPage)
            CollectionsLoading = LoadCollectionsAsync();
        else if (IsCollectionView)
            CollectionsLoading = LoadCollectionViewAsync();
    }

    private async Task LoadCollectionsAsync()
    {
        var version = ++_collectionsVersion;
        if (!_worksRead)
        {
            CollectionsMessage = "ライブラリを読み込んでいます…";
            return; // 読み終えたら、もう一度呼ばれる
        }
        if (Collections.Count == 0)
            CollectionsMessage = "読み込んでいます…";
        var (works, isInMedia, hide) = (_allWorks, MediaCheck(), HideLockedNames);
        try
        {
            var cards = await Task.Run(() => ReadCollectionCards(works, isInMedia, hide));
            if (version != _collectionsVersion)
                return;
            var next = SortCollections(cards.Select(c => c.Card with { Row = c.Cover is null ? null : RowFor(c.Cover) }).ToList());
            for (var i = 0; i < next.Count; i++)
            {
                if (i == Collections.Count)
                    Collections.Add(next[i]);
                else if (Collections[i] != next[i])
                    Collections[i] = next[i];
            }
            while (Collections.Count > next.Count)
                Collections.RemoveAt(Collections.Count - 1);
            CollectionsMessage = next.Count > 0 ? "" : "まだありません。「新しいコレクション」で作るか、作品の右クリック「コレクションに入れる…」で作れます。";
        }
        catch (DbException ex)
        {
            if (version == _collectionsVersion)
                CollectionsMessage = $"コレクションを読めませんでした: {ex.Message}";
        }
    }

    /// <summary>メディアの Id と作品 → そのメディアの作品か（裏で使えるよう、今の定義を受け取っておく）。</summary>
    private Func<string, WorkSummary, bool> MediaCheck()
    {
        var matchers = _matchers.ToDictionary(m => m.Media.Id, StringComparer.Ordinal);
        return (id, work) => matchers.TryGetValue(id, out var matcher) && matcher.Contains(work);
    }

    /// <summary>カードの中身（裏で）。works は鍵の作品を外した一覧なので、ほかの鍵付きのコレクションに入っている作品は数にも入らない。</summary>
    private List<(CollectionCard Card, WorkSummary? Cover)> ReadCollectionCards(IReadOnlyList<WorkSummary> works, Func<string, WorkSummary, bool> isInMedia, bool hideNames)
    {
        var list = _library.ListCollections();
        if (list.Count == 0)
            return [];
        var opened = _library.OpenedLocks;
        var items = _library.ListCollectionItems().ToLookup(i => i.CollectionId, StringComparer.Ordinal);
        var wanted = items.SelectMany(g => g).Select(i => i.WorkId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var byId = works.Where(w => wanted.Contains(w.Id)).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var cards = new List<(CollectionCard, WorkSummary?)>();
        foreach (var one in list)
        {
            if (one.IsLocked && !opened.Contains(one.Id))
            {
                cards.Add((new(one.Id, hideNames ? LockedName : one.Name, null, "PIN を入れると開きます", "", false, true, true), null));
                continue;
            }
            List<WorkSummary> found;
            if (one.Rule is { } rule)
            {
                var matches = Recommender.Matcher(rule, isInMedia);
                found = [.. works.Where(matches)];
            }
            else
                found = [.. items[one.Id].Where(i => i.WorkId is not null).Select(i => byId.GetValueOrDefault(i.WorkId!)).OfType<WorkSummary>()];
            var outside = items[one.Id].Count(i => i.WorkId is null);
            cards.Add((new(one.Id, one.Name, null, DetailOf(one, found, outside), KindsOf(found, outside), one.Rule is not null, one.IsLocked, false)
                { Count = found.Count + outside, Latest = one.To ?? (found.Count > 0 ? found.Max(WorkDates.Of) : null) }, CoverOf(one, found)));
        }
        return cards;
    }

    internal const string LockedName = "鍵付きのコレクション";

    /// <summary>表紙：選んだ作品、なければ絵のある最初の作品。</summary>
    private static WorkSummary? CoverOf(CollectionSummary one, IReadOnlyList<WorkSummary> works) =>
        works.FirstOrDefault(w => w.Id == one.Cover) ?? works.FirstOrDefault(w => w.ThumbnailPath is not null)
            ?? works.FirstOrDefault(w => w.Kind == MediaKind.Image) ?? works.FirstOrDefault();

    private static string DetailOf(CollectionSummary one, IReadOnlyList<WorkSummary> works, int outside)
    {
        var count = $"{works.Count + outside:N0} 件";
        return PeriodOf(one, works) is { } period ? $"{count} ・ {period}" : count;
    }

    /// <summary>期間：書いたもの、なければ中の作品の日付の初めと終わり。</summary>
    private static string? PeriodOf(CollectionSummary one, IReadOnlyList<WorkSummary> works)
    {
        var (from, to) = (one.From, one.To);
        if (from is null && to is null && works.Count > 0)
        {
            var days = works.Select(WorkDates.Of).ToList();
            (from, to) = (days.Min(), days.Max());
        }
        return (from, to) switch
        {
            (null, null) => null,
            ({ } a, null) => $"{a:yyyy/M/d} 〜",
            (null, { } b) => $"〜 {b:yyyy/M/d}",
            ({ } a, { } b) when a == b => $"{a:yyyy/M/d}",
            ({ } a, { } b) => a.Year == b.Year ? $"{a:yyyy/M/d} 〜 {b:M/d}" : $"{a:yyyy/M/d} 〜 {b:yyyy/M/d}",
        };
    }

    /// <summary>種類の内訳（多い順）。</summary>
    private static string KindsOf(IReadOnlyList<WorkSummary> works, int outside)
    {
        var parts = works.GroupBy(w => w.Kind).OrderByDescending(g => g.Count()).Select(g => $"{KindLabels.For(g.Key)} {g.Count():N0}");
        return string.Join("・", outside > 0 ? parts.Append($"ライブラリの外 {outside:N0}") : parts);
    }

    /// <summary>画面書き出し用: 表紙を先に読む。</summary>
    internal void LoadCollectionThumbnails() => LoadThumbnailsNow([.. Collections.Select(c => c.Row).OfType<WorkRow>()]);

    // ---- 作る・直す・消す ----

    private static string? CheckCollectionName(string name) =>
        string.IsNullOrWhiteSpace(name) ? "名前を入れてください" : name.Trim().Length > 100 ? "100 文字までにしてください" : null;

    /// <summary>「新しいコレクション」: 名前だけ聞いて作り、すぐ開く。</summary>
    [RelayCommand]
    private async Task NewCollectionAsync()
    {
        if (_dialogs.PromptText("新しいコレクション", "名前を付けます。作品は、あとから右クリックの「コレクションに入れる…」で入れます。", "", "作る", [], CheckCollectionName) is not { } name)
            return;
        var id = await Task.Run(() => _library.CreateCollection(name.Trim()));
        OpenCollection(id, name.Trim());
        StatusText = $"コレクション「{name.Trim()}」を作りました";
    }

    /// <summary>「条件で作る…」: 条件を保存する。中身は、開くたびに選び直す。</summary>
    [RelayCommand]
    private async Task NewRuleCollectionAsync()
    {
        if (await AskRuleAsync("条件で作る", "", null) is not { } made)
            return;
        var id = await Task.Run(() => _library.CreateCollection(made.Name, made.Rule));
        OpenCollection(id, made.Name);
        StatusText = $"コレクション「{made.Name}」を作りました。条件に合う作品が増えると、自動で入ります";
    }

    private async Task<(string Name, CollectionRule Rule)?> AskRuleAsync(string heading, string name, CollectionRule? rule)
    {
        var (works, isInMedia) = (_allWorks, MediaCheck());
        var authors = await Task.Run(() => AllAuthorNames(works));
        return _dialogs.EditCollectionRule(new(heading, name, rule, [.. _media.Where(m => !m.Hidden).Select(m => (m.Id, m.Name))],
            [.. TagItems.Select(t => t.Name)], authors, one => works.Count(Recommender.Matcher(one, isInMedia)), CheckCollectionName));
    }

    private static IReadOnlyList<string> AllAuthorNames(IReadOnlyList<WorkSummary> works) =>
        [.. works.Select(w => AuthorFolders.Find(w.SourcePath)?.Name ?? w.FirstFact(NameFields.Author) ?? w.FirstFact(NameFields.Circle)).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCulture).Take(2_000)];

    /// <summary>カード・見出しの「…」: 名前を変える。</summary>
    [RelayCommand]
    private async Task RenameCollectionAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { } one
            || _dialogs.PromptText("コレクションの名前を変える", "", one.Name, "変える", [], CheckCollectionName) is not { } name || name.Trim() == one.Name)
            return;
        await ChangeCollectionAsync(one, one with { Name = name.Trim() }, $"名前を「{name.Trim()}」にしました");
    }

    [RelayCommand]
    private async Task EditCollectionDescriptionAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { } one
            || _dialogs.PromptLines("コレクションの説明", "名前の下に出します。", one.Description, "保存", [], _ => null) is not { } text || text.Trim() == one.Description)
            return;
        await ChangeCollectionAsync(one, one with { Description = text.Trim() }, "説明を変えました");
    }

    /// <summary>期間（「2024/7/12 - 2024/7/15」。空なら、中の作品の日付から出す）。</summary>
    [RelayCommand]
    private async Task EditCollectionPeriodAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { } one)
            return;
        var now = (one.From, one.To) is (null, null) ? "" : $"{one.From:yyyy/M/d} - {one.To:yyyy/M/d}";
        if (_dialogs.PromptText("コレクションの期間", "「2024/7/12 - 2024/7/15」のように書きます。空にすると、中の作品の日付から出します。", now, "保存", [],
                text => TryPeriod(text, out _) ? null : "「2024/7/12 - 2024/7/15」のように書いてください") is not { } typed || !TryPeriod(typed, out var period))
            return;
        await ChangeCollectionAsync(one, one with { From = period.From, To = period.To }, "期間を変えました");
    }

    internal static bool TryPeriod(string text, out (DateOnly? From, DateOnly? To) period)
    {
        period = default;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        var parts = text.Split(['-', '〜', '~', '–'], StringSplitOptions.TrimEntries);
        if (parts.Length > 2)
            return false;
        var days = new DateOnly?[2];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0)
                continue;
            if (!DateOnly.TryParseExact(parts[i], ["yyyy/M/d", "yyyy.M.d", "yyyy年M月d日"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
                return false;
            days[i] = day;
        }
        period = parts.Length == 1 ? (days[0], days[0]) : (days[0], days[1]);
        return period.From is null || period.To is null || period.From <= period.To;
    }

    [RelayCommand]
    private async Task EditCollectionRuleAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { Rule: { } rule } one || await AskRuleAsync("条件を変える", one.Name, rule) is not { } made)
            return;
        await ChangeCollectionAsync(one, one with { Name = made.Name, Rule = made.Rule }, "条件を変えました");
    }

    /// <summary>コレクションの中身を書き換える（Ctrl+Z で戻せる）。</summary>
    private async Task ChangeCollectionAsync(CollectionSummary from, CollectionSummary to, string done)
    {
        await Task.Run(() => _library.UpdateCollection(to));
        PushUndo(new UndoStep($"コレクション「{from.Name}」の変更", $"コレクション「{from.Name}」を元に戻しました", async () =>
        {
            await Task.Run(() => _library.UpdateCollection(from));
            await AfterCollectionChangeAsync(from);
            return null;
        }));
        await AfterCollectionChangeAsync(to);
        StatusText = done + "。Ctrl+Z で元に戻せます";
    }

    /// <summary>鍵のかかった条件を変えると、隠す作品も変わる。</summary>
    private async Task AfterCollectionChangeAsync(CollectionSummary changed)
    {
        if (changed is { IsLocked: true, Rule: not null })
            await ApplyLocksAsync();
        RefreshCollectionsEverywhere();
    }

    [RelayCommand]
    private async Task DeleteCollectionAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { } one)
            return;
        var backup = await Task.Run(() => _library.DeleteCollection(one.Id));
        if (IsCollectionView)
            CloseCollectionView();
        if (one.IsLocked)
            await ApplyLocksAsync();
        RefreshCollectionsEverywhere();
        if (backup is null)
            return;
        PushUndo(new UndoStep($"コレクション「{one.Name}」を消す", $"コレクション「{one.Name}」を元に戻しました", async () =>
        {
            await Task.Run(() => _library.RestoreCollection(backup));
            if (one.IsLocked)
                await ApplyLocksAsync();
            RefreshCollectionsEverywhere();
            return null;
        }));
        StatusText = $"コレクション「{one.Name}」を消しました（中の作品とファイルはそのままです）。Ctrl+Z で元に戻せます";
    }

    /// <summary>そのコレクションを読む。鍵がかかったままなら、先に PIN を聞く。</summary>
    private async Task<CollectionSummary?> ReadOpenCollectionAsync(string? id)
    {
        id ??= OpenCollectionId;
        if (id is null || await Task.Run(() => _library.ListCollections().FirstOrDefault(c => c.Id == id)) is not { } one)
            return null;
        return !one.IsLocked || _library.OpenedLocks.Contains(one.Id) || await AskPinAsync(one) ? one : null;
    }

    /// <summary>分けた窓の一覧も読み直す。</summary>
    private void RefreshCollectionsEverywhere()
    {
        foreach (var shell in Group?.Shells ?? [this])
            shell.RefreshCollections();
    }

    // ---- 入れる ----

    /// <summary>右クリック「コレクションに入れる…」（row が null なら、選んでいる作品か見ている作品）。</summary>
    [RelayCommand]
    private async Task AddToCollectionAsync(WorkRow? row)
    {
        var targets = row is not null ? IsFolderMode && IsLoose(row.Work) ? DiskTargets(row) : TargetsOf(row)
            : IsMediaListVisible && !IsGalleryActive ? ActionTargets is { Count: > 0 } viewed ? viewed : LooseTargets
            : TargetsOf(null);
        await AddToCollectionAsync(targets);
    }

    /// <summary>サイドバーの「コレクション」へドラッグした。</summary>
    [RelayCommand]
    private Task CollectRowsAsync(IReadOnlyList<WorkRow>? rows) => AddToCollectionAsync(rows ?? []);

    private async Task AddToCollectionAsync(IReadOnlyList<WorkRow> targets)
    {
        if (targets.Count == 0 || !CanCollect)
            return;
        var (list, opened) = await Task.Run(() => (_library.ListCollections(), _library.OpenedLocks));
        var choices = list.Where(c => c.Rule is null && (!c.IsLocked || opened.Contains(c.Id))).OrderByDescending(c => c.UsedUtc).ToList();
        var what = targets.Count == 1 ? $"「{targets[0].DisplayName}」" : $"{targets.Count:N0} 件";
        if (_dialogs.PickCollection($"{what}をコレクションに入れる", [.. choices.Select(c => (c.Id, c.Name, $"{c.Count:N0} 件"))], CheckCollectionName) is not { } picked)
            return;
        var id = picked.Id ?? await Task.Run(() => _library.CreateCollection(picked.Name));
        await AddWorksAsync(id, picked.Name, targets, made: picked.Id is null);
    }

    /// <summary>作品（とライブラリの外のファイル）を入れる。入れた分だけを Ctrl+Z で外せる。</summary>
    internal async Task<int> AddWorksAsync(string id, string name, IReadOnlyList<WorkRow> targets, bool made = false)
    {
        // フォルダー画面の行は、ライブラリの作品ならそちらで入れる（動かしても付いていく）
        var rows = targets.Select(t => IsLoose(t.Work) ? LibraryRowOf(t) ?? t : t).ToList();
        var works = rows.Where(r => !IsLoose(r.Work)).Select(r => r.Work.Id).Distinct(StringComparer.Ordinal).ToList();
        var files = rows.Where(r => IsLoose(r.Work)).Select(r => r.Work.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var added = await Task.Run(() =>
        {
            var before = _library.ListCollectionItems(id).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            _library.AddToCollection(id, works);
            _library.AddFilesToCollection(id, files);
            return _library.ListCollectionItems(id).Select(i => i.Id).Where(i => !before.Contains(i)).ToList();
        });
        if (added.Count > 0)
            await AfterItemsChangedAsync(id);
        else
            RefreshCollectionsEverywhere();
        if (added.Count == 0 && !made)
        {
            StatusText = $"もう「{name}」に入っています";
            return 0;
        }
        PushUndo(new UndoStep($"「{name}」に入れる", $"「{name}」から外しました", async () =>
        {
            await Task.Run(() =>
            {
                _library.RemoveFromCollection(added);
                if (made)
                    _library.DeleteCollection(id);
            });
            await AfterItemsChangedAsync(id);
            return null;
        }));
        var already = works.Count + files.Count - added.Count;
        StatusText = $"{added.Count:N0} 件を「{name}」に入れました{(already > 0 ? $"（{already:N0} 件は、もう入っています）" : "")}。Ctrl+Z で元に戻せます";
        return added.Count;
    }

    /// <summary>中身が変わった: 鍵付きなら、隠す作品も合わせる。</summary>
    private async Task AfterItemsChangedAsync(string id)
    {
        if (await Task.Run(() => _library.ListCollections().FirstOrDefault(c => c.Id == id)) is { IsLocked: true })
            await ApplyLocksAsync();
        RefreshCollectionsEverywhere();
    }

    // ---- 並べる ----

    /// <summary>一覧のカードを、before の前へ動かす（null なら最後へ）。</summary>
    public async Task MoveCollectionAsync(CollectionCard card, CollectionCard? before)
    {
        if (card == before)
            return;
        var ids = Collections.Select(c => c.Id).Where(i => i != card.Id).ToList();
        ids.Insert(before is null || ids.IndexOf(before.Id) is not (var at and >= 0) ? ids.Count : at, card.Id);
        await Task.Run(() => _library.ReorderCollections(ids));
        RefreshCollectionsEverywhere();
    }
}
