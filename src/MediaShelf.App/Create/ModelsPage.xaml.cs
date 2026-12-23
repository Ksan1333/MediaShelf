using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>モデルの一覧の行（見出しなら Model は null）。</summary>
public sealed partial class ModelRow(string name, LocalModel? model, KilnUse? use) : ObservableObject
{
    public string Name { get; } = name;

    public LocalModel? Model { get; } = model;

    public bool IsHeading => Model is null;

    public bool IsOn => Model is { Archived: false };

    public string File => Model?.Path ?? "";

    public string Detail => Model is not { } m ? "" : m.Title == Path.GetFileNameWithoutExtension(m.Name) && m.Sidecar is null ? "配布元の情報がありません"
        : string.Join("・", new[] { m.Sidecar?.VersionName, Path.GetFileName(m.Name) }.Where(t => !string.IsNullOrWhiteSpace(t)));

    public string Base => Model?.BaseModel is { Length: > 0 } b ? b : "—";

    public string SizeText => Model is null ? "" : Sizes.Text(Model.Size);

    public long LastUsed => use?.LastUsed ?? 0;

    public int Count => (use?.Images ?? 0) + (use?.Clips ?? 0);

    public string Used => use is null ? "—" : $"{Count:N0} 回・{DateTimeOffset.FromUnixTimeSeconds(use.LastUsed).LocalDateTime:M/d}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMove))]
    public partial bool IsMoving { get; set; }

    [ObservableProperty]
    public partial double Percent { get; set; }

    public bool CanMove => !IsMoving;
}

/// <summary>モデル（2026-12-16）。ComfyUI に置いたもの（ON）と、退避先に移したもの（OFF）をスイッチで行き来させる。</summary>
public partial class ModelsPage : UserControl, ICreatePage, IGalleryPage
{
    public IReadOnlyList<GalleryChoice> Sorts { get; } =
        [new("used", "使った回数", Down: true), new("recent", "最近使った日", Down: true), new("name", "名前"), new("size", "容量", Down: true)];

    public IReadOnlyList<GalleryChoice> Groups { get; } = [new("none", "なし（種類だけで分ける）"), new("genre", "LoRAのジャンル")];

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private List<LocalModel> _models = [];
    private Dictionary<string, KilnUse> _usage = [];
    private readonly Dictionary<string, ModelRow> _moving = new(StringComparer.OrdinalIgnoreCase);
    private bool _shown, _stale = true;

    public ModelsPage(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
        SearchPart.SetResourceReference(StyleProperty, "BarSearch");
        hub.ModelsChanged += OnChanged;
        List.SizeChanged += (_, e) => Resources["FileWidth"] = new GridLength(e.NewSize.Width < 860 ? 0 : 4, GridUnitType.Star); // 狭いときは、名前に場所をゆずる（ファイルの名前は、名前に乗せると出る）。詳細を出すと狭くなる
    }

    public TextBox Search => SearchPart;

    internal Task Loading { get; private set; } = Task.CompletedTask;

    internal Task ReloadAsync() => Loading = LoadAsync();

    internal IEnumerable<ModelRow> Rows => List.Items.Cast<ModelRow>();

    // ---- どのギャラリーでも同じ操作（IGalleryPage） ----

    public string Sort => _hub.Ui<string>("modelsSort") ?? "used";

    private bool Down => _hub.Ui<bool?>("modelsSortDown") ?? Sort != "name";

    bool? IGalleryPage.Descending => Down;

    public void SetSort(string id, bool descending)
    {
        _hub.SaveUi("modelsSort", id);
        _hub.SaveUi("modelsSortDown", descending);
        ShowRows();
        _shell.RefreshGalleryTools();
    }

    private bool ByGenre => _hub.Ui<bool?>("modelsByGenre") ?? true;

    public string Group => ByGenre ? "genre" : "none";

