using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// フォルダーの形式（v0.44.0。2026-10-30 ユーザー決定: フォルダーに「形式」を選ぶ。用意した形式のほかに、名前の型を書いて自分で作れる）。
/// 形式のフォルダーの中では、投稿ごとのフォルダーを 1 作品、名前の最後に番号の付いたファイルを番号を除いた名前ごとに 1 作品にする。
/// 作品の分け方が変わるので、変えたあとは走査して反映する（ファイルには触れない）。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>選べる形式（用意した形式 → 自分で作った形式）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<FolderFormat> FolderFormatList { get; private set; } = FolderFormats.BuiltIn;

    partial void OnFolderFormatListChanged(IReadOnlyList<FolderFormat> value)
    {
        ApplySidebarItems();
        OnPropertyChanged(nameof(FolderFormatRows));
        OnPropertyChanged(nameof(SidebarItemRows));
    }

    /// <summary>設定の画面の形式の一覧（用意した形式 → 自分で作った形式）。サイドバーへは「サイドバーの項目」で足す（v0.47.0）。</summary>
    public IReadOnlyList<FolderFormatRow> FolderFormatRows =>
        FolderFormatList.Where(f => f.Id != FolderFormats.NoneId).Select(f => new FolderFormatRow(f)).ToList();

    /// <summary>名前の型の例（自分で形式を作る画面の候補）。</summary>
    public static IReadOnlyList<string> FormatTemplateExamples { get; } =
    [
        $"{FolderFormats.DateToken}_{FolderFormats.TitleToken}_{FolderFormats.NumberToken}",
        $"{FolderFormats.TitleToken}_{FolderFormats.NumberToken}",
        $"{FolderFormats.TitleToken} ({FolderFormats.NumberToken})",
        $"{FolderFormats.DateToken} {FolderFormats.TitleToken} p{FolderFormats.NumberToken}",
    ];

    /// <summary>フォルダーの右クリックの「形式」。value は inherit（親に従う）/ none（形式なし）/ 形式の ID。設定のあと走査する。</summary>
    [RelayCommand]
    private async Task SetFolderFormatAsync(string? value)
    {
        if (value is null)
            return;
        if (IsScanning)
        {
            StatusText = "走査中は形式を変えられません。走査が終わってから選んでください";
            return;
        }
        var name = value switch
        {
            "inherit" => null,
            FolderFormats.NoneId => "形式なし",
            _ => FolderFormatList.FirstOrDefault(f => f.Id == value)?.Name,
        };
        if (SelectedItem is FolderItem { Location.RootId: { } formatRoot })
            MarkRescan([formatRoot]);
        await UpdateFolderSettingAsync(s => s with { FormatId = value == "inherit" ? null : value },
            name is null ? "形式を親フォルダーに従うようにしました" : $"形式を「{name}」にしました");
        var message = StatusText;
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"{message}。走査して反映しました";
    }

    /// <summary>
    /// 新しい形式を作る（右クリックの「形式」の「新しい形式を作る…」・設定の画面）。名前の型 → 形式の名前の順に聞く。
    /// 右クリックから作ったときは、そのフォルダーに付けて走査する。
    /// </summary>
    [RelayCommand]
    private async Task CreateFolderFormatAsync(string? applyToFolder)
    {
        var template = _dialogs.PromptText("新しい形式: 名前の型",
            $"このフォルダーのファイル名の形を書きます（拡張子は除く）。{FolderFormats.DateToken} {FolderFormats.TitleToken} {FolderFormats.NumberToken} が使えます。"
            + $"{FolderFormats.NumberToken} は最後に置きます。番号だけが違うファイルを 1 作品にまとめます（例: 「旅行記_1.jpg」「旅行記_2.jpg」→「旅行記」）。"
            + "下にフォルダーを持たないフォルダーは、中身ごと 1 作品になります。",
            FormatTemplateExamples[1], "次へ", FormatTemplateExamples, FolderFormats.Validate);
        if (template is null)
            return;
        var names = FolderFormatList.Select(f => f.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var name = _dialogs.PromptText("新しい形式: 名前",
            $"形式の名前を付けます。名前の型: {template.Trim()}", "", "作る", [],
            text => text.Trim().Length == 0 ? "形式の名前を入力してください" : names.Contains(text.Trim()) ? $"「{text.Trim()}」という形式はもうあります" : null);
        if (name is null)
            return;

        var (format, error) = await Task.Run(() => _library.AddFolderFormat(name, [template]));
        if (format is null)
        {
            StatusText = $"形式を作れませんでした: {error}";
            return;
        }
        FolderFormatList = await Task.Run(_library.GetFolderFormats);
        // v0.47.0（2026-10-30 ユーザー決定: 新しい形式を作ったら、サイドバーにも足す）
        var label = AddSidebarItem(new SidebarEntry(NewSidebarId(), format.Name, FormatId: format.Id));
        if (applyToFolder == "folder" && SelectedItem is FolderItem)
        {
            await SetFolderFormatAsync(format.Id);
            return;
        }
        StatusText = $"形式「{format.Name}」を作り、サイドバーに「{label}」を足しました。フォルダーの右クリックの「形式」から選べます";
    }

    /// <summary>設定の画面の「消す」: 自分で作った形式を消す。付けていたフォルダーは形式なしに戻り、走査して反映する。</summary>
    [RelayCommand]
    private async Task DeleteFolderFormatAsync(FolderFormatRow? row)
    {
        if (row is null)
            return;
        if (IsScanning)
        {
            StatusText = "走査中は形式を消せません。走査が終わってから消してください";
            return;
        }
        if (!_dialogs.Confirm("形式を消す",
                $"形式「{row.Name}」を消します。この形式を付けたフォルダーは形式なし（親フォルダーに従う）に戻り、走査し直します。ファイルには触れません。",
                row.Templates, "消す"))
            return;
        MarkRescan((await Task.Run(_library.GetRoots)).Select(r => r.Root.Id));
        await Task.Run(() => _library.DeleteFolderFormat(row.Format));
        RemoveSidebarItemsOfFormat(row.Format.Id);
        await ReloadAsync();
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"形式「{row.Name}」を消しました。走査して反映しました";
    }
}

/// <summary>設定の画面の、形式の 1 行。</summary>
public sealed class FolderFormatRow(FolderFormat format)
{
    public FolderFormat Format { get; } = format;
    public string Name => Format.Name;
    public IReadOnlyList<string> Templates => Format.Templates;
    public string TemplateText => string.Join("  /  ", Format.Templates);

    /// <summary>自分で作った形式（消せる）。</summary>
    public bool CanDelete => !Format.IsBuiltIn;

}
