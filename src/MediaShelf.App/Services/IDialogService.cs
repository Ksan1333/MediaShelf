using System.Windows;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using Microsoft.Win32;

namespace MediaShelf.App.Services;

/// <summary>タグとその作品数（タグの候補に出す）。</summary>
public sealed record TagCount(string Name, int Count);

/// <summary>「まとめられる音声作品」の答え。</summary>
public sealed record AlbumAnswer(bool ForgetOthers);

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

/// <summary>終わるまでほかの操作をさせない作業の進み具合。Percent（0〜100）が null なら、どこまで進んだか分からない。</summary>
public sealed record BlockingProgress(string Text, double? Percent = null);

/// <summary>条件で作るコレクションの窓に渡すもの。Count は、その条件に合う作品の数（裏で呼ぶ）。</summary>
public sealed record CollectionRuleRequest(string Heading, string Name, CollectionRule? Rule, IReadOnlyList<(string Id, string Name)> Media,
    IReadOnlyList<string> Tags, IReadOnlyList<string> Authors, Func<CollectionRule, int> Count, Func<string, string?> CheckName);

/// <summary>PIN の窓に渡すもの。IsNew なら 2 回入れて決める。Submit は、だめな理由（よければ null）を返す。</summary>
public sealed record PinRequest(string Heading, string Message, string ConfirmText, bool IsNew, Func<string, Task<string?>> Submit, IReadOnlyList<string> Notes);

public enum PinAnswer { Cancel, Ok, Forgot }

public interface IDialogService
{
    string? PickFolder(string title);

    /// <summary>画像のファイルを 1 つ選ぶ。キャンセルは null。</summary>
    string? SelectPicture(string title) => null;

    /// <summary>ディスクの複製（.img）を 1 つ選ぶ。キャンセルは null。</summary>
    string? PickDiskImage(string title) => null;

    /// <summary>PhotoRec の場所を選ぶ。キャンセルは null。</summary>
    string? PickPhotoRec(string title) => null;

    /// <summary>書き出す先を選ぶ（path は初めの場所と名前）。キャンセルは null。</summary>
    string? PickSaveFile(string title, string path, string filter) => null;

    /// <summary>似ている動画の 2 本を並べて見る（閉じたら compare を片付ける）。</summary>
    void CompareVideos(ViewModels.VideoCompareViewModel compare) => compare.Dispose();

    /// <summary>
    /// フォルダーを複数選ぶ（2026-11-21 ユーザー希望「フォルダを足す画面で複数フォルダを選びたい」。Ctrl・Shift で何個でも選べる）。
    /// キャンセルは空。この画面を持たないもの（テストなど）は PickFolder の 1 つだけを返す。
    /// </summary>
    IReadOnlyList<string> PickFolders(string title) => PickFolder(title) is { } path ? [path] : [];

