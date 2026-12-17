using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>メディアの定義・フォルダーの設定と形式・年齢区分・名前の読み取りの設定。</summary>
public sealed partial class LibraryService
{
    // ---- メディアの定義（v0.54.0） ----

    public IReadOnlyList<MediaDefinition> GetMediaDefinitions() => store.GetMediaDefinitions();

    public void UpdateMediaDefinition(string id, string name, string icon, bool hidden) => store.UpdateMediaDefinition(id, name, icon, hidden);

    public void SetMediaOrder(IReadOnlyList<string> ids) => store.SetMediaOrder(ids);

    public MediaDefinition AddMediaDefinition(string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false, IReadOnlyList<MediaFolder>? excludedFolders = null) =>
        store.AddMediaDefinition(name, icon, openAs, extensions, folders, grouping, readAiPrompt, excludedFolders);

    /// <summary>excludedFolders（除外するフォルダー）が null なら今のまま。</summary>
    public void SaveMediaDefinition(string id, string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false, IReadOnlyList<MediaFolder>? excludedFolders = null) =>
        store.SaveMediaDefinition(id, name, icon, openAs, extensions, folders, grouping, readAiPrompt, excludedFolders);

    public bool DeleteMediaDefinition(string id) => store.DeleteMediaDefinition(id);

    /// <summary>メディアの「巻を 1 つの zip にまとめる」（2026-12-01。ADR 0015）。</summary>
    public void SetMediaMergeVolumes(string id, bool on) => store.SetMediaMergeVolumes(id, on);

    /// <summary>
    /// zip を入れたメディアに rar・7z、cbz を入れたメディアに cbr・cb7 を足す（2026-11-28。ADR 0009。起動のときに一度だけ。
    /// <see cref="MediaExtensions.WithArchiveFormats"/>）。対象フォルダーには触れない。足したメディアの数を返す。
    /// </summary>
    public int AddArchiveFormatsToMedia()
    {
        var count = 0;
        foreach (var media in store.GetMediaDefinitions())
        {
            var extensions = MediaExtensions.WithArchiveFormats(media.Extensions);
            if (ReferenceEquals(extensions, media.Extensions))
                continue;
            store.SetMediaExtensions(media.Id, extensions);
            count++;
        }
        return count;
    }

    // ---- フォルダー設定・年齢区分（§5.1 / §5.9） ----

    public FolderPolicyResolver GetFolderPolicies() => new(store.GetFolderSettings());

    /// <summary>形式・音楽フォルダーを付けたあと、まだ走査し終えていないルートの ID（v0.52.0）。</summary>
    public IReadOnlyList<string> GetRootsNeedingRescan() => store.GetRootsScannedBeforeFormatChange();

    /// <summary>フォルダーに設定を付ける（null の項目は親から受け継ぐ）。</summary>
    public void SetFolderSetting(FolderSetting setting) => store.SetFolderSetting(setting);

    /// <summary>作品に年齢区分を直接付ける。null ならフォルダーの既定に戻す。</summary>
    public void SetWorkAgeRating(WorkSummary work, AgeRating? rating) => store.SetAgeRatingManually(work.Id, rating);

    /// <summary>複数の作品の年齢区分をまとめて変える（null はフォルダーの既定に戻す）。</summary>
    public void SetWorkAgeRatings(IReadOnlyCollection<WorkSummary> works, AgeRating? rating) =>
        store.SetAgeRatingManually(works.Select(w => w.Id).ToList(), rating);

    /// <summary>保管フォルダーの作品なら、変更できない理由。DB の今の設定で判定する（一覧を読んだ後に変わっても見逃さない）。</summary>
    public string? KeptReason(WorkSummary work)
    {
        var policy = GetFolderPolicies().Resolve(work.RootId, work.SourcePath);
        if (policy.Handling != FolderHandling.Keep)
            return null;
        var from = string.IsNullOrEmpty(policy.HandlingFrom) ? "ルート" : $"「{policy.HandlingFrom}」";
        return $"保管フォルダーの作品は変更しません（{from}が保管に設定されています）";
    }

