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
