using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Bundles;

namespace MediaShelf.App.ViewModels;

// ---- 自分で足した種類（足す・名前を変える・消す） ----
public sealed partial class LibrarySetupViewModel
{
    /// <summary>「種類を足す…」の横に並べる札。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupOwnKind> OwnKinds { get; private set; } = [];

    /// <summary>覚える Key。名前を変えても変わらない。</summary>
    private static string AddedKey(string id) => "own:" + id;

    private string AddedName(string id) => _choices.KindNames.GetValueOrDefault(id) ?? id;

    private void ShowOwnKinds() => OwnKinds = [.. _choices.AddedKinds.Select(id => new SetupOwnKind(AddedName(id), WaysOfOwn(AddedKey(id))))];

    /// <summary>自分で足した種類なら、名前を変えるボタンと消すボタン。</summary>
    private IReadOnlyList<SetupWay> WaysOfOwn(string key) => _choices.AddedKinds.FirstOrDefault(id => AddedKey(id) == key) is { } id
        ? [new SetupWay("名前を変える…", "入っている作品と分け方は、そのままです", () => RenameKind(id)), new SetupWay("消す…", "入っている作品は、おまかせの種類に戻ります", () => RemoveKind(id))] : [];

    [RelayCommand]
    private Task AddKindAsync() => AddKind() is null ? Task.CompletedTask : PlanAsync();

    /// <returns>足した種類の Key（やめたら null）。</returns>
    private string? AddKind()
    {
        return AskKindName("種類を足す", "この画面で使う種類の名前を入れてください。どんな作品でも入れられます。", "", "足す") is { } name ? AddKind(name) : null;
    }

    /// <summary>画面書き出し用: 名前を聞かずに足す。</summary>
    internal Task AddKindAsync(string name)
    {
        AddKind(name);
        return PlanAsync();
    }

    private string AddKind(string name)
    {
        var (id, names) = (name, new Dictionary<string, string>(_choices.KindNames));
        for (var i = 2; _choices.AddedKinds.Contains(id); i++)
            id = $"{name} {i}"; // 名前を変えた種類の、元の名前と同じ
        if (id != name)
            names[id] = name;
        Save(_choices with { AddedKinds = [.. _choices.AddedKinds, id], KindNames = names });
        return AddedKey(id);
    }

    private string? AskKindName(string heading, string message, string now, string confirm)
    {
        var names = (_kinds?.Kinds ?? []).Select(k => k.Name).Where(n => n != now).ToList();
        return _host.Dialogs.PromptText(heading, message, now, confirm, [],
                text => string.IsNullOrWhiteSpace(text) ? "名前を入れてください" : names.Contains(text.Trim(), StringComparer.CurrentCultureIgnoreCase) ? "同じ名前の種類があります" : null)?.Trim();
    }

    private void RenameKind(string id)
    {
        var now = AddedName(id);
        if (AskKindName("種類の名前を変える", $"「{now}」の新しい名前を入れてください。入っている作品と分け方は、そのままです。", now, "変える") is not { } name || name == now)
            return;
        Save(_choices with { KindNames = new Dictionary<string, string>(_choices.KindNames) { [id] = name } });
        _ = PlanAsync();
    }

    private void RemoveKind(string id)
    {
        var key = AddedKey(id);
        var count = _divided?.Kept.GetValueOrDefault(key)?.Count ?? 0;
        if (!_host.Dialogs.Confirm($"種類「{AddedName(id)}」を消しますか？", (count > 0 ? $"入っている {count:N0} 件は、おまかせの種類に戻ります。" : "") + "この種類で選んだ分け方も忘れます。作品のファイルは消えません。", [], "消す"))
            return;
        foreach (var rule in RulesOf(key))
        {
            Unask(key, rule.By);
            _stopped.Remove((key, rule.By));
            _failed.Remove((key, rule.By));
        }
        Save(_choices with
        {
            AddedKinds = [.. _choices.AddedKinds.Where(x => x != id)],
            KindNames = _choices.KindNames.Where(n => n.Key != id).ToDictionary(),
            Kinds = _choices.Kinds.Where(k => k.Value != key).ToDictionary(),
            Splits = _choices.Splits.Where(s => s.Key != key).ToDictionary(s => s.Key, s => (IReadOnlyList<SplitRule>)[.. s.Value.Select(r => r with { Goes = r.Goes.Where(g => g.Value != key).ToDictionary() })]),
            ShownKind = _choices.ShownKind == key ? null : _choices.ShownKind,
        });
        _ = PlanAsync();
    }
}
