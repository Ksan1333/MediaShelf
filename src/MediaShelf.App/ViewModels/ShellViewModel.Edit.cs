using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 編集（2026-12-26 ユーザー希望「動画の簡単な編集をできるようにしたい。画像も。GIFも。」。docs/design/features/edit.md）。
// 編集の画面は、開いたタブのもの。ほかのタブへ移っている間は出さず、戻るとそのまま続けられる。元のファイルは変えない。
public sealed partial class ShellViewModel
{
    private ScreenTab? _editorTab;

    /// <summary>編集の画面（開いていなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorShown))]
    public partial EditViewModel? Editor { get; private set; }

    /// <summary>今のタブで編集している。</summary>
    public bool IsEditorShown => Editor is not null && ReferenceEquals(_editorTab, ActiveTab);

    /// <summary>編集できる作品か（ファイル 1 つの画像。書庫・フォルダーの中の画像は別）。</summary>
    public static bool CanEditContent(MediaShelf.Core.Catalog.WorkSummary work) => work.Unit == WorkUnit.File && PictureEditor.Supports(work.SourcePath);

    /// <summary>見ている作品を編集できる（ビューアの「…」と右クリック）。</summary>
    public bool CanEditViewed => (ActionSingle ?? (LooseTargets is [var loose] ? loose : null)) is { } row && CanEditContent(row.Work);

    /// <summary>「編集…」の説明（できないときは理由）。</summary>
    public string EditToolTip => CanEditViewed ? "切り抜き・向き・明るさ・大きさを直して、新しいファイルとして保存する"
        : "編集できるのは、1 つのファイルの画像（JPEG・PNG・WebP・BMP）だけです";

    [RelayCommand]
    private async Task EditContentAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is null || !CanEditContent(row.Work))
            return;
        row = LibraryRowOf(row) ?? row; // フォルダー画面のファイルがライブラリの作品なら、作品として（タグを引き継ぐ）
        if (Editor is { IsSaving: true } || !ConfirmDropEdit())
            return;
        if (FullPathOf(row) is not { } path)
        {
            StatusText = $"「{row.Title}」のドライブが接続されていません";
            return;
        }
        var tab = ActiveTab;
        using var loading = BeginLoading($"「{row.Title}」を開いています…");
        var (picture, problem) = await Task.Run(() => _library.EditProblem(path) is { } refused ? (null, refused) : PictureEditor.Load(path));
        if (picture is null)
        {
            StatusText = $"「{Path.GetFileName(path)}」を編集できません: {problem}";
            return;
        }
        var editor = await Task.Run(() => new EditViewModel(picture, path, row));
        if (Editor is { IsSaving: true } || !ScreenTabs.Contains(tab))
        {
            editor.Dispose(); // 開いている間に、タブを閉じた
            return;
        }
        if (IsVideoFull)
            StopPlayer(); // 動画の映像は、編集の画面の上に出てしまう
        Editor?.Dispose();
        (_editorTab, Editor) = (tab, editor);
    }

    /// <summary>直したままの編集を捨ててよいか（直していなければ聞かない）。</summary>
    private bool ConfirmDropEdit() => Editor is not { IsDirty: true } editor
        || _dialogs.Confirm("編集をやめますか？", $"「{Path.GetFileName(editor.FullPath)}」に直したことは保存されません。元のファイルは変わっていません。", [], "保存せずにやめる");

    [RelayCommand]
    private void CloseEditor()
    {
        if (Editor is { IsSaving: false } && ConfirmDropEdit())
            DropEditor();
    }

    /// <summary>このタブを閉じてよいか（編集していれば、捨ててよいかを聞いてから編集を閉じる。保存している間は閉じない）。</summary>
    private bool LeaveEditor(ScreenTab tab)
    {
        if (Editor is null || !ReferenceEquals(tab, _editorTab))
            return true;
        if (Editor.IsSaving || !ConfirmDropEdit())
            return false;
        DropEditor();
        return true;
    }

    private void DropEditor()
    {
        var editor = Editor;
        (_editorTab, Editor) = (null, null);
        if (editor is { IsSaving: false }) // 保存している間は、裏で絵を使っている
            editor.Dispose();
    }

    [RelayCommand]
    private async Task SaveEditorAsync()
    {
        if (Editor is not { CanSave: true } editor)
            return;
        editor.IsSaving = true;
        var work = editor.Row is { } row && !IsLoose(row.Work) ? row.Work : null;
        EditSaved saved;
        try
        {
            saved = await Task.Run(() => _library.SavePictureEdit(editor.FullPath, editor.Source, editor.Edit, work));
        }
        catch (System.Data.Common.DbException ex)
        {
            saved = new(null, null, "ライブラリに入れられませんでした: " + ex.Message);
        }
        editor.IsSaving = false;
        if (saved.Path is not { } path)
        {
            editor.Problem = "保存できませんでした: " + saved.Problem;
            return;
        }
        DropEditor();
        var name = Path.GetFileName(path);
        if (saved.Work is { } made)
            await MergeWorksAsync([made.Id]);
        await AfterEditedFileAsync();
        PushUndo(new UndoStep($"「{UndoName(name)}」を作った", $"「{UndoName(name)}」をごみ箱へ移しました", async () =>
        {
            var error = await Task.Run(() =>
            {
                if (saved.Work is null || _library.ListWorks([saved.Work.Id]) is not [var now])
                    return File.Exists(path) ? _library.RecycleLoose(path) : null;
                var plan = _library.PlanDelete(now, _library.GetRoots());
                return plan.IsValid ? _library.Delete(now, plan) : plan.Error;
            });
            if (saved.Work is { } gone)
                await MergeWorksAsync([gone.Id]);
            await AfterEditedFileAsync();
            return error;
        }));
        StatusText = $"「{name}」を保存しました（元の画像はそのままです）" + (saved.Note is { } note ? "。" + note : "");
    }

    /// <summary>フォルダー画面なら、作った・消したファイルを一覧に反映する。</summary>
    private Task AfterEditedFileAsync() => IsFolderMode ? RereadFolderAsync() : Task.CompletedTask;
}
