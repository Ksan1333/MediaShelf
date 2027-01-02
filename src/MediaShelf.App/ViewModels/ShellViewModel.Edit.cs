using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

// 編集（2026-12-26 ユーザー希望「動画の簡単な編集をできるようにしたい。画像も。GIFも。」。docs/design/features/edit.md）。
// 編集の画面は、開いたタブのもの。ほかのタブへ移っている間は出さず、戻るとそのまま続けられる。元のファイルは変えない。
public sealed partial class ShellViewModel
{
    private ScreenTab? _editorTab;

    /// <summary>編集の画面（開いていなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorShown), nameof(ShowVideoPlayer))]
    public partial EditViewModel? Editor { get; private set; }

    /// <summary>今のタブで編集している。</summary>
    public bool IsEditorShown => Editor is not null && ReferenceEquals(_editorTab, ActiveTab);

    /// <summary>編集できる作品か（ファイル 1 つの画像か動画。書庫・フォルダーの中のものは別）。</summary>
    public static bool CanEditContent(WorkSummary work) => work.Unit == WorkUnit.File && (PictureEditor.Supports(work.SourcePath) || IsVideoFile(work.SourcePath));

    private static bool IsVideoFile(string path) => FileClassifier.Classify(path) == FileCategory.Video;

    /// <summary>見ている作品を編集できる（ビューアの「…」と右クリック）。</summary>
    public bool CanEditViewed => (ActionSingle ?? (LooseTargets is [var loose] ? loose : null)) is { } row && CanEditContent(row.Work);

