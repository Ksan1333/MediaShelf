using System.Windows;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using Microsoft.Win32;

namespace MediaShelf.App.Services;

/// <summary>タグとその作品数（タグの候補に出す）。</summary>
public sealed record TagCount(string Name, int Count);

/// <summary>
/// タグの編集画面に渡す内容。Common は対象の作品すべてに付いているタグ、Partial は一部にだけ付いているタグ（1 作品なら空）。
/// Candidates は名前から読み取った候補、Existing は使われているタグ。
/// </summary>
public sealed record TagEditRequest(string Heading, IReadOnlyList<string> Common, IReadOnlyList<string> Partial,
    IReadOnlyList<string> Candidates, IReadOnlyList<TagCount> Existing);

/// <summary>タグの編集結果。All は対象すべてに付けるタグ、KeepPartial は一部の作品に付いたまま残すタグ。</summary>
public sealed record TagEditResult(IReadOnlyList<string> All, IReadOnlyList<string> KeepPartial);

/// <summary>名前の変更ダイアログに出す検証結果と、変更内容の一覧（元 → 新）。</summary>
public sealed record RenamePreview(string? Error, IReadOnlyList<string> Lines);

public interface IDialogService
{
    string? PickFolder(string title);

    /// <summary>新しい名前を尋ねる。入力のたびに preview で検証し、エラーがあれば決定できない。キャンセルは null。</summary>
    string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview);

    /// <summary>確認する（削除など）。決定なら true。</summary>
    bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText);

    /// <summary>タグを編集する。キャンセルは null。</summary>
    TagEditResult? EditTags(TagEditRequest request) => null;

    /// <summary>1 行の入力（タグの名前の変更・統合先）。validate が理由を返す間は確定できない。キャンセルは null。</summary>
    string? PromptText(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;

    /// <summary>一覧から 1 つ選ぶ（ゲームの主 EXE など）。selected を最初に選んでおく。キャンセルは null。</summary>
    string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText) => null;

    /// <summary>ゲームの起動の設定（EXE・作業フォルダー・引数）。validate が理由を返す間は保存できない。キャンセルは null。</summary>
    GameSettings? EditGameSettings(string heading, IReadOnlyList<string> candidates, GameSettings current,
        Func<GameSettings, string?> validate) => null;

    /// <summary>初期設定の手伝い（§5.14）。plan が理由を返す間は進めない。キャンセルは null。</summary>
    SetupRequest? SetupLibrary(Func<SetupRequest, SetupPlan> plan) => null;

    /// <summary>ガイドの「画面で試す」（v0.43.0）。閉じるまで待つ。</summary>
    void ShowPractice(GuidePracticeViewModel practice) { }

    /// <summary>ガイド 6 章「整理の画面」の練習（v0.45.0）。閉じるまで待つ。</summary>
    void ShowPlanPractice(PlanPracticeViewModel practice) { }

    /// <summary>ガイド 7 章「観る・聴く・読む・遊ぶ」の練習（v0.49.0）。閉じるまで待つ。</summary>
    void ShowOpenPractice(OpenPracticeViewModel practice) { }


    /// <summary>
    /// メディアの編集（v0.54.0 名前とアイコン、v0.55.0 開き方・対象フォルダー・拡張子・まとめ方）。defaults があれば「既定に戻す」を出す。
    /// validate が理由を返す間は決められない。キャンセルは null。
    /// </summary>
    MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null) => null;

    /// <summary>AI 生成画像の生成の情報（プロンプト・ネガティブ・設定。v0.56.0）を出す。copy はクリップボードへ写す（写せたら true）。</summary>
    void ShowAiPrompt(string heading, MediaShelf.Reading.AiPromptInfo info, Func<string, bool> copy) { }
}

/// <summary>
/// メディアの入力（v0.54.0 名前とアイコン。アイコンは MediaIcons のキーか絵文字 1 文字）。
/// v0.55.0: 開き方（自分のメディアだけ選べる）、対象フォルダー（0 個なら何も出さない。D13）、拡張子、まとめ方（null はおまかせ）。
/// </summary>
public sealed record MediaEditRequest(string Name, string Icon, MediaShelf.Core.Model.MediaKind OpenAs = MediaShelf.Core.Model.MediaKind.Image,
    IReadOnlyList<string>? Extensions = null, IReadOnlyList<MediaShelf.Core.Model.MediaFolder>? Folders = null,
    MediaShelf.Core.Catalog.FolderGrouping? Grouping = null, bool ReadAiPrompt = false,
    IReadOnlyDictionary<MediaShelf.Core.Model.MediaFolder, string?>? Backups = null,
    MediaViewEdit? View = null);