    /// <summary>新しい名前を尋ねる。入力のたびに preview で検証し、エラーがあれば決定できない。キャンセルは null。</summary>
    string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview);

    /// <summary>名前をまとめて変更する決まりを尋ねる（2026-11-22。入力のたびに preview で変更内容を作る）。キャンセルは null。</summary>
    BulkRenameRule? PromptBulkRename(string heading, string sampleName, Func<BulkRenameRule, RenamePreview> preview) => null;

    /// <summary>確認する（削除など）。決定なら true。</summary>
    bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText);

    /// <summary>
    /// 終わるまでほかの操作をさせない作業（2026-12-15 データの掃除）。work は裏のスレッドで動き、中止を頼まれたら自分で止まる。work の例外はそのまま投げる。
    /// この画面を持たないもの（テストなど）は、裏で動かして終わるのを待つだけ。
    /// </summary>
    Task RunBlockingAsync(string heading, string message, Action<IProgress<BlockingProgress>, CancellationToken> work) =>
        Task.Run(() => work(new Progress<BlockingProgress>(), CancellationToken.None));

    /// <summary>知らせるだけの画面（「閉じる」だけ。2026-11-23 状態欄の「くわしく」）。</summary>
    void ShowInfo(string heading, string message, IReadOnlyList<string> details) { }

    /// <summary>
    /// 完全バックアップの確認（2026-11-20。することごとに色と記号の付いた行で出す）。決定なら true。
    /// この画面を持たないもの（テストなど）は、1 行ずつの一覧にして Confirm に渡す。
    /// </summary>
    bool ConfirmMirror(MirrorConfirmation confirmation) =>
        Confirm(confirmation.Heading, confirmation.Message, confirmation.Lines, confirmation.ConfirmText);

    /// <summary>タグを編集する。キャンセルは null。</summary>
    TagEditResult? EditTags(TagEditRequest request) => null;

    /// <summary>コレクションを選ぶ（最近使った順）。新しく作るなら Id は null で Name がその名前。キャンセルは null。</summary>
    (string? Id, string Name)? PickCollection(string heading, IReadOnlyList<(string Id, string Name, string Detail)> choices, Func<string, string?> validate) => null;

    /// <summary>条件で作るコレクションの条件を決める。キャンセルは null。</summary>
    (string Name, CollectionRule Rule)? EditCollectionRule(CollectionRuleRequest request) => null;

    /// <summary>PIN を聞く・決める。</summary>
    PinAnswer AskPin(PinRequest request) => PinAnswer.Cancel;

    /// <summary>Windows にサインインしている本人かを確かめる（Windows Hello）。確かめられたら null、だめなら理由。</summary>
    Task<string?> VerifyWindowsUserAsync(string reason) => Task.FromResult<string?>("この PC では確かめられません");

    /// <summary>入れる先の「新しいフォルダーを作って入れる…」: 作る場所と名前を聞く。キャンセルは null。</summary>
    NewFolderAnswer? AskNewFolder(NewFolderRequest request) => null;

    /// <summary>1 行の入力（タグの名前の変更・統合先）。validate が理由を返す間は確定できない。キャンセルは null。</summary>
    string? PromptText(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;

    /// <summary>
    /// 複数行の入力（2026-11-20 完全バックアップの除外の型）。examples をクリックすると、その行を足す。validate が理由を返す間は確定できない。キャンセルは null。
    /// </summary>
    string? PromptLines(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> examples, Func<string, string?> validate) => null;

    /// <summary>一覧から 1 つ選ぶ（ゲームの主 EXE など）。selected を最初に選んでおく。キャンセルは null。</summary>
    string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText) => null;

    /// <summary>ゲームの起動の設定（EXE・作業フォルダー・引数）。validate が理由を返す間は保存できない。キャンセルは null。</summary>
    GameSettings? EditGameSettings(string heading, IReadOnlyList<string> candidates, GameSettings current,
        Func<GameSettings, string?> validate) => null;






    /// <summary>
    /// メディアの編集（v0.54.0 名前とアイコン、v0.55.0 開き方・対象フォルダー・拡張子・まとめ方）。defaults があれば「既定に戻す」を出す。
    /// validate が理由を返す間は決められない。キャンセルは null。
    /// </summary>
    MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null) => null;

    /// <summary>メディアのフォルダーを 1 か所に集める前の一覧（2026-12-17）。選んだものを返す。やめたら null。</summary>
    IReadOnlyList<GatherChoice>? ConfirmGather(string home, IReadOnlyList<GatherItem> items) => null;

    /// <summary>プロパティを、アプリの画面の上に重ねて出す（2026-12-17）。「Windows のプロパティ…」を押して閉じたら true。</summary>
    bool ShowProperties(MediaShelf.App.ViewModels.FilePropertiesViewModel properties) => false;

    /// <summary>テキストのファイルを、アプリの画面の上に重ねて読む（2026-12-19）。「既定のアプリで開く」を押して閉じたら true。</summary>
    bool ShowText(MediaShelf.App.ViewModels.TextFile file) => false;

    /// <summary>ごみ箱を、アプリの画面の上に重ねて出す（2026-12-17）。</summary>
    void ShowRecycleBin(MediaShelf.App.ViewModels.RecycleBinViewModel bin) { }

    /// <summary>作者の新作の一覧を、アプリの画面の上に重ねて出す（2026-12-23）。open は、押した品のページを開く。</summary>
    void ShowShopNews(IReadOnlyList<ViewModels.ShopNewsCard> cards, Action<ViewModels.ShopNewsCard> open) { }

    /// <summary>作者の「店を探す」（2026-12-23）。登録を押したら true（選んだものは finder.Picked）。</summary>
    bool FindShops(ViewModels.ShopFindViewModel finder) => false;

    /// <summary>まとめて 1 作品にするフォルダーを選ぶ（選んだものは AlbumChoice.IsPicked）。やめたら null。ForgetOthers は、選ばなかったものをもう出さない。</summary>
    AlbumAnswer? PickAlbums(IReadOnlyList<ViewModels.AlbumChoice> albums) => null;

    /// <summary>見つからないフォルダーの直し方を選ぶ（2026-12-17）。決めたものを返す。やめたら null。</summary>
    IReadOnlyList<MissingFolderChoice>? ConfirmMissingFolders(IReadOnlyList<MissingFolder> folders) => null;

    /// <summary>今あるメディアの設定を、メディアの画面から窓で変える（2026-12-17 ユーザー希望「設定画面にいって設定するのではなく、メディア画面やサイト画面で設定できると楽」）。</summary>
    MediaEditRequest? EditMediaSettings(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null) => EditMedia(heading, initial, defaults, validate, options);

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
    GroupBy? ListGroupBy = null, GroupDisplay? ListDisplay = null,
    IReadOnlyList<MediaShelf.Core.Model.MediaFolder>? ExcludedFolders = null, bool MergeVolumes = false);
