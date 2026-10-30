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
        ApplySidebarFormats();
        OnPropertyChanged(nameof(FolderFormatRows));
    }

    /// <summary>設定の画面の形式の一覧（用意した形式 → 自分で作った形式。v0.46.0 からサイドバーに出すかを選べる）。</summary>
    public IReadOnlyList<FolderFormatRow> FolderFormatRows =>
        FolderFormatList.Where(f => f.Id != FolderFormats.NoneId)
            .Select(f => new FolderFormatRow(f, _sidebarFormats.FirstOrDefault(s => s.FormatId == f.Id)?.Label, SetSidebarFormat)).ToList();

    // ---- 形式の画面（v0.46.0。2026-10-30 ユーザー希望: ファンサイトから落としたものだけを見る画面をサイドバーに。自分の形式も設定から足せるように一般化） ----

    private readonly List<SidebarFormat> _sidebarFormats = [];

    /// <summary>ファンサイトの形式をサイドバーに出すときの既定の名前。ほかの形式は形式の名前。</summary>
    public static string DefaultSidebarLabel(FolderFormat format) => format.Id == FolderFormats.FanPostsId ? "ファン" : format.Name;

    /// <summary>サイドバーの、ほかの画面の名前（形式の画面に同じ名前は付けない）。</summary>
    private IEnumerable<string> FixedNavLabels => _nav.Where(n => !n.IsFormatPage).Select(n => n.Label);

    /// <summary>
    /// 形式をサイドバーに出す・外す・名前を変える（設定の画面）。label が null なら外す。
    /// 名前が空・ほかの画面と同じなら変えずに理由を出す。
    /// </summary>
    public void SetSidebarFormat(FolderFormat format, string? label)
    {
        var index = _sidebarFormats.FindIndex(s => s.FormatId == format.Id);
        if (label is null)
        {
            if (index >= 0)
                _sidebarFormats.RemoveAt(index);
            StatusText = $"「{format.Name}」をサイドバーから外しました";
        }
        else
        {
            var name = label.Trim();
            var error = name.Length == 0 ? "サイドバーに出す名前を入力してください"
                : FixedNavLabels.Contains(name) || _sidebarFormats.Any(s => s.FormatId != format.Id && s.Label == name) ? $"「{name}」はサイドバーにもうあります。別の名前にしてください"
                : null;
            if (error is not null)
            {
                StatusText = error;
                OnPropertyChanged(nameof(FolderFormatRows)); // 入力を元に戻す
                return;
            }
            if (index >= 0)
                _sidebarFormats[index] = new(format.Id, name);
            else
                _sidebarFormats.Add(new(format.Id, name));
            StatusText = $"サイドバーの「ライブラリ」に「{name}」を出しました（「{format.Name}」の形式のフォルダーにある作品）";
        }
        ApplySidebarFormats();
        SaveSettings();
        OnPropertyChanged(nameof(FolderFormatRows));
    }

    /// <summary>設定どおりに、サイドバーの「画像」のあとへ形式の画面を並べ直す。消した形式の画面は出さない。</summary>
    private void ApplySidebarFormats()
    {
        if (_nav is null)
            return;
        var selected = SelectedNav;
        foreach (var old in _nav.Where(n => n.IsFormatPage).ToList())
            _nav.Remove(old);
        var at = _nav.ToList().FindIndex(n => n.Label == "画像") + 1;
        foreach (var item in _sidebarFormats.Where(s => FolderFormatList.Any(f => f.Id == s.FormatId)))
        {
            var id = item.FormatId;
            _nav.Insert(at++, new NavItem("ライブラリ", item.Label, "", w => w.Policy.FormatId == id, FormatId: id));
        }
        if (selected is { IsFormatPage: true })
            SelectedNav = _nav.FirstOrDefault(n => n.FormatId == selected.FormatId) ?? _nav.First(n => n.Label == "すべて");
    }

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
        if (applyToFolder == "folder" && SelectedItem is FolderItem)
        {
            await SetFolderFormatAsync(format.Id);
            return;
        }
        StatusText = $"形式「{format.Name}」を作りました。フォルダーの右クリックの「形式」から選べます";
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
        await Task.Run(() => _library.DeleteFolderFormat(row.Format));
        await ReloadAsync();
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"形式「{row.Name}」を消しました。走査して反映しました";
    }
}

/// <summary>設定の画面の、形式の 1 行（v0.46.0 からサイドバーに出すか・その名前）。</summary>
public sealed class FolderFormatRow(FolderFormat format, string? sidebarLabel, Action<FolderFormat, string?> setSidebar)
{
    public FolderFormat Format { get; } = format;
    public string Name => Format.Name;
    public IReadOnlyList<string> Templates => Format.Templates;
    public string TemplateText => string.Join("  /  ", Format.Templates);

    /// <summary>自分で作った形式（消せる）。</summary>
    public bool CanDelete => !Format.IsBuiltIn;

    /// <summary>サイドバーに出すか（入れると既定の名前で出す）。</summary>
    public bool ShowInSidebar
    {
        get => sidebarLabel is not null;
        set => setSidebar(Format, value ? ShellViewModel.DefaultSidebarLabel(Format) : null);
    }

    /// <summary>サイドバーに出す名前（入力を終えたときに変える）。</summary>
    public string SidebarLabel
    {
        get => sidebarLabel ?? ShellViewModel.DefaultSidebarLabel(Format);
        set => setSidebar(Format, value);
    }
}