    /// <summary>
    /// 名前に品番（ABC-123 など）がある作品のタイトルを、今の読み取りの規則で読み直す（v1.14.1。それまでは品番をタイトルから外していた）。
    /// ディスクは走査せず DB のパスから読む。手で決めたタイトル・ZIP の中から読んだタイトル（ZIP は除く）・束は変えない。置き換えた数を返す。
    /// </summary>
    public int RefreshProductCodeTitles()
    {
        var parser = CreateNameParser();
        var titles = store.ListWorks(null)
            .Where(w => w.Unit is WorkUnit.File or WorkUnit.Folder
                && !(w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Archive)
                && NameParser.HasProductCode(Path.GetFileName(w.SourcePath)))
            .Select(w => (w.Id, Title: parser.Parse(w.SourcePath, w.Unit).Title))
            .ToList();
        return store.UpdateTitlesUnlessLocked(titles);
    }

    /// <summary>DB のパターン設定（無効にした組み込み・ユーザー定義）からパーサーを作る。</summary>
    private NameParser CreateNameParser()
    {
        var (disabled, user) = store.GetNamingPatterns();
        return new NameParser(disabled, user.Select(p => new UserPattern(p.Id, p.Name, p.Regex, p.Enabled)));
    }

    public void SetPatternEnabled(string patternId, bool enabled) => store.SetBuiltinPatternEnabled(patternId, enabled);

    /// <summary>ユーザー定義パターンを登録する。正規表現が不正ならエラー文を返す。</summary>
    public string? AddUserPattern(string name, string regex)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "名前を入力してください";
        if (!NameParser.TryCompile(regex, out _, out var error))
            return "正規表現が不正です: " + error;
        store.AddUserPattern(name.Trim(), regex);
        return null;
    }

    // ---- フォルダーの形式（v0.44.0。2026-10-30 ユーザー決定: フォルダーに「形式」を選ぶ。自分で名前の型を書いて作れる） ----

    /// <summary>選べる形式（用意した形式 → 自分で作った形式）。</summary>
    public IReadOnlyList<FolderFormat> GetFolderFormats() => [.. FolderFormats.BuiltIn, .. store.GetFolderFormats()];

    /// <summary>形式を作る。名前と名前の型（1 行に 1 つ）を確かめ、使えなければ理由を返す。</summary>
    public (FolderFormat? Format, string? Error) AddFolderFormat(string name, IReadOnlyList<string> templates)
    {
        name = name.Trim();
        var lines = templates.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct().ToList();
        if (name.Length == 0)
            return (null, "形式の名前を入力してください");
        if (GetFolderFormats().Any(f => string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            return (null, $"「{name}」という形式はもうあります");
        if (lines.Count == 0)
            return (null, "名前の型を入力してください");
        if (lines.Select(FolderFormats.Validate).FirstOrDefault(e => e is not null) is { } error)
            return (null, error);
        return (store.AddFolderFormat(name, lines), null);
    }

    /// <summary>自分で作った形式を消す（付けていたフォルダーは形式なしに戻る。次の走査でふだんの判定になる）。</summary>
    public void DeleteFolderFormat(FolderFormat format)
    {
        if (!format.IsBuiltIn)
            store.DeleteFolderFormat(format.Id);
    }

    /// <summary>走査で使う、フォルダーごとの形式の名前の型（形式がない・消えた形式なら null）。</summary>
    private Func<string, IReadOnlyList<Regex>?> FormatTemplates(string rootId, FolderPolicyResolver policies)
    {
        var compiled = GetFolderFormats().ToDictionary(f => f.Id,
            f => (IReadOnlyList<Regex>)f.Templates.Select(FolderFormats.Compile).OfType<Regex>().ToList());
        return path => policies.Resolve(rootId, path).FormatId is { } id && compiled.TryGetValue(id, out var templates) && templates.Count > 0
            ? templates
            : null;
    }
}
