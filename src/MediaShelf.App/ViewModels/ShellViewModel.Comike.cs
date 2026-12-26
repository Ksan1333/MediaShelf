using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「イベント › 即売会」のページ（2026-12-15 ユーザー希望「できればコミケモードが欲しいんだ。ツールあたりに」）。
/// 中身は Collect/ComikePage（作者の登録・サイトのログインを使うので、集めるの画面と一緒に作る。ShellView.xaml.cs が初めて開いたときに出す）。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string ComikeLabel = "即売会", EventSection = "イベント";

    public bool IsComikePage => SelectedNav?.IsComike == true;

    /// <summary>左下に出す数（お気に入りと保存したカット）。</summary>
    [ObservableProperty]
    public partial string ComikeCountText { get; set; } = "";

    /// <summary>即売会の絵（ライブラリの外のファイル）をごみ箱へ移し、Ctrl+Z で戻せるようにする。できなければ理由。</summary>
    /// <param name="restored">戻したあとに、画面を新しくする。</param>
    public async Task<string?> RecycleEventPictureAsync(string path, string what, Func<Task> restored)
    {
        var since = DateTime.UtcNow;
        if (await Task.Run(() => _library.RecycleLoose(path)) is { } error)
            return error;
        PushUndo(new UndoStep($"{what}をごみ箱へ移した", $"{what}をごみ箱から戻しました", async () =>
        {
            var failed = await Task.Run(() => _library.RestoreLoose([path], since));
            if (failed is null)
                await restored();
            return failed;
        }, null, [], [("", path)]));
        return null;
    }
}
