using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// 走査のときの自動タグ（v0.40.0。2026-10-30 ユーザー決定: 走査のときに自動で付ける。手で外したものは再び付けない）。
// 付け方は AutoTags、覚え方は CatalogStore.ApplyAutoTags。ここは設定の切り替えと、走査以外で付けるきっかけ（起動時・設定を入れたとき）。
public sealed partial class ShellViewModel
{
    /// <summary>設定を読み終えたあとの切り替え（ユーザーが入れたとき）だけ、すぐ付ける。</summary>
    private bool _autoTagsReady;

    /// <summary>設定「走査のときに自動でタグを付ける」。</summary>
    [ObservableProperty]
    public partial bool AutoTagging { get; set; }

    partial void OnAutoTaggingChanged(bool value)
    {
        if (_library is not null) // 表示だけのテストでは null
            _library.AutoTagging = value;
        SaveSettings();
        if (value && _autoTagsReady)
            _ = ApplyAutoTagsAsync();
    }

    /// <summary>
    /// 今の作品に自動のタグを付ける（起動したとき・設定を入れたとき。走査のたびには LibraryService が付ける）。
    /// 一度付けた名前は付け直さないので、何度呼んでもよい。付けたものがあれば一覧を読み直す。
    /// </summary>
    public async Task ApplyAutoTagsAsync()
    {
        if (!AutoTagging || IsScanning)
            return;
        // v1.14.1: 読み込み済みの一覧を使う（24 万件を DB から読み直すと 7 秒かかっていた）。まだ読んでいなければ DB から
        var works = _allWorks;
        var directory = _dataDirectory;
        var added = await Task.Run(() => works.Count == 0 ? _library.ApplyAutoTags()
            : directory is { Length: > 0 } ? ApplyAutoTagsToChanged(works, directory) : _library.ApplyAutoTags(works));
        if (added == 0)
            return;
        await ReloadAsync();
        StatusText = $"自動のタグを {added:N0} 件付けました（設定の「タグ」で切れます）";
    }

    /// <summary>
    /// 前に当てたあと規則が読む値が変わった作品・新しい作品にだけ、自動のタグを当てる（2026-11-19。AutoTagState）。
    /// 当て終えたら今の作品の指紋を残す（失敗したら残さず、次の起動でまた当てる）。
    /// </summary>
    private int ApplyAutoTagsToChanged(IReadOnlyList<WorkSummary> works, string directory)
    {
        var done = AutoTagState.Read(directory);
        var prints = new HashSet<ulong>(works.Count);
        var changed = new List<WorkSummary>();
        foreach (var work in works)
        {
            var print = AutoTagState.Fingerprint(work);
            prints.Add(print);
            if (done is null || !done.Contains(print))
                changed.Add(work);
        }
        var added = changed.Count == 0 ? 0 : _library.ApplyAutoTags(changed);
        if (done is null || changed.Count > 0 || done.Count != prints.Count)
            AutoTagState.Write(directory, prints);
        return added;
    }
}
