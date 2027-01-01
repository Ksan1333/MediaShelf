using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// 音声の画面の曲の一覧の選択（2026-12-23 ユーザー希望「音声ビュワー上でもドラッグ選択とかできたりしてほしい」）。
// 選び方は作品の一覧と同じ: 押す・Ctrl・Shift・囲む・Ctrl+A。
public sealed partial class WorkContentsViewModel
{
    private ContentNode? _anchor;

    /// <summary>一覧に見えている行（開いたフォルダーの中まで、上から）。</summary>
    public ObservableCollection<ContentNode> Rows { get; } = [];

    /// <summary>選べる項目（サムネイルの並びは 1 枚ずつ）を、上から。</summary>
    private IEnumerable<ContentNode> InOrder => Rows.Where(r => !r.IsHeading).SelectMany(r => r.IsGallery ? r.Images : (IEnumerable<ContentNode>)[r]);

    public IReadOnlyList<ContentNode> Selected => [.. InOrder.Where(n => n.IsSelected)];

    /// <summary>選んだ曲（フォルダーを選んでいれば、中の曲も）。</summary>
    internal IReadOnlyList<ContentNode> SelectedTracks =>
        [.. Selected.SelectMany(n => n.IsFolder ? n.Descendants().Where(d => d.IsAudio) : n.IsPlayable ? [n] : []).Distinct()];

    /// <summary>フォルダーを開いた・閉じた: その下の行だけを足す・外す。</summary>
    private void OnExpandedChanged(ContentNode folder)
    {
        var at = Tab == ContentTab.Folders ? Rows.IndexOf(folder) : -1;
        if (at < 0)
            return; // 閉じたフォルダーの中・曲だけを並べている
        while (at + 1 < Rows.Count && Rows[at + 1].Depth > folder.Depth)
        {
            foreach (var node in Rows[at + 1].IsGallery ? Rows[at + 1].Images : [Rows[at + 1]])
                node.IsSelected = false; // 見えないものは選んだままにしない
            Rows.RemoveAt(at + 1);
        }
        if (folder.IsExpanded)
            Insert(folder);

        void Insert(ContentNode parent)
        {
            foreach (var child in parent.Children)
            {
                child.IsFlat = false;
                Rows.Insert(++at, child);
                if (child.IsExpanded)
                    Insert(child);
            }
        }
    }

    /// <summary>押した。toggle は Ctrl、range は Shift。</summary>
    public void Pick(ContentNode node, bool toggle = false, bool range = false)
    {
        var order = InOrder.ToList();
        if (range && _anchor is { } anchor && order.IndexOf(anchor) is >= 0 and var from && order.IndexOf(node) is >= 0 and var to)
        {
            for (var i = 0; i < order.Count; i++)
                order[i].IsSelected = i >= Math.Min(from, to) && i <= Math.Max(from, to) || toggle && order[i].IsSelected;
        }
        else if (toggle)
        {
            node.IsSelected = !node.IsSelected;
            _anchor = node;
        }
        else
        {
            foreach (var each in order)
                each.IsSelected = ReferenceEquals(each, node);
            _anchor = node;
        }
        Focused = node;
        NotifySelection();
    }

    /// <summary>曲を選んでおく（ほかの版の曲なら、その版に切り替える）。</summary>
    internal void PickTrack(string path)
    {
        if (AllNodes.FirstOrDefault(n => n.IsAudio && string.Equals(PathOf(n), path, StringComparison.OrdinalIgnoreCase)) is not { } node)
            return;
        if (VersionOf(node) is { IsChosen: false } version)
            Choose(version);
        Pick(node);
    }

    /// <summary>見出しを押した: その下の曲やファイルをまとめて選ぶ。keep は Ctrl・Shift（前に選んだものを残す。もう全部選んであれば外す）。</summary>
    public void PickGroup(ContentNode heading, bool keep)
    {
        var group = GroupOf(heading);
        var chosen = !keep || group.Any(n => !n.IsSelected);
        foreach (var node in InOrder)
            node.IsSelected = group.Contains(node) ? chosen : keep && node.IsSelected;
        _anchor = group.FirstOrDefault();
        NotifySelection();
    }

    private List<ContentNode> GroupOf(ContentNode heading) =>
        [.. Rows.SkipWhile(r => !ReferenceEquals(r, heading)).Skip(1).TakeWhile(r => !r.IsHeading).SelectMany(r => r.IsGallery ? r.Images : (IEnumerable<ContentNode>)[r])];

    /// <summary>右クリック: 選んだものの上ならそのまま、ほかならそれだけを選ぶ。</summary>
    public void PickForMenu(ContentNode node)
    {
        if (node.IsHeading)
        {
            if (GroupOf(node).Any(n => !n.IsSelected))
                PickGroup(node, keep: false);
        }
        else if (!node.IsSelected)
            Pick(node);
    }

    /// <summary>囲んだ。keep は、囲む前に選んでいて残すもの（Ctrl・Shift のとき）。</summary>
    public void PickArea(IReadOnlySet<ContentNode> inside, IReadOnlySet<ContentNode> keep)
    {
        foreach (var node in InOrder)
            node.IsSelected = inside.Contains(node) || keep.Contains(node);
        NotifySelection();
    }

    public void PickAll()
    {
        foreach (var node in InOrder)
            node.IsSelected = true;
        NotifySelection();
    }

    public void ClearSelection()
    {
        foreach (var node in InOrder)
            node.IsSelected = false;
        _anchor = null;
        NotifySelection();
    }

    /// <summary>キーで動かす印の場所。</summary>
    [ObservableProperty]
    public partial ContentNode? Focused { get; private set; }