// 2026-12-01: MergeVolumes は「巻を 1 つの zip にまとめる」（開き方が本のメディアだけ。ADR 0015）。
// 2026-11-14: ExcludedFolders は除外するフォルダー（対象フォルダーの中。走査しない）。null なら変えない。
// 2026-11-12: ListGroupBy・ListDisplay は一覧での分け方（右クリックの「グループで表示」と同じ。メディアに覚える表示）。null なら設定画面に出さない・変えない。
// v0.64.0 の View（一覧の表示）は v0.65.0 でなくした（右クリックで変えるとメディアごとに覚える）。


/// <summary>
/// メディアの編集画面の作り（v0.55.0）。PickFolder はフォルダーを選ぶ（ルートの外・キャンセルは null）、DescribeFolder は画面に出す場所。
/// </summary>
public sealed record MediaEditOptions(bool CanChooseOpenAs, Func<IReadOnlyList<MediaShelf.Core.Model.MediaFolder>> PickFolder,
    Func<MediaShelf.Core.Model.MediaFolder, string> DescribeFolder, Func<IReadOnlyList<MediaShelf.Core.Model.MediaFolder>>? PickExcludedFolder = null,
    Func<string, string?>? AutoFolder = null);
// 2026-12-17: AutoFolder は、フォルダーを選ばなかったときに MediaShelf が作る場所（メディアの名前 → フルパス）。null なら作らない。
// 2026-11-21: PickFolder・PickExcludedFolder は複数選べる（キャンセルは空）。

