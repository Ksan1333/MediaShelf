using System.Text.Json.Nodes;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.ViewModels;

// スマホ（MediaShelf Go）のコレクション（2026-12-20）: 見る・入れる・外す。鍵付きのものは、PC で鍵を開けている間も出さない。
public sealed partial class ShellViewModel
{
    /// <summary>1 つのコレクションの中身。Positions は手で並べた順（条件で作ったものは null）。</summary>
    private sealed record PhoneOpened(CollectionSummary Summary, IReadOnlyDictionary<string, int>? Positions, Func<WorkSummary, bool> Contains);

    private PhoneOpened? PhoneCollection(string id, Func<string, WorkSummary, bool> isInMedia)
    {
        if (_library.ListCollections().FirstOrDefault(c => c.Id == id && !c.IsLocked) is not { } one)
            return null;
        if (one.Rule is { } rule)
            return new(one, null, Recommender.Matcher(rule, isInMedia));
        var at = _library.ListCollectionItems(id).Where(i => i.WorkId is not null).ToDictionary(i => i.WorkId!, i => i.Position, StringComparer.Ordinal);
        return new(one, at, w => at.ContainsKey(w.Id));
    }

    private async Task<JsonObject> PhoneCollectionsAsync(bool hideR18)
    {
        var (works, matchers, isInMedia) = (_allWorks, PhoneMatchers(), MediaCheck());
        return await Task.Run(() =>
        {
            var shown = works.Where(w => IsForPhone(w, matchers, hideR18)).ToList();
            var items = new JsonArray();
            foreach (var one in _library.ListCollections().Where(c => !c.IsLocked))
            {
                if (PhoneCollection(one.Id, isInMedia) is not { } opened)
                    continue;
                var inside = shown.Where(opened.Contains).ToList();
                if (opened.Positions is { } at)
                    inside.Sort((a, b) => at[a.Id].CompareTo(at[b.Id]));
                var cover = CoverOf(one, inside);
                items.Add(new JsonObject
                {
                    ["id"] = one.Id, ["name"] = one.Name, ["rule"] = one.Rule is not null, ["count"] = inside.Count,
                    ["period"] = PeriodOf(one, inside), ["kinds"] = KindsOf(inside, 0),
                    ["cover"] = cover is null ? null : new JsonObject { ["id"] = cover.Id, ["kind"] = cover.Kind.ToString().ToLowerInvariant(), ["v"] = PhoneVersion(cover) },
                });
            }
            return new JsonObject { ["items"] = items };
        });
    }

    /// <summary>collection（ID）へ入れる。なければ name で新しく作る。</summary>
    private async Task<DeskReply> CollectForPhoneAsync(IReadOnlyList<WorkSummary> works, JsonObject args)
    {
        if (!CanCollect)
            return Failed("コレクションは、PC の設定で切ってあります");
        var (id, name) = (Text(args, "collection"), Text(args, "name").Trim());
        var made = id.Length == 0;
        if (made)
        {
            if (CheckCollectionName(name) is { } error)
                return Failed(error);
            id = await Task.Run(() => _library.CreateCollection(name));
        }
        else if (await Task.Run(() => PhoneCollection(id, MediaCheck())) is { Positions: not null } opened)
            name = opened.Summary.Name;
        else
            return Failed("コレクションが見つかりません（PC で消したか、鍵をかけたのかもしれません）");
        var added = await AddWorksAsync(id, name, [.. works.Select(RowFor)], made);
        return added > 0 ? Undoable($"{added:N0} 件を「{name}」に入れました") : Done($"もう「{name}」に入っています");
    }

    private async Task<DeskReply> UncollectForPhoneAsync(IReadOnlyList<WorkSummary> works, JsonObject args)
    {
        var id = Text(args, "collection");
        if (await Task.Run(() => PhoneCollection(id, MediaCheck())) is not { Positions: not null } opened)
            return Failed("コレクションが見つかりません（PC で消したか、鍵をかけたのかもしれません）");
        var ids = Ids(works);
        var items = await Task.Run(() => _library.ListCollectionItems(id).Where(i => i.WorkId is { } work && ids.Contains(work)).Select(i => i.Id).ToList());
        if (items.Count == 0)
            return Done($"「{opened.Summary.Name}」には入っていません");
        await RemoveItemsAsync(opened.Summary, items);
        return Undoable($"{items.Count:N0} 件を「{opened.Summary.Name}」から外しました");
    }
}