    public void SetGroup(string id)
    {
        _hub.SaveUi("modelsByGenre", id == "genre");
        ShowRows();
        _shell.RefreshGalleryTools();
    }

    public void FillGroupMore(ItemsControl menu)
    {
        if (Untagged is not { Count: > 0 } loras)
            return;
        menu.Items.Add(new Separator());
        CreatePages.Add(menu, $"LoRAのジャンルをCivitaiで調べる（{loras.Count:N0} 個）", () => _ = FillGenresAsync(loras)).IsEnabled = _hub.HasEngine;
    }

    public GalleryLook Look => GalleryLook.List;

    public bool CanReload => true;

    public void Reload() => OnChanged();

    public void OnShown()
    {
        _shown = true;
        _shell.CreateCountText = "";
        if (_stale)
            Loading = LoadAsync();
        else
            ShowRows();
    }

    public void OnHidden() => _shown = false;

    public void Close() => _hub.ModelsChanged -= OnChanged;

    private void OnChanged()
    {
        _stale = true;
        if (_shown)
            Loading = LoadAsync();
    }

    private void OnRecommended(object sender, RoutedEventArgs e) => _shell.OpenGuide("models");

    private async void OnComfyUpdate(object sender, RoutedEventArgs e)
    {
        ComfyUpdateButton.IsEnabled = false;
        await ComfyUpdate.UpdateAsync(_shell, _hub);
        ComfyUpdateButton.IsEnabled = true;
        Loading = LoadAsync();
    }

    private int _loadTurn;
    private string? _comfyVersion;

    private async Task LoadAsync()
    {
        _stale = false;
        var turn = ++_loadTurn;
        (_readingOn, _readingOff) = (true, true);
        if (_models.Count == 0)
            ShowRows(); // 「読み込んでいます」を出す
        try
        {
            await _hub.UpgradeDatabaseAsync();
            var (on, usage, version) = await Task.Run(() => (Read(false), _hub.IsReady ? _hub.Store.Usage() : [], ComfyUpdate.VersionOf(_hub)));
            if (turn != _loadTurn)
                return; // もっと新しい読み込みが始まっている
            (_models, _usage, _comfyVersion, _readingOn) = (CreateHub.WithArchived(on, _models), usage, version, false);
            ShowRows(); // 退避先は遅い外付けのことがあるので、あとから足す
            var off = await Task.Run(() => Read(true));
            if (turn != _loadTurn)
                return;
            _models = [.. on, .. off];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or KilnSettingsBrokenException)
        {
            _stale = true;
            _shell.StatusText = "モデルの一覧を読めませんでした: " + e.Message;
        }
        if (turn != _loadTurn)
            return;
        (_readingOn, _readingOff) = (false, false);
        _stale |= !_hub.IsReady; // 記録をまだ開けなければ、次に開いたときに読み直す
        ShowRows();
    }

    private bool _readingOn, _readingOff;

    private List<LocalModel> Read(bool archived)
    {
        if (!_hub.IsReady)
            return [];
        var genres = _hub.Setting<Dictionary<string, string>>("lora_genres", []); // 自分で決めたジャンル（詳細で選ぶ）
        return [.. _hub.Models.List(archived).Select(m => m.Kind == "LORA" && genres.TryGetValue(CreateHub.LoraKey(m.Name), out var g) ? m with { Genre = g } : m)];
    }

