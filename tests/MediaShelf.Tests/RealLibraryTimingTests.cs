using System.Diagnostics;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using Xunit.Abstractions;

namespace MediaShelf.Tests;

/// <summary>環境変数 MEDIASHELF_REAL_DATA（library.db と settings.json の写しがあるフォルダー）があるときだけ動く。</summary>
public sealed class RealDataFactAttribute : FactAttribute
{
    public RealDataFactAttribute()
    {
        if (RealLibraryTimingTests.DataDirectory is null)
            Skip = "MEDIASHELF_REAL_DATA を設定したときだけ動く（自分のライブラリの写しで時間を測る）";
    }
}

/// <summary>
/// v1.14.1（2026-11-11 ユーザー指摘「ライブラリを開いたときとかも重い」）: 自分のライブラリの写しで、起動時の読み込みと画面の切り替えの時間を測る。
/// 写しのフォルダーの中身は変えてよい（テストのたびに写し直す前提）。結果は出力にだけ書く（目安で失敗にしない）。
/// </summary>
public sealed class RealLibraryTimingTests(ITestOutputHelper output)
{
    public static string? DataDirectory =>
        Environment.GetEnvironmentVariable("MEDIASHELF_REAL_DATA") is { Length: > 0 } dir && Directory.Exists(dir) ? dir : null;

    private T Measure<T>(string label, Func<T> action)
    {
        var watch = Stopwatch.StartNew();
        var result = action();
        output.WriteLine($"{label}: {watch.ElapsedMilliseconds:N0} ms");
        return result;
    }

    private void Measure(string label, Action action) => Measure(label, () => { action(); return 0; });

    private async Task MeasureAsync(string label, Func<Task> action)
    {
        var watch = Stopwatch.StartNew();
        await action();
        output.WriteLine($"{label}: {watch.ElapsedMilliseconds:N0} ms");
    }

    [RealDataFact]
    public void OpenLibrary_Timings() => UiThread.Run(async () =>
    {
        var dir = DataDirectory!;
        var library = Measure("DB を開く（移行の確認）", () => AppComposition.CreateLibrary(dir));
        Measure("GetRoots", library.GetRoots);
        var store = new MediaShelf.Data.CatalogStore(new MediaShelf.Data.CatalogDatabase(Path.Combine(dir, "library.db")));
        var raw = Measure("  store.ListWorks（並べ替え込み）", () => store.ListWorks());
        var shuffled = raw.OrderBy(_ => Random.Shared.Next()).ToList();
        Measure("  タイトルの自然順の並べ替えだけ", () => shuffled.Sort((a, b) => MediaShelf.Core.Model.NaturalStringComparer.Instance.Compare(a.Title, b.Title)));
        var policies = library.GetFolderPolicies();
        Measure("  フォルダーの扱いを付ける", () => raw.Select(w => w with { Policy = policies.Resolve(w.RootId, w.SourcePath) }).ToList());
        var shown = Measure("  store.ListWorks（見つからない作品を除く）", () => store.ListWorks(includeMissing: false));
        output.WriteLine($"    {shown.Count:N0} 件");
        Measure("  タグの索引を作る", () => WorkTagIndex.Build(shown));
        var someIds = shown.Take(3).Select(w => w.Id).ToList();
        Measure("  3 作品だけ読み直す（お気に入り・タグを変えたあと）", () => store.ListWorks(someIds));
        Measure("  自動のタグを決める", () => shown.Count(w => MediaShelf.App.Services.AutoTags.For(w).Count > 0));
        var works = Measure("ListWorks", () => library.ListWorks());
        output.WriteLine($"  作品 {works.Count:N0} 件・メモリ {GC.GetTotalMemory(true) / 1048576:N0} MB");
        Measure("GetFolderPolicies", library.GetFolderPolicies);
        Measure("GetTagInfos", library.GetTagInfos);
        Measure("GetFolderFormats", library.GetFolderFormats);

        var shell = Measure("ShellViewModel を作る", () => new ShellViewModel(library, new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(Path.Combine(dir, "settings.json")), dataDirectory: dir));
        await MeasureAsync("RefreshTitlesOnceAsync", shell.RefreshTitlesOnceAsync);
        await MeasureAsync("ReloadAsync（読む＋一覧を作る）", shell.ReloadAsync);
        Measure("Reload（同期。DB の読み込みも同じスレッドで）", shell.Reload);
        output.WriteLine($"  メモリ {GC.GetTotalMemory(true) / 1048576:N0} MB");

        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        void Layout()
        {
            view.Measure(new System.Windows.Size(1280, 800));
            view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            view.UpdateLayout();
        }
        Measure("最初の並べ（ホーム）", Layout);
        foreach (var nav in shell.NavItems.Where(n => n.IsMedia).Select(n => n.Label).Distinct().ToList())
        {
            Measure($"左の一覧「{nav}」（中の処理）", () => shell.SelectedNav = shell.NavItems.First(n => n.Label == nav));
            Measure($"左の一覧「{nav}」（並べ）", Layout);
            output.WriteLine($"    件数 {shell.Works.Count:N0}・項目 {shell.Items.Count:N0}");
        }
        Measure("ホームへ戻る", () => shell.SelectedNav = shell.NavItems.First(n => n.IsHome));
        Measure("ホーム（並べ）", Layout);
        await MeasureAsync("ResumePendingRescansAsync", shell.ResumePendingRescansAsync);
        await MeasureAsync("ApplyAutoTagsAsync", shell.ApplyAutoTagsAsync);
    });

