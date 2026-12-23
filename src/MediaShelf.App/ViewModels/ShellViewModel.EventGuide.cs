using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「イベント › お役立ち情報」（2026-12-23 ユーザー希望「お役立ち情報を」「全てのページを記録してくれ」）。中身は Collect/EventGuidePage。
/// スマホ（MediaShelf Go）も、同じフォルダーのファイルを読む。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string EventGuideLabel = "お役立ち情報";

    public bool IsEventGuidePage => SelectedNav?.IsEventGuide == true;

    /// <summary>左下に出す数。</summary>
    [ObservableProperty]
    public partial string EventGuideCountText { get; set; } = "";

    /// <summary>ガイドを置くフォルダー。</summary>
    internal static string EventGuideFolder(string dataDirectory) => Path.Combine(CollectView.CollectFolder(dataDirectory), "event-guide");

    internal EventGuideFiles? EventGuide => field ??= string.IsNullOrEmpty(_dataDirectory) ? null : new EventGuideFiles(EventGuideFolder(_dataDirectory));

    /// <summary>左下に、ページの数と読んだ日時を出す。</summary>
    internal void ShowEventGuideCount(GuideIndex index) =>
        EventGuideCountText = index.Pages.Count == 0 ? "" : $"{index.Pages.Count:N0} ページ{(index.CheckedAt is { } at ? $"　{at.LocalDateTime:M/d H:mm} に読みました" : "")}";
}