    private void ShowRows()
    {
        var (on, off) = (_models.Where(m => !m.Archived).ToList(), _models.Where(m => m.Archived).ToList());
        OnText.Text = $"{on.Count:N0} 件・{Sizes.Text(on.Sum(m => m.Size))}";
        OffText.Text = off.Count == 0 ? _readingOff ? "読み込んでいます…" : "なし" : $"{off.Count:N0} 件・{Sizes.Text(off.Sum(m => m.Size))}";
        ArchiveText.Text = _hub.IsReady && _hub.Store.ArchiveRoot is { } archive ? archive : "まだ決めていません";
        ArchiveText.ToolTip = ArchiveText.Text;
        var old = ModelFamilies.NeedsNewer([.. on.Where(m => m.Kind == "Checkpoint").Select(m => m.Family)], _comfyVersion);
        ComfyOld.Visibility = old is null ? Visibility.Collapsed : Visibility.Visible;
        ComfyOldText.Text = old is { } need ? $"{ModelFamilies.Label(need.Family)} には ComfyUI の更新が要ります（今は {need.Have}、要るのは {need.Need} 以上）" : "";
        (TabAll.Tag, TabOn.Tag, TabOff.Tag) = ($"{_models.Count:N0}", $"{on.Count:N0}", $"{off.Count:N0}");

        var words = SearchPart.Text.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        var shown = (TabOn.IsChecked == true ? on : TabOff.IsChecked == true ? off : _models).Where(m => words.All(w => Has(m, w))).ToList();
        var rows = new List<ModelRow>();
        var genres = ByGenre;
        foreach (var (kind, _, label) in ModelFiles.Folders)
            foreach (var group in shown.Where(m => m.Kind == kind).GroupBy(m => genres && kind == "LORA" ? m.Genre ?? "そのほか" : "").OrderBy(g => g.Key == "そのほか" ? 1 : 0).ThenBy(g => Array.IndexOf(LoraInfo.Genres, g.Key)))
            {
                var items = Order(group.Select(m => _moving.GetValueOrDefault(m.Path) ?? new ModelRow(m.Title, m, _usage.GetValueOrDefault(KilnStore.UsageKey(m.Name)))));
                rows.Add(new ModelRow($"{(group.Key.Length > 0 ? $"{label}（{group.Key}）" : label)}　{items.Count:N0}", null, null));
                rows.AddRange(items);
            }
        var (picked, at) = ((List.SelectedItem as ModelRow)?.File, Views.ScrollMemory.ScrollerIn(List)?.VerticalOffset ?? 0);
        List.ItemsSource = rows;
        if (picked is { Length: > 0 })
            List.SelectedItem = rows.Find(r => r.File == picked);
        if (words.SequenceEqual(_shownWords)) // ON・OFF や読み直しでは、見ている所から動かさない
            Views.ScrollMemory.ScrollerIn(List)?.ScrollToVerticalOffset(at);
        _shownWords = words;

        Heads.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) = _readingOn || _readingOff && TabOff.IsChecked == true ? ("読み込んでいます…", "モデルのファイルを調べています。外付けのドライブにあると、少しかかります。")
            : words.Length > 0 ? ("合うモデルがありません", "検索の語を変えてください。")
            : !_hub.IsReady || _hub.Store.ModelsRoot is null ? ("モデルのフォルダーがまだありません", "「生成」の準備でComfyUIの場所を決めると、置いてあるモデルがここに並びます。")
            : TabOff.IsChecked == true ? ("OFFのモデルはありません", "使わないモデルのスイッチを切ると、退避先へ移して場所を空けられます。")
            : ("モデルがありません", "「集める」の「サイト」のCivitaiやHugging Faceから、ComfyUIに置けます。");
        if (_shown)
            _shell.CreateCountText = $"{shown.Count:N0} 件・{Sizes.Text(shown.Sum(m => m.Size))}";
    }

    private string[] _shownWords = [];

    private static bool Has(LocalModel m, string word) => m.Title.Contains(word, StringComparison.OrdinalIgnoreCase) || m.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
        || m.BaseModel.Contains(word, StringComparison.OrdinalIgnoreCase) || m.Sidecar?.TrainedWords.Any(t => t.Contains(word, StringComparison.OrdinalIgnoreCase)) == true;

    private List<ModelRow> Order(IEnumerable<ModelRow> rows)
    {
        IOrderedEnumerable<ModelRow> By<T>(Func<ModelRow, T> key, IComparer<T>? comparer = null) => Down ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);
        return Sort switch
        {
            "name" => [.. By(r => r.Name, StringComparer.CurrentCultureIgnoreCase)],
            "size" => [.. By(r => r.Model!.Size)],
            "recent" => [.. By(r => r.LastUsed).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)],
            _ => [.. By(r => r.Count).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)],
        };
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => ShowRows();

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (IsInitialized && _hub is not null)
            ShowRows();
    }

    /// <summary>配布元は分かっているのに、Civitai のタグをまだ取っていない LoRA（ジャンルは名前から推しただけ）。</summary>
    private List<LocalModel> Untagged => [.. _models.Where(m => m is { Kind: "LORA", Sidecar: { ModelId: > 0, Tags: null } })];

    /// <summary>Civitai のタグ（カテゴリー）を付随情報に書き足す。続けて頼みすぎないように、エンジンが 1 つずつ間をあけて聞く。</summary>
    private async Task FillGenresAsync(List<LocalModel> loras)
    {
        if (_fillingGenres)
            return;
        _fillingGenres = true;
        var activity = _shell.BeginActivity("LoRAのジャンルを調べています");
        var filled = 0;
        try
        {
            foreach (var (chunk, at) in loras.Chunk(10).Select((c, i) => (c, i * 10)))
            {
                (activity.Percent, activity.Detail) = (at * 100.0 / loras.Count, $"{at:N0} / {loras.Count:N0} 個");
                filled += (await _hub.CallAsync<Dictionary<string, string>>("materials_fill_tags", new { paths = chunk.Select(m => m.Path) })).Count;
            }
            _shell.StatusText = $"{filled:N0} 個のLoRAのタグを書き足しました" + (filled < loras.Count ? $"（{loras.Count - filled:N0} 個は調べられませんでした）" : "");
        }
        catch (EngineException e) { _shell.StatusText = e.Message; }
        finally
        {
            _fillingGenres = false;
            _shell.EndActivity(activity);
        }
        _hub.RaiseModels();
    }

    private bool _fillingGenres;

    // ---- ON・OFF ----

    private async void OnSwitch(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        if (box.DataContext is not ModelRow row)
            return;
        await SetActiveAsync(row, !row.IsOn);
        box.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.UpdateTarget(); // 移せなかったら、つまみを戻す
    }

    internal async Task SetActiveAsync(ModelRow row, bool active)
    {
        if (row.Model is not { } model || row.IsMoving)
            return;
        if (!active && _hub.Store.ArchiveRoot is null && !PickArchive())
            return;
        (row.Percent, row.IsMoving) = (0, true);
        _moving[model.Path] = row;
        try
        {
            await _hub.Models.SetActiveAsync(model, active, new Progress<double>(p => row.Percent = p * 100));
            _shell.StatusText = active ? $"「{row.Name}」をComfyUIに戻しました" : $"「{row.Name}」を退避先へ移しました";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or KilnSettingsBrokenException)
        {
            _shell.StatusText = $"「{row.Name}」を移せませんでした: {e.Message}";
        }
        finally
        {
            row.IsMoving = false;
            _moving.Remove(model.Path);
        }
        _hub.RaiseModels();
    }

    private void OnArchive(object sender, RoutedEventArgs e) => PickArchive();

    private bool PickArchive()
    {
        if (!_hub.IsReady)
        {
            _shell.StatusText = "先に「生成」の準備をしてください";
            return false;
        }
        if (_shell.PickCreateFolder("使わないモデルを移しておくフォルダーを選ぶ") is not { } folder)
            return false;
        if ((_hub.Models.CheckArchive(folder) ?? _hub.SetSetting("model_archive_dir", folder)) is { } error)
        {
            _shell.StatusText = error;
            return false;
        }
        _hub.RaiseModels();
        return true;
    }

    // ---- 行のメニュー ----

    private void OnRowMore(object sender, RoutedEventArgs e) => OpenMenu((FrameworkElement)sender, atMouse: false);

    private void OnRowMenu(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenMenu((FrameworkElement)sender, atMouse: true);
    }

    private void OpenMenu(FrameworkElement target, bool atMouse)
    {
        if (target.DataContext is not ModelRow { Model: not null } row)
            return;
        List.SelectedItem = row;
        var menu = CreatePages.Menu(target, atMouse);
        FillMenu(menu, row);
        menu.IsOpen = true;
    }

    internal void FillMenu(ContextMenu menu, ModelRow row)
    {
        var model = row.Model!;
        if (!model.Archived && model.Kind is "Checkpoint" or "LORA")
        {
            CreatePages.Add(menu, model.Kind == "LORA" ? "このLoRAを足して生成" : "このモデルで生成", () => _shell.OpenGenerate(model.Kind == "LORA"
                ? new GeneratePreset { Label = row.Name, AddLora = (model.Name, model.Sidecar?.TrainedWords ?? []) }
                : new GeneratePreset { Label = row.Name, Checkpoint = model.Name, BaseModel = CreatePages.BaseOf(model) }));
            menu.Items.Add(new Separator());
        }
        CreatePages.Add(menu, model.Archived ? "ONにする（ComfyUIに戻す）" : "OFFにする（退避先へ移す）", () => _ = SetActiveAsync(row, model.Archived)).IsEnabled = row.CanMove;
        CreatePages.Add(menu, "ファイルの場所を開く", () => _shell.ShowPlaceOf(model.Path));
        CreatePages.Add(menu, "ファイル名をコピー", () => _shell.StatusText = CreatePages.CopyText(Path.GetFileName(model.Path), "ファイル名"));
        if (model.Sidecar?.TrainedWords is { Length: > 0 } words)
            CreatePages.Add(menu, "トリガー語をコピー", () => _shell.StatusText = CreatePages.CopyText(string.Join(", ", words), "トリガー語"));
        if (model.Sidecar is { Url.Length: > 0 } sidecar)
            CreatePages.Add(menu, "配布元のページを開く", () => CreatePages.OpenUrl(sidecar.Url));
        CreatePages.Add(menu, "配布元の情報を調べる（照合）", () => _ = IdentifyAsync(row)).IsEnabled = _hub.HasEngine;
        menu.Items.Add(new Separator());
        CreatePages.Add(menu, "削除（ごみ箱に入れる）", () => _ = DeleteAsync(row)).IsEnabled = row.CanMove;
    }

    /// <summary>ファイルのハッシュで Civitai に問い合わせ、名前・トリガー語・配布元を付随情報に書く（生成エンジンに頼む）。</summary>
    private async Task IdentifyAsync(ModelRow row)
    {
        _shell.StatusText = $"「{row.Name}」の配布元を調べています…";
        try
        {
            var found = await _hub.CallAsync<System.Text.Json.JsonElement>("identify_model", new { path = row.Model!.Path });
            _shell.StatusText = found.ValueKind == System.Text.Json.JsonValueKind.Object ? "配布元の情報を書き足しました" : "Civitaiには見つかりませんでした";
        }
        catch (EngineException e) { _shell.StatusText = e.Message; }
        _hub.RaiseModels();
    }

    private async Task DeleteAsync(ModelRow row)
    {
        if (!_shell.ConfirmCreate($"「{row.Name}」を削除しますか？", "モデルのファイルと付随情報をごみ箱に入れます。", [row.File, row.SizeText], "ごみ箱に入れる"))
            return;
        string? error = null;
        var failed = await _hub.TryAsync(() => Task.Run(() => error = _hub.Models.Delete(row.Model!)));
        _shell.StatusText = failed ?? error ?? $"「{row.Name}」をごみ箱に入れました";
        _hub.RaiseModels();
    }
}