    /// <summary>作品一覧の読み込み（ListWorks）の問い合わせごとの時間。</summary>
    [RealDataFact]
    public void ListWorks_QueryTimings()
    {
        var database = new MediaShelf.Data.CatalogDatabase(Path.Combine(DataDirectory!, "library.db"));
        using var connection = database.Open();
        int Read(string sql, bool strings = true)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var n = 0;
            while (reader.Read())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                    _ = reader.IsDBNull(i) ? null : strings ? reader.GetValue(i) : null;
                n++;
            }
            return n;
        }
        Measure("works の列だけ", () => Read("SELECT w.id, w.root_id, w.source_path, w.unit, w.kind, w.title, w.age_rating, w.needs_review, w.detect_reason, w.availability, w.size_bytes, w.updated_at, w.thumb_path, w.thumb_mode, w.created_at, w.modified_at, w.favorite, w.reviewed_at, w.main_ext FROM works w JOIN library_roots r ON r.id = w.root_id WHERE r.enabled = 1;"));
        Measure("field_locks", () => Read("SELECT EXISTS (SELECT 1 FROM field_locks l WHERE l.work_id = w.id AND l.field = 'age_rating') FROM works w;"));
        Measure("name_history", () => Read("SELECT (SELECT h.old_name FROM name_history h WHERE h.work_id = w.id ORDER BY h.id DESC LIMIT 1) FROM works w;"));
        Measure("play_time", () => Read("SELECT (SELECT p.total_ms FROM play_time p WHERE p.work_id = w.id) FROM works w;"));
        Measure("ai_tags の有無", () => Read("SELECT EXISTS (SELECT 1 FROM ai_tags a JOIN tags t ON t.name_key = a.tag_key JOIN work_tags wt ON wt.tag_id = t.id AND wt.work_id = a.work_id WHERE a.work_id = w.id AND a.added = 1) FROM works w;"));
        Measure("タグ（名前順）", () => Read("SELECT wt.work_id, t.name FROM work_tags wt JOIN tags t ON t.id = wt.tag_id ORDER BY t.name;"));
        Measure("タグ（並べない）", () => Read("SELECT wt.work_id, t.name FROM work_tags wt JOIN tags t ON t.id = wt.tag_id;"));
        Measure("facts", () => Read("SELECT work_id, field, value, pattern FROM work_facts ORDER BY rowid;"));
        var store = new MediaShelf.Data.CatalogStore(database);
        Measure("store.ListWorks 全体", () => store.ListWorks().Count);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