    /// <summary>↑↓: 前後の項目を選ぶ（extend は Shift）。</summary>
    public void Move(int delta, bool extend)
    {
        var order = InOrder.ToList();
        if (order.Count == 0)
            return;
        var from = Focused is null ? -1 : order.IndexOf(Focused);
        var to = from < 0 ? (delta > 0 ? 0 : order.Count - 1) : Math.Clamp(from + delta, 0, order.Count - 1);
        Pick(order[to], range: extend);
    }

    // ---- 右クリックの相手 ----

    private void NotifySelection()
    {
        foreach (var name in new[]
        {
            nameof(Selected), nameof(SelectionText), nameof(IsOneSelected), nameof(CanPlaySelected), nameof(PlaySelectedText), nameof(CanShowSelected), nameof(CanShowSelectedBeside),
            nameof(ShowBesideText), nameof(CanCopySelected), nameof(CanSeeWords), nameof(CanTranscribeSelected), nameof(TranscribeText), nameof(TranscribeEnglishText), nameof(CanChangeSelected), nameof(DeleteText),
            nameof(CanRenameSelected), nameof(CanMakeSelectedDefault), nameof(ChosenText), nameof(CanUseAsCover),
        })
            OnPropertyChanged(name);
    }

    private ContentNode? One => Selected is [var one] ? one : null;

    public bool IsOneSelected => One is not null;

    public string SelectionText => Selected switch { [] => "", [var one] => one.Name, var many => $"{many.Count:N0} 件を選択中" };

    /// <summary>曲の一覧の下の段の文。</summary>
    public string ChosenText => Selected switch
    {
        [] => "選ぶと、ここから削除できます",
        [{ IsFolder: true } folder] => $"「{folder.Name}」（{folder.Detail}）",
        [var one] => one.Name,
        var many => $"{many.Count:N0} 件を選択中",
    };

    public bool CanPlaySelected => SelectedTracks.Count > 0;

    public string PlaySelectedText => One is { IsFolder: true } ? "このフォルダーを再生" : Selected.Count > 1 ? $"選んだ {SelectedTracks.Count:N0} 曲を再生" : "ここから再生";

    public bool CanShowSelected => One is { IsPlayable: false } one && CanShow(one);

    public bool CanShowSelectedBeside => Selected.Count(n => !n.IsPlayable && CanShow(n)) is 1 or 2 && Selected.Count <= 2;

    public string ShowBesideText => Selected.Count == 2 ? "2 つを並べて表示" : "横に並べる";

    public bool CanSeeWords => One is { IsPlayable: true };

    public bool CanTranscribeSelected => SelectedTracks.Any(CanTranscribe);

    public string TranscribeText => SelectedTracks.Count > 1 ? $"文字に起こす（{SelectedTracks.Count(CanTranscribe):N0} 曲）" : "文字に起こす";

    public string TranscribeEnglishText => SelectedTracks.Count > 1 ? $"英語で文字に起こす（{SelectedTracks.Count(CanTranscribe):N0} 曲）" : "英語で文字に起こす";

    /// <summary>名前の変更・ごみ箱へ: ZIP の中のもの・保管フォルダーの作品は変えない。</summary>
    public bool CanChangeSelected => !Work.Work.IsKept && Selected.Count > 0 && Selected.All(n => PathOf(n) is not null);

    /// <summary>コピー: ZIP の中のものは、ファイルとしては置けない。</summary>
    public bool CanCopySelected => Selected.Any(n => PathOf(n) is not null);

    public bool CanRenameSelected => CanChangeSelected && One is { IsFolder: false };

    public string DeleteText => Selected.Count > 1 ? $"削除（ごみ箱へ、{Selected.Count:N0} 件）" : "削除（ごみ箱へ）";

    public bool CanMakeSelectedDefault => One is { CanMakeDefaultVariant: true };

    /// <summary>ディスクの上の場所（ZIP の中のものは null）。</summary>
    public static string? PathOf(ContentNode node)
    {
        if (node.Entry is { } entry)
            return entry.ZipEntry is null ? entry.FullPath : null;
        if (node.Descendants().FirstOrDefault(d => d.Entry is not null) is not { Entry: { ZipEntry: null } inside } below)
            return null;
        var path = inside.FullPath;
        for (var up = below.Depth - node.Depth; up > 0 && path is not null; up--)
            path = Path.GetDirectoryName(path);
        return path;
    }

    // ---- 右クリックの操作 ----

    /// <summary>ファイルの操作（"delete"・"rename"・"reveal"・"explorer"・"copy"・"copy-path"）をしてほしい。</summary>
    public event Action<string, IReadOnlyList<ContentNode>>? FileActionRequested;

    [RelayCommand]
    private void FileAction(string? action)
    {
        if (action is not null && Selected is { Count: > 0 } nodes)
            FileActionRequested?.Invoke(action, nodes);
    }

    [RelayCommand]
    private void PlaySelected()
    {
        if (One is { IsFolder: true } folder)
            PlayFolder(folder);
        else if (One is { IsPlayable: true } track)
            Play(track);
        else if (SelectedTracks is { Count: > 0 } tracks)
            PlayRequested?.Invoke([.. tracks.Select(Item)], 0, 0);
    }

    [RelayCommand]
    private Task ShowSelectedAsync() => ShowAsync(One);

    [RelayCommand]
    private async Task ShowSelectedBesideAsync()
    {
        switch (Selected)
        {
            case [var one]:
                await ShowBesideAsync(one);
                break;
            case [var left, var right]:
                await ShowPairAsync(left, right);
                break;
        }
    }

    [RelayCommand]
    private void MakeSelectedDefault() => SetDefaultVariant(One);
}