// Backups（v0.63.0）: 変えた対象フォルダーの写し先（バックアップ先のフルパス。null は外す）。変えていないフォルダーは入れない。
// View（v0.64.0）: 一覧の表示（null は変えない）。

/// <summary>メディアの「表示」タブの結果（v0.64.0）。Own が null なら共通の表示を使う。</summary>
public sealed record MediaViewEdit(MediaViewSettings? Own);

/// <summary>対象フォルダーの今の写し先の説明（v0.63.0）。Own はそのフォルダー自身に写し先がある（上のフォルダーの写し先に含まれるだけなら false）。</summary>
public sealed record MediaBackupInfo(string Text, bool Own);

/// <summary>
/// メディアの編集画面の作り（v0.55.0）。PickFolder はフォルダーを選ぶ（ルートの外・キャンセルは null）、DescribeFolder は画面に出す場所。
/// NamingRows は一括命名の名前の形（v0.61.0。書き換えるとすぐ使い、キャンセルしたら呼び出し側が戻す）、NamingNote はその説明。
/// </summary>
public sealed record MediaEditOptions(bool CanChooseOpenAs, Func<MediaShelf.Core.Model.MediaFolder?> PickFolder,
    Func<MediaShelf.Core.Model.MediaFolder, string> DescribeFolder,
    IReadOnlyList<ViewModels.NamingRuleRow>? NamingRows = null, string? NamingNote = null,
    Func<MediaShelf.Core.Model.MediaFolder, MediaBackupInfo>? DescribeBackup = null, Func<MediaShelf.Core.Model.MediaFolder, string?>? PickBackupFolder = null,
    MediaViewSettings? CommonView = null);
// CommonView（v0.64.0）: 共通の表示（「このメディアだけの表示」に切り替えたときの初めの値）。null なら「表示」タブを出さない。

public sealed class WpfDialogService : IDialogService
{
    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
    {
        var dialog = new RenameDialog(heading, currentName, extension, preview) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.NewName : null;
    }

    public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        var dialog = new ConfirmDialog(heading, message, details, confirmText) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true;
    }

    public TagEditResult? EditTags(TagEditRequest request)
    {
        var dialog = new TagDialog(request) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public string? PromptText(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate)
    {
        var dialog = new PromptDialog(heading, message, initial, confirmText, suggestions, validate) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
    {
        var dialog = new ChoiceDialog(heading, message, options, selected, confirmText) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Selected : null;
    }

    // v0.37.0 ではここが無く、実際のアプリで「起動の設定…」が開かなかった（v0.42.0 で直した）
    public GameSettings? EditGameSettings(string heading, IReadOnlyList<string> candidates, GameSettings current,
        Func<GameSettings, string?> validate)
    {
        var dialog = new GameSettingsDialog(heading, candidates, current, validate) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public SetupRequest? SetupLibrary(Func<SetupRequest, SetupPlan> plan)
    {
        var dialog = new SetupDialog(plan) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public void ShowPractice(GuidePracticeViewModel practice) =>
        new PracticeWindow(practice) { Owner = Application.Current?.MainWindow }.ShowDialog();

    public void ShowPlanPractice(PlanPracticeViewModel practice) =>
        new PlanPracticeWindow(practice) { Owner = Application.Current?.MainWindow }.ShowDialog();

    public void ShowOpenPractice(OpenPracticeViewModel practice) =>
        new OpenPracticeWindow(practice) { Owner = Application.Current?.MainWindow }.ShowDialog();

    public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null)
    {
        var dialog = new MediaDialog(heading, initial, defaults, validate, options) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public void ShowAiPrompt(string heading, MediaShelf.Reading.AiPromptInfo info, Func<string, bool> copy) =>
        new AiPromptDialog(heading, info, copy) { Owner = Application.Current?.MainWindow }.ShowDialog();
}