public sealed class WpfDialogService : IDialogService
{
    public string? PickDiskImage(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "ディスクの複製|*.img;*.dd;*.raw;*.bin|すべてのファイル|*.*" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickPhotoRec(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "PhotoRec|photorec*.exe|プログラム|*.exe" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? SelectPicture(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "画像|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif;*.tif;*.tiff" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickSaveFile(string title, string path, string filter)
    {
        var dialog = new SaveFileDialog { Title = title, InitialDirectory = System.IO.Path.GetDirectoryName(path), FileName = System.IO.Path.GetFileName(path), Filter = filter };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public IReadOnlyList<string> PickFolders(string title)
    {
        var dialog = new OpenFolderDialog { Title = title + "（Ctrl・Shift で複数選べます）", Multiselect = true };
        return dialog.ShowDialog() == true ? [.. dialog.FolderNames] : [];
    }

    public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
    {
        var dialog = new RenameDialog(heading, currentName, extension, preview) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.NewName : null;
    }

    public BulkRenameRule? PromptBulkRename(string heading, string sampleName, Func<BulkRenameRule, RenamePreview> preview)
    {
        var dialog = new BulkRenameDialog(heading, sampleName, preview) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Rule : null;
    }

    public Task RunBlockingAsync(string heading, string message, Action<IProgress<BlockingProgress>, CancellationToken> work) =>
        BlockingWorkWindow.RunAsync(FrontWindow, heading, message, work);

    public void ShowInfo(string heading, string message, IReadOnlyList<string> details)
    {
        var dialog = ConfirmDialog.Info(heading, message, details);
        dialog.Owner = FrontWindow;
        dialog.ShowDialog();
    }

    public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        var dialog = new ConfirmDialog(heading, message, details, confirmText) { Owner = FrontWindow };
        return dialog.ShowDialog() == true;
    }

    public void CompareVideos(ViewModels.VideoCompareViewModel compare) => new VideoCompareWindow(compare) { Owner = FrontWindow }.ShowDialog();

    public bool ConfirmMirror(MirrorConfirmation confirmation)
    {
        var dialog = new MirrorConfirmDialog(confirmation) { Owner = FrontWindow };
        return dialog.ShowDialog() == true;
    }

    public TagEditResult? EditTags(TagEditRequest request)
    {
        var dialog = new TagDialog(request) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public (string? Id, string Name)? PickCollection(string heading, IReadOnlyList<(string Id, string Name, string Detail)> choices, Func<string, string?> validate)
    {
        var dialog = new CollectionPickDialog(heading, choices, validate) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Picked : null;
    }

    public (string Name, CollectionRule Rule)? EditCollectionRule(CollectionRuleRequest request)
    {
        var dialog = new CollectionRuleDialog(request) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? (dialog.CollectionName, dialog.Rule) : null;
    }

    public PinAnswer AskPin(PinRequest request)
    {
        var dialog = new PinDialog(request) { Owner = FrontWindow };
        dialog.ShowDialog();
        return dialog.Answer;
    }

    public Task<string?> VerifyWindowsUserAsync(string reason) => WindowsUser.VerifyAsync(FrontWindow, reason);

    public NewFolderAnswer? AskNewFolder(NewFolderRequest request)
    {
        var dialog = new NewFolderDialog(request) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Answer : null;
    }

    public string? PromptText(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate)
    {
        var dialog = new PromptDialog(heading, message, initial, confirmText, suggestions, validate) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public string? PromptLines(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> examples, Func<string, string?> validate)
    {
        var dialog = new PromptDialog(heading, message, initial, confirmText, examples, validate, multiline: true) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
    {
        var dialog = new ChoiceDialog(heading, message, options, selected, confirmText) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Selected : null;
    }

    // v0.37.0 ではここが無く、実際のアプリで「起動の設定…」が開かなかった（v0.42.0 で直した）
    public GameSettings? EditGameSettings(string heading, IReadOnlyList<string> candidates, GameSettings current,
        Func<GameSettings, string?> validate)
    {
        var dialog = new GameSettingsDialog(heading, candidates, current, validate) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }





    public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null) => ShowMediaDialog(heading, initial, defaults, validate, options, "足す");

    public MediaEditRequest? EditMediaSettings(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null) => ShowMediaDialog(heading, initial, defaults, validate, options, "保存");

    public IReadOnlyList<GatherChoice>? ConfirmGather(string home, IReadOnlyList<GatherItem> items)
    {
        var dialog = new GatherDialog(home, items, () => PickFolder("今あるフォルダーを選ぶ")) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Choices : null;
    }

    public bool ShowProperties(MediaShelf.App.ViewModels.FilePropertiesViewModel properties)
    {
        var dialog = new PropertiesDialog(properties) { Owner = FrontWindow };
        dialog.ShowDialog();
        return dialog.WantsWindows;
    }

    public bool ShowText(MediaShelf.App.ViewModels.TextFile file)
    {
        var dialog = new TextDialog(file) { Owner = FrontWindow };
        dialog.ShowDialog();
        return dialog.WantsOutside;
    }

    public void ShowRecycleBin(MediaShelf.App.ViewModels.RecycleBinViewModel bin) => new RecycleBinDialog(bin) { Owner = FrontWindow }.ShowDialog();

    public void ShowShopNews(IReadOnlyList<ViewModels.ShopNewsCard> cards, Action<ViewModels.ShopNewsCard> open) => new ShopNewsDialog(cards, open) { Owner = FrontWindow }.ShowDialog();

    public AlbumAnswer? PickAlbums(IReadOnlyList<ViewModels.AlbumChoice> albums)
    {
        var dialog = new AlbumDialog(albums) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? new(dialog.ForgetOthers) : null;
    }

    public bool FindShops(ViewModels.ShopFindViewModel finder) => new ShopFindDialog(finder) { Owner = FrontWindow }.ShowDialog() == true;

    /// <summary>重ねて出す相手の窓（分けた窓から開いたときは、その窓）。処理が終わると勝手に閉じる窓には重ねない（一緒に閉じてしまう）。</summary>
    internal static Window? FrontWindow
    {
        get
        {
            if (Application.Current is not { } app)
                return null;
            var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
            while (active is BlockingWorkWindow)
                active = active.Owner;
            return active ?? (app.MainWindow is { IsLoaded: true } main ? main : null);
        }
    }

    public IReadOnlyList<MissingFolderChoice>? ConfirmMissingFolders(IReadOnlyList<MissingFolder> folders)
    {
        var dialog = new MissingFoldersDialog(folders, () => PickFolder("今ある場所を選ぶ")) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Choices : null;
    }

    private static MediaEditRequest? ShowMediaDialog(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options, string okText)
    {
        var dialog = new MediaDialog(heading, initial, defaults, validate, options, okText) { Owner = FrontWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public void ShowAiPrompt(string heading, MediaShelf.Reading.AiPromptInfo info, Func<string, bool> copy) =>
        new AiPromptDialog(heading, info, copy) { Owner = FrontWindow }.ShowDialog();
}
