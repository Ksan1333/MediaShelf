using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>ごみ箱の画面の 1 行。</summary>
public sealed record RecycledRow(RecycledItem Item, bool IsFolder)
{
    public string Name => Path.GetFileName(Item.OriginalPath);

    public string Folder => Path.GetDirectoryName(Item.OriginalPath) ?? "";

    public string Glyph => IsFolder ? "\uE8B7" : "\uE8A5";

    public string DeletedText => Item.DeletedUtc > DateTime.MinValue ? Item.DeletedUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture) : "";

    public string SizeText => MoveExecutor.FormatBytes(Item.Size);
}

/// <summary>ごみ箱の画面がすること。戻す・消すは、できたものと、できなかったものの理由（最初の 1 つ）を返す。</summary>
public sealed record RecycleBinActions(Func<IReadOnlyList<RecycledItem>> List, Func<IReadOnlyList<RecycledItem>, Task<(IReadOnlyList<RecycledItem> Done, string? Error)>> Restore,
    Func<IReadOnlyList<RecycledItem>, Task<(IReadOnlyList<RecycledItem> Done, string? Error)>> Purge);

/// <summary>
/// アプリの中で見るごみ箱（2026-12-17 ユーザー希望「エクスプローラーが立ち上がっちゃうので、アプリ内で完結してほしい」）。
/// Windows のごみ箱をそのまま見せ、選んだものを元の場所へ戻す・完全に消す・空にする。消すのは、同じ画面の中で確かめてから。
/// </summary>
public sealed partial class RecycleBinViewModel(RecycleBinActions actions) : ObservableObject
{
    private List<RecycledRow> _all = [];

    /// <summary>確かめている、消すもの。</summary>
    private IReadOnlyList<RecycledRow> _asking = [];

    /// <summary>出している行（新しく入れた順。検索で絞る）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyText))]
    public partial IReadOnlyList<RecycledRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    /// <summary>読んでいる・戻している・消している（ボタンは淡色）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyText), nameof(CanAct), nameof(CanEmpty))]
    public partial bool IsBusy { get; private set; } = true;

    /// <summary>選んでいる数。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct), nameof(Summary))]
    public partial int SelectedCount { get; set; }

    /// <summary>終わったことの知らせ（何かを選び直すまで出す）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    public partial string Message { get; private set; } = "";

    /// <summary>「完全に消しますか」の文（空なら確かめていない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsking), nameof(IsNotAsking))]
    public partial string Question { get; private set; } = "";

    public bool IsAsking => Question.Length > 0;

    public bool IsNotAsking => !IsAsking;

    public bool CanAct => !IsBusy && SelectedCount > 0;

    public bool CanEmpty => !IsBusy && _all.Count > 0;

    public string EmptyText => Rows.Count > 0 ? "" : IsBusy ? "読み込み中…" : _all.Count == 0 ? "ごみ箱は空です" : "見つかりません";

    /// <summary>下の段の左の文。</summary>
    public string Summary => Message.Length > 0 ? Message
        : SelectedCount > 0 ? $"{SelectedCount:N0} 件を選んでいます"
        : _all.Count > 0 ? $"{_all.Count:N0} 件・{MoveExecutor.FormatBytes(_all.Sum(r => r.Item.Size))}" : "";

    partial void OnQueryChanged(string value) => Show();

    partial void OnSelectedCountChanged(int value)
    {
        if (value > 0)
            Message = "";
    }

    /// <summary>ごみ箱を読む（眠っているドライブは起きるまで待つので、裏で）。</summary>
    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            _all = await Task.Run(() => actions.List().Select(i => new RecycledRow(i, Directory.Exists(i.DataPath))).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _all = []; // 読めなければ空で出す（閉じて開き直すと読み直す）
        }
        finally
        {
            IsBusy = false;
        }
        Show();
    }

    private void Show()
    {
        var text = Query.Trim();
        Rows = text.Length == 0 ? [.. _all] : [.. _all.Where(r => r.Item.OriginalPath.Contains(text, StringComparison.CurrentCultureIgnoreCase))];
        OnPropertyChanged(nameof(CanEmpty));
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>選んだものを元の場所へ戻す。</summary>
    [RelayCommand]
    private Task RestoreAsync(System.Collections.IList? selected) =>
        Selected(selected) is { Count: > 0 } rows && !IsBusy ? RunAsync(rows, actions.Restore, "元の場所へ戻しました") : Task.CompletedTask;

    /// <summary>選んだものを完全に消してよいか、確かめる。</summary>
    [RelayCommand]
    private void AskPurge(System.Collections.IList? selected)
    {
        if (!IsBusy)
            Ask(Selected(selected));
    }

    /// <summary>空にしてよいか、確かめる（検索で絞っていても、全部）。</summary>
    [RelayCommand]
    private void AskEmpty()
    {
        if (!IsBusy)
            Ask([.. _all]);
    }

    private static IReadOnlyList<RecycledRow> Selected(System.Collections.IList? selected) => [.. (selected ?? Array.Empty<object>()).OfType<RecycledRow>()];

    private void Ask(IReadOnlyList<RecycledRow> rows)
    {
        if (rows.Count == 0)
            return;
        _asking = rows;
        Question = (rows.Count == 1 ? $"「{ShellViewModel.UndoName(rows[0].Name)}」" : rows.Count == _all.Count ? $"ごみ箱の中の {rows.Count:N0} 件すべて" : $"{rows.Count:N0} 件")
            + $"（{MoveExecutor.FormatBytes(rows.Sum(r => r.Item.Size))}）を完全に消しますか？ 元に戻せません。";
    }

    [RelayCommand]
    private void CancelPurge() => (_asking, Question) = ([], "");

    [RelayCommand]
    private Task PurgeAsync()
    {
        var rows = _asking;
        CancelPurge();
        return rows.Count > 0 && !IsBusy ? RunAsync(rows, actions.Purge, "完全に消しました") : Task.CompletedTask;
    }

    private async Task RunAsync(IReadOnlyList<RecycledRow> rows, Func<IReadOnlyList<RecycledItem>, Task<(IReadOnlyList<RecycledItem> Done, string? Error)>> act, string done)
    {
        IsBusy = true;
        try
        {
            var (finished, error) = await act([.. rows.Select(r => r.Item)]);
            var gone = finished.ToHashSet();
            _all.RemoveAll(r => gone.Contains(r.Item));
            Show();
            var text = finished.Count == 0 ? "" : finished.Count == 1 ? $"「{ShellViewModel.UndoName(Path.GetFileName(finished[0].OriginalPath))}」を{done}" : $"{finished.Count:N0} 件を{done}";
            Message = error is null ? text : text.Length == 0 ? error : $"{text}。できなかったものがあります: {error}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