    /// <summary>「編集…」の説明（できないときは理由）。</summary>
    public string EditToolTip => !CanEditViewed ? "編集できるのは、1 つのファイルの画像（JPEG・PNG・WebP・BMP・GIF）と動画だけです"
        : IsVideoOpen ? "前後・切り抜き・向き・速さ・音・大きさを直して、新しいファイルとして保存する" : "切り抜き・向き・明るさ・大きさを直して、新しいファイルとして保存する";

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
        var (source, problem) = await Task.Run(() => OpenForEdit(path));
        if (source is null)
        {
            StatusText = $"「{Path.GetFileName(path)}」を編集できません: {problem}";
            return;
        }
        var editor = await Task.Run(() => new EditViewModel(source, path, row));
        if (Editor is { IsSaving: true } || !ScreenTabs.Contains(tab) || !StartEditorVideo(editor))
        {
            editor.Dispose(); // 開いている間に、タブを閉じた
            return;
        }
        Editor?.Dispose();
        (_editorTab, Editor) = (tab, editor);
        if (!IsEditorShown)
            editor.PauseVideo(); // 開いている間に、ほかのタブへ移った
    }

    private (EditSource? Source, string? Problem) OpenForEdit(string path)
    {
        const string NeedsFfmpeg = "GIF と動画の編集には ffmpeg が必要です。設定の「集める」（なければ「機能」でオンにします）の「yt-dlp と ffmpeg を自動で入手」で入手してください";
        if (_library.EditProblem(path) is { } refused)
            return (null, refused);
        if (IsVideoFile(path))
        {
            if (_library.EditFfmpeg() is not { } ffmpeg)
                return (null, NeedsFfmpeg);
            var (video, reason) = new VideoEditor(ffmpeg).Open(path);
            return (video is null ? null : new EditSource(video), reason);
        }
        var (picture, problem) = PictureEditor.Load(path);
        if (picture?.Motion is null || _library.EditFfmpeg() is not null)
            return (picture, problem);
        picture.Dispose();
        return (null, NeedsFfmpeg);
    }

    /// <summary>編集する動画を、編集の画面の中で流せるようにする（画像・GIF なら何もしない）。見ていた動画は止めて後ろに隠し、編集を閉じると戻る。</summary>
    private bool StartEditorVideo(EditViewModel editor)
    {
        double start = 0;
        if (editor.IsVideo)
        {
            if (_players is null || _library.EditFfmpeg() is not { } ffmpeg)
            {
                StatusText = "動画を再生する部品がないので、編集できません";
                return false;
            }
            IMediaPlayer media;
            try
            {
                media = _players.Create(new PlayerOptions(Volume: _playerVolume.For(isVideo: true), Screen: editor.Screen));
            }
            catch (PlaybackException ex)
            {
                StatusText = $"「{Path.GetFileName(editor.FullPath)}」を編集できません: {ex.Message}";
                return false;
            }
            if (Player is { IsVideo: true } open && string.Equals(open.Items[open.Index].Path, editor.FullPath, StringComparison.OrdinalIgnoreCase))
                start = open.Position; // 見ていた場面から
            editor.Attach(media, start);
            _ = editor.ReadTilesAsync(new VideoEditor(ffmpeg));
        }
        if (editor.IsVideo || IsVideoOpen)
            Player?.Pause(); // 二重に流さない
        return true;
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

    /// <summary>編集した GIF を動画（MP4）にする。編集の画面は開いたまま。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task MakeEditorVideoAsync() => Editor is { CanMakeVideo: true } editor ? MakeBesideAsync(editor, new(VideoForm.Video)) : Task.CompletedTask;

    /// <summary>編集した動画を GIF にする。編集の画面は開いたまま。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task MakeEditorGifAsync(string longSide) =>
        Editor is { CanMakeGif: true } editor ? MakeBesideAsync(editor, new(VideoForm.Gif, int.Parse(longSide, System.Globalization.CultureInfo.InvariantCulture))) : Task.CompletedTask;

    private async Task MakeBesideAsync(EditViewModel editor, VideoMake make)
    {
        var edit = editor.Edit;
        editor.StartedVideo();
        editor.EndedVideo(edit, await MakeMotionAsync(editor, make));
    }

    /// <summary>動画の今出している場面を、編集の切り抜き・向き・大きさで画像にする。すぐ済むので、裏の作業の列には入れない。</summary>
    [RelayCommand]
    private async Task SaveEditorFrameAsync()
    {
        if (Editor is not { Source.Video: { } video } editor)
            return;
        var (path, edit, work, at) = (editor.FullPath, editor.Edit, LibraryWorkOf(editor), editor.StopAtFrame());
        EditSaved saved;
        try
        {
            using var loading = BeginLoading("この場面を画像にしています…");
            saved = await Task.Run(() => _library.SaveVideoEdit(path, video, edit, new(VideoForm.Still, At: at), work));
        }
        catch (System.Data.Common.DbException ex)
        {
            saved = new(null, null, "ライブラリに入れられませんでした: " + ex.Message);
        }
        editor.EndedFrame(saved);
        if (saved.Path is not null)
            await AfterEditSavedAsync(saved, editor.Noun);
    }

    /// <summary>GIF・動画の書き出しは長くかかるので、裏の作業の列に入れる。待つ間に編集の画面を閉じてもよい。</summary>
    /// <returns>作れたら true。</returns>
    private async Task<bool> MakeMotionAsync(EditViewModel editor, VideoMake make)
    {
        var (path, gif, video, edit, from) = (editor.FullPath, editor.Source.Bytes, editor.Source.Video, editor.Edit, editor.Noun);
        var work = LibraryWorkOf(editor);
        var name = Path.GetFileName(path);
        var noun = make.Form == VideoForm.Gif ? " GIF " : "動画";
        EditSaved? saved = null;
        var job = Jobs.Queue.AddOnce($"「{name}」を編集した{noun}を作る", JobPriority.Started, turns =>
        {
            void Report(double part) => turns.Report(part * 100, "");
            try
            {
                turns.Run([JobResource.HeavyCpu], () => saved = video is null
                    ? _library.SaveMotionEdit(path, gif, edit, make.Form == VideoForm.Video, work, Report, turns.Cancel)
                    : _library.SaveVideoEdit(path, video, edit, make, work, Report, turns.Cancel));
            }
            catch (System.Data.Common.DbException ex)
            {
                saved = new(null, null, "ライブラリに入れられませんでした: " + ex.Message);
            }
            return saved?.Problem is { } problem ? throw new JobFailedException(problem) : Task.CompletedTask;
        });
        StatusText = $"「{name}」を編集した{noun}を裏で作っています";
        await job.Completion;
        if (saved is { Path: not null })
            await AfterEditSavedAsync(saved, from, video is null ? $"（{MoveExecutor.FormatBytes(gif.Length)} → {MoveExecutor.FormatBytes(saved.Size)}）" : $"（{MoveExecutor.FormatBytes(saved.Size)}）");
        else
            StatusText = saved?.Problem is { } why ? $"「{name}」を編集したものを作れませんでした: {why}" : $"「{name}」を編集したものを作るのを止めました";
        return saved is { Path: not null };
    }

    private WorkSummary? LibraryWorkOf(EditViewModel editor) => editor.Row is { } row && !IsLoose(row.Work) ? row.Work : null;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SaveEditorAsync()
    {
        if (Editor is not { CanSave: true } editor)
            return;
        if (editor.IsMotion)
        {
            var made = MakeMotionAsync(editor, new(editor.IsVideo ? VideoForm.Video : VideoForm.Gif));
            DropEditor();
            await made;
            return;
        }
        editor.IsSaving = true;
        var work = LibraryWorkOf(editor);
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
        if (saved.Path is null)
        {
            editor.Problem = "保存できませんでした: " + saved.Problem;
            return;
        }
        DropEditor();
        await AfterEditSavedAsync(saved, "画像");
    }

    /// <summary>できたものを一覧に出し、「元に戻す」（ごみ箱へ移す）を積む。</summary>
    private async Task AfterEditSavedAsync(EditSaved saved, string noun, string size = "")
    {
        var path = saved.Path!;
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
        StatusText = $"「{name}」を保存しました{size}。元の{noun}はそのままです" + (saved.Note is { } note ? "。" + note : "");
    }

    /// <summary>フォルダー画面なら、作った・消したファイルを一覧に反映する。</summary>
    private Task AfterEditedFileAsync() => IsFolderMode ? RereadFolderAsync() : Task.CompletedTask;
}
