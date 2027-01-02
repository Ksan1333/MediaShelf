using MediaShelf.Collecting;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MediaShelf.App.Collect;

/// <summary>設定。変更はその場で保存する。</summary>
public partial class SettingsPanel : UserControl
{
    readonly Store store;
    readonly string dataFolder;
    readonly Action<string> status;
    bool loading;

    /// <summary>保存先が変わったとき。</summary>
    public event Action? Saved;

    /// <summary>入れるメディアを選ぶのに使う（なければ、入れ先の行を出さない）。</summary>
    readonly ViewModels.ShellViewModel? shell;

    public SettingsPanel(Store store, string dataFolder, Action<string> status, ViewModels.ShellViewModel? shell = null)
    {
        InitializeComponent();
        this.shell = shell;
        this.store = store;
        this.dataFolder = dataFolder;
        this.status = status;
        DataRow.Note = dataFolder;
        LoadValues();
        IsVisibleChanged += (_, _) => { if (IsVisible) { LoadValues(); LookForDlsiteMoves(); _ = CountStoppedAsync(); } };
    }

    public void LoadValues()
    {
        loading = true;
        LoadSavePlaces();
        LoadExtensions();
        LoadTemplate();
        var numbered = store.GetSetting(SettingKeys.YouTubeOnExisting) == "number";
        ExistingNumber.IsChecked = numbered;
        ExistingSkip.IsChecked = !numbered;
        LoadCookies();
        JapaneseAudioToggle.IsChecked = store.GetSetting(SettingKeys.YouTubeJapaneseAudio) != "false";
        AskToggle.IsChecked = store.GetSetting(SettingKeys.AskSavePath) == "true";
        PdfToggle.IsChecked = store.GetSetting(SettingKeys.SaveAsPdf) == "true";
        StopToggle.IsChecked = store.StopsOftenDeleted;
        ArchiveBox.Text = store.GetSetting(SettingKeys.ArchivePath) ?? "";
        YtDlpBox.Text = store.GetSetting(SettingKeys.YtDlpPath) ?? "";
        FfmpegBox.Text = store.GetSetting(SettingKeys.FfmpegPath) ?? "";
        OwnToolsToggle.IsChecked = UsesOwnTools();
        ShowOwnTools(OwnToolsToggle.IsChecked == true);
        ShowKeyState();
        loading = false;
    }

    static string Clean(string text) => text.Trim().Trim('"');

    // ───── サイトの入れ先 ─────

    /// <summary>入れ先の選び方 1 つ（任せる・メディア・指定した場所・場所を選ぶ）。</summary>
    sealed record PlaceChoice(string Label, string? MediaId = null, bool IsFolder = false, bool Picks = false);

    readonly Dictionary<string, ComboBox> places = [];

    void LoadSavePlaces()
    {
        if (shell is null) return;
        if (places.Count == 0)
        {
            var at = 0;
            foreach (var (source, name, _) in ViewModels.ShellViewModel.SaveSources)
            {
                var box = new ComboBox { MinWidth = 220, MaxWidth = 360, DisplayMemberPath = nameof(PlaceChoice.Label), Tag = source };
                System.Windows.Automation.AutomationProperties.SetName(box, name + " の保存先");
                box.SelectionChanged += OnPlaceChanged;
                SaveRows.Children.Insert(at++, new Views.SettingsRow { Header = name, Content = box });
                places[source] = box;
            }
        }
        foreach (var (source, box) in places)
        {
            var auto = shell.AutoSaveMedia(source);
            var items = new List<PlaceChoice> { new(auto is null ? "おまかせ" : $"おまかせ（{auto.Name}）") };
            items.AddRange(shell.SaveMediaChoices.Select(m => new PlaceChoice(m.Name, m.MediaId)));
            var chosen = store.GetSetting(SettingKeys.SaveMediaFor(source));
            var follows = ViewModels.ShellViewModel.FollowsDlsite(store, source);
            if (follows) items.Insert(0, new("DLsite と同じ", IsFolder: true));
            var folder = store.GetSetting(SettingKeys.SaveFolderFor(source)) ?? (chosen is null && !follows ? store.GetSetting(SettingKeys.SaveFolder) : null);
            if (folder is not null) items.Add(new(CollectView.Shorten(folder), IsFolder: true));
            items.Add(new("別のフォルダーを指定…", Picks: true));
            var first = box.ItemsSource is null;
            box.ItemsSource = items;
            box.ToolTip = folder ?? FileNames.ResolveFolder(store, source);
            box.SelectedItem = follows ? items[0] : folder is not null ? items.First(i => i.IsFolder) : items.FirstOrDefault(i => i.MediaId == chosen && i.MediaId is not null) ?? items[0];
            if (first) // 2027-01-02: おまかせのままのサイトは、詳しい設定に畳む（自分で決めたものだけを出しておく）
                Views.SettingsSearch.SetDetail((DependencyObject)box.Parent, chosen is null && folder is null && !follows);
        }
    }

    async void OnPlaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || shell is null || sender is not ComboBox { Tag: string source, SelectedItem: PlaceChoice choice }) return;
        if (choice.Picks) SavePlaceMenu.PickFolder(Window.GetWindow(this), store, source, status);
        else if (!choice.IsFolder) await shell.SetSaveMediaAsync(store, source, choice.MediaId);
        loading = true;
        LoadSavePlaces();
        loading = false;
        Saved?.Invoke();
    }

    void OnOwnToolsChanged(object sender, RoutedEventArgs e) => ShowOwnTools(OwnToolsToggle.IsChecked == true);

    void ShowOwnTools(bool show)
    {
        Views.SettingsSearch.SetOnlyWhenSearched(YtDlpRow, !show);
        Views.SettingsSearch.SetOnlyWhenSearched(FfmpegRow, !show);
    }

    /// <summary>MediaShelf が入れたもの（データの場所の tools）ではない道具を指定しているか。</summary>
    bool UsesOwnTools() => new[] { SettingKeys.YtDlpPath, SettingKeys.FfmpegPath }.Select(store.GetSetting).OfType<string>()
        .Any(p => !string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), "tools", StringComparison.OrdinalIgnoreCase));

    bool lookedForMoves;

    /// <summary>前の形で保存した DLsite の作品があるときだけ、移す行を出す（裏で 1 回だけ探す）。</summary>
    async void LookForDlsiteMoves()
    {
        if (lookedForMoves) return;
        lookedForMoves = true;
        try
        {
            if ((await Task.Run(() => DlsiteMoves.Plan(store))).Count > 0) Views.SettingsSearch.SetOnlyWhenSearched(DlsiteMoveRow, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
    }

    /// <summary>
    /// 前の形で保存した DLsite の作品を移す処理（MediaShelf のライブラリの作品も同じ作品のまま新しい場所へ付け替える。
    /// ShellViewModel.MoveDlsiteWorksAsync）。なければ移すだけ。
    /// </summary>
    public Func<IReadOnlyList<DlsiteMove>, Task<(List<DlsiteMove> Moved, List<string> Errors)>>? DlsiteMover { get; set; }

    /// <summary>
    /// 「一覧を見て移す」: 前の形（作者^名前\作品名）で保存した DLsite の作品を探し、何をどこへ移すかの一覧を見せてから移す
    /// （2026-11-29 ユーザーの回答「今までの分は新しい形に移す」。ADR 0011）。探す・移すは裏で行う。
    /// </summary>
    async void OnMoveDlsiteWorks(object sender, RoutedEventArgs e)
    {
        DlsiteMoveButton.IsEnabled = false;
        try
        {
            var moves = await Task.Run(() => DlsiteMoves.Plan(store));
            if (moves.Count == 0)
            {
                status("前の形（作者^名前\\作品名）で保存した DLsite の作品はありません。");
                return;
            }
            var chosen = DlsiteMoveDialog.Show(Window.GetWindow(this), moves);
            if (chosen.Count == 0)
            {
                status("DLsite の作品は移しませんでした。");
                return;
            }
            status($"DLsite の作品 {chosen.Count} 件を移しています…");
            var (moved, errors) = await (DlsiteMover?.Invoke(chosen) ?? Task.Run(() => DlsiteMoves.Apply(store, chosen)));
            status($"DLsite の作品 {moved.Count} 件を「Dlsite\\[サークル名] 作品名」へ移しました。"
                + (errors.Count > 0 ? $"（{errors.Count} 件は使用中などで移せませんでした：{string.Join("・", errors.Take(3))}）" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                   or Microsoft.Data.Sqlite.SqliteException)
        {
            status("DLsite の作品を移せませんでした：" + ex.Message);
        }
        finally
        {
            DlsiteMoveButton.IsEnabled = true;
        }
    }

    // ───── 整理でよく消す作者 ─────

    void OnStopChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        var on = StopToggle.IsChecked == true;
        store.SetSetting(SettingKeys.StopOftenDeleted, on ? null : "false");
        status(on ? "新着の整理でよく消す作者の作品は、保存を始める前に止めるようにしました。" : "作者で止めずに、頼んだ作品を全部保存するようにしました。");
        _ = CountStoppedAsync();
    }

    /// <summary>一覧の行に、止めている作者の数を出す（数えるのは裏で）。</summary>
    internal async Task CountStoppedAsync()
    {
        List<AuthorVerdict> authors;
        try { authors = await Task.Run(store.GetStoppedAuthors); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return; } // 使用中：次に開いたときに
        var count = authors.Count(a => a.Stops);
        StopButton.IsEnabled = authors.Count > 0;
        StopRow.Note = count == 0 ? "まだいません" : store.StopsOftenDeleted ? $"{count:N0} 人の作品を止めています" : $"{count:N0} 人（今は止めていません）";
    }

    async void OnShowStopped(object sender, RoutedEventArgs e)
    {
        try
        {
            var authors = await Task.Run(store.GetStoppedAuthors);
            StoppedAuthorsDialog.Show(Window.GetWindow(this), authors, ChooseAuthor);
            await CountStoppedAsync();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            status("作者の一覧を読めませんでした：" + ex.Message);
        }
    }

    internal void ChooseAuthor(AuthorVerdict author, bool stop)
    {
        store.ChooseAuthor(author, stop);
        status(stop ? $"「{author.Name}」の作品は保存しません。" : $"「{author.Name}」の作品は、これから止めずに保存します。");
    }

    void OnJapaneseAudioChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        var on = JapaneseAudioToggle.IsChecked == true;
        store.SetSetting(SettingKeys.YouTubeJapaneseAudio, on ? null : "false");
        status(on ? "YouTube で日本語の吹き替えがあれば、元の版と日本語版の2本を保存するようにしました。" : "YouTube は元の音声の1本だけを保存するようにしました。");
    }

    void OnAskChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        store.SetSetting(SettingKeys.AskSavePath, AskToggle.IsChecked == true ? "true" : null);
        status(AskToggle.IsChecked == true ? "保存のたびに保存先を選ぶようにしました。" : "決めた保存先に自動で保存するようにしました。");
        Saved?.Invoke();
    }

    void OnPdfChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        var on = PdfToggle.IsChecked == true;
        store.SetSetting(SettingKeys.SaveAsPdf, on ? "true" : null);
        status(on ? "これから保存する hitomi.la・nhentai・Pawchive の作品を、PDF にまとめるようにしました。" : "hitomi.la・nhentai・Pawchive の作品を、届いたままの形で保存するようにしました。");
    }

    async void OnOpenData(object sender, RoutedEventArgs e) => await OpenAsync(dataFolder);

    async Task OpenAsync(string folder)
    {
        if (!await Task.Run(() => Directory.Exists(folder))) { status("フォルダが見つかりません：" + folder); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    // ───── YouTube のファイル名 ─────

    public sealed record TemplateItem(string Template, string Label)
    {
        public override string ToString() => Template;
    }

    void LoadTemplate()
    {
        if (TemplateBox.ItemsSource is null)
            TemplateBox.ItemsSource = YtDlpDownload.Templates.Select(t => new TemplateItem(t.Template, t.Label)).ToList();
        var current = store.GetSetting(SettingKeys.YouTubeTemplate) ?? YtDlpDownload.DefaultTemplate;
        var match = ((List<TemplateItem>)TemplateBox.ItemsSource).FirstOrDefault(i => i.Template == current);
        if (match != null) TemplateBox.SelectedItem = match;
        else { TemplateBox.SelectedItem = null; TemplateBox.Text = current; }
        ShowTemplateNote(current);
    }

    /// <summary>
    /// 候補を選んだときも、自分で書き換えたときも、欄の文字をそのまま保存する。
    /// （編集できる ComboBox は、書き換えても前に選んだ候補が SelectedItem に残るため、選択状態では判断しない）
    /// </summary>
    void OnTemplateTextChanged(object sender, TextChangedEventArgs e)
    {
        if (loading) return;
        var template = TemplateBox.Text.Trim();
        if (!YtDlpDownload.IsValidTemplate(template, out var error))
        {
            TemplateNote.Text = "保存していません：" + error;
            return;
        }
        var stored = store.GetSetting(SettingKeys.YouTubeTemplate) ?? YtDlpDownload.DefaultTemplate;
        ShowTemplateNote(template);
        if (template == stored) return;
        store.SetSetting(SettingKeys.YouTubeTemplate, template == YtDlpDownload.DefaultTemplate ? null : template);
        status("YouTube のファイル名を保存しました：" + template);
    }

    void OnExistingChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        var numbered = ExistingNumber.IsChecked == true;
        store.SetSetting(SettingKeys.YouTubeOnExisting, numbered ? "number" : null);
        status(numbered ? "同じ名前のファイルがあるときは、番号を付けて保存します。" : "同じ名前のファイルがあるときは、ダウンロードしません。");
    }

    // ───── YouTube のログイン（cookie） ─────

    public sealed record CookieChoice(string? Value, string Label);

    void LoadCookies()
    {
        if (CookieBox.ItemsSource is null)
            CookieBox.ItemsSource = new List<CookieChoice> { new(null, "使わない"), new(YtDlpDownload.AppBrowserCookies, "MediaShelf のブラウザでログイン（おすすめ）") }
                .Concat(YtDlpDownload.CookieBrowsers.Select(b => new CookieChoice(b.Name, b.Label + " から読み込む")))
                .Append(new CookieChoice("file", "cookies.txt ファイルを使う"))
                .ToList();
        var mode = store.GetSetting(SettingKeys.YouTubeCookies);
        var items = (List<CookieChoice>)CookieBox.ItemsSource;
        CookieBox.SelectedItem = items.FirstOrDefault(i => i.Value == mode) ?? items[0];
        CookieFileBox.Text = store.GetSetting(SettingKeys.YouTubeCookiesFile) ?? "";
        ShowCookieNote();
    }

    void ShowCookieNote()
    {
        var mode = (CookieBox.SelectedItem as CookieChoice)?.Value;
        CookieFilePanel.Visibility = mode == "file" ? Visibility.Visible : Visibility.Collapsed;
        YouTubeLoginButton.Visibility = mode == YtDlpDownload.AppBrowserCookies && OpenInBrowser is not null ? Visibility.Visible : Visibility.Collapsed;
        CookieNote.Text = mode switch
        {
            null => "年齢制限の動画は保存できません。回線によっては「ボットと判定」されて保存できないことがあります。",
            YtDlpDownload.AppBrowserCookies => "「YouTube にログイン」を押すと Google のログインのページが開きます。ログインしたら、あとは保存のたびにその cookie を使います（ログイン状態はサイトの画面と共通です）。"
                + "アクセスが多いとアカウントが制限されることがあるので、大量に保存するときは普段使わないアカウントがおすすめです。",
            "file" => File.Exists(store.GetSetting(SettingKeys.YouTubeCookiesFile) ?? "") ? "保存のたびに、このファイルの写しを yt-dlp に渡します（元のファイルは書き換えません）。"
                : "cookies.txt を指定してください。",
            "firefox" => "Firefox で YouTube にログインしておいてください。",
            _ => "このブラウザを閉じてから保存してください（起動中は読めないことがあります）。読めないときは Firefox か cookies.txt に切り替えてください。",
        };
    }

    void OnCookieChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || CookieBox.SelectedItem is not CookieChoice c) return;
        store.SetSetting(SettingKeys.YouTubeCookies, c.Value);
        ShowCookieNote();
        status(c.Value is null ? "YouTube の cookie を使わないようにしました。" : $"YouTube の cookie：{c.Label}");
    }

    /// <summary>ログインのページを集めるの画面で開く（設定の画面を置いた側が渡す。渡されなければ「YouTube にログイン」を出さない）。</summary>
    public Action<string>? OpenInBrowser
    {
        get => openInBrowser;
        set { openInBrowser = value; ShowCookieNote(); }
    }
    Action<string>? openInBrowser;

    void OnYouTubeLogin(object sender, RoutedEventArgs e)
    {
        OpenInBrowser?.Invoke(YtDlpDownload.LoginUrl);
        status("YouTube（Google）のログインのページを開きました。ログインしたら、保存を「再開」してください。");
    }

    void OnPickCookies(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "cookies.txt (*.txt)|*.txt|すべてのファイル (*.*)|*.*" };
        if (File.Exists(CookieFileBox.Text)) d.InitialDirectory = Path.GetDirectoryName(CookieFileBox.Text);
        if (d.ShowDialog(Window.GetWindow(this)) != true) return;
        CookieFileBox.Text = d.FileName;
        SaveCookieFile();
    }

    void OnCookieFileEdited(object sender, RoutedEventArgs e)
    {
        if (!loading) SaveCookieFile();
    }

    void SaveCookieFile()
    {
        var value = Clean(CookieFileBox.Text);
        if (value == (store.GetSetting(SettingKeys.YouTubeCookiesFile) ?? "")) return;
        if (value.Length > 0 && !File.Exists(value)) { status("cookies.txt が見つからないため保存していません：" + value); return; }
        store.SetSetting(SettingKeys.YouTubeCookiesFile, value);
        ShowCookieNote();
        status(value.Length > 0 ? "cookies.txt の場所を保存しました。" : "cookies.txt の指定を外しました。");
    }

    void ShowTemplateNote(string template)
    {
        // 例：yt-dlp に渡すテンプレートを、見本の値で置き換えて見せる
        var sample = template.Replace("%(title)s", "動画のタイトル").Replace("%(id)s", "AbCdEfGhIjK")
            .Replace("%(uploader)s", "投稿者名").Replace("%(upload_date>%Y-%m-%d)s", "2026-11-06").Replace("%(ext)s", "mp4");
        TemplateNote.Text = "例：再生リスト名" + System.IO.Path.DirectorySeparatorChar + sample;
    }

    // ───── ファイル ─────

    void OnPickArchive(object sender, RoutedEventArgs e) => PickFile(ArchiveBox, "テキスト (*.txt)|*.txt|すべてのファイル (*.*)|*.*");
    void OnPickYtDlp(object sender, RoutedEventArgs e) => PickFile(YtDlpBox, "yt-dlp|yt-dlp*.exe|実行ファイル (*.exe)|*.exe");
    void OnPickFfmpeg(object sender, RoutedEventArgs e) => PickFile(FfmpegBox, "ffmpeg|ffmpeg*.exe|実行ファイル (*.exe)|*.exe");

    void PickFile(TextBox box, string filter)
    {
        var d = new OpenFileDialog { Filter = filter };
        if (File.Exists(box.Text)) d.InitialDirectory = Path.GetDirectoryName(box.Text);
        if (d.ShowDialog(Window.GetWindow(this)) != true) return;
        box.Text = d.FileName;
        SaveFile(box);
    }

    void OnFileEdited(object sender, RoutedEventArgs e)
    {
        if (!loading) SaveFile((TextBox)sender);
    }

    void SaveFile(TextBox box)
    {
        var (key, name, exe) = box == ArchiveBox ? (SettingKeys.ArchivePath, "archive.txt", false)
            : box == YtDlpBox ? (SettingKeys.YtDlpPath, "yt-dlp", true)
            : (SettingKeys.FfmpegPath, "ffmpeg", true);
        var value = Clean(box.Text);
        if (value == (store.GetSetting(key) ?? "")) return;
        if (value.Length > 0 && (!File.Exists(value) || exe && !value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            status($"{name} のファイルが見つからないため保存していません：{value}");
            return;
        }
        store.SetSetting(key, value);
        status($"{name} の場所を保存しました。");
    }

    // ───── 外部ツールの自動入手 ─────

    async void OnInstallTools(object sender, RoutedEventArgs e)
    {
        InstallToolsButton.IsEnabled = false;
        var progress = new Progress<string>(text => { InstallRow.Note = text; status(text); });
        var done = new List<string>();
        try
        {
            var ytdlp = await Task.Run(() => Downloads.ToolInstaller.InstallYtDlpAsync(dataFolder, progress, CancellationToken.None));
            store.SetSetting(SettingKeys.YtDlpPath, ytdlp);
            done.Add("yt-dlp");
            var ffmpeg = await Task.Run(() => Downloads.ToolInstaller.InstallFfmpegAsync(dataFolder, progress, CancellationToken.None));
            store.SetSetting(SettingKeys.FfmpegPath, ffmpeg);
            done.Add("ffmpeg");
            InstallRow.Note = "入手しました：" + Downloads.ToolInstaller.ToolsFolder(dataFolder);
            status("yt-dlp と ffmpeg を入手し、場所を設定しました。");
        }
        catch (Exception ex)
        {
            var msg = (done.Count > 0 ? string.Join("・", done) + " は入手済み。" : "") + "入手できませんでした：" + ex.Message;
            InstallRow.Note = msg;
            status(msg);
        }
        finally
        {
            InstallToolsButton.IsEnabled = true;
            LoadValues();
        }
    }

    // ───── API キー ─────

    void OnSaveKey(object sender, RoutedEventArgs e)
    {
        var key = KeyBox.Password.Trim();
        if (key.Length == 0) { status("APIキーを入力してください。"); return; }
        try
        {
            CredentialStore.Write(key);
            KeyBox.Password = "";
            status("APIキーを Windows 資格情報マネージャーに保存しました。");
        }
        catch (Exception ex)
        {
            status("APIキーを保存できません：" + ex.Message);
        }
        ShowKeyState();
    }

    void OnDeleteKey(object sender, RoutedEventArgs e)
    {
        CredentialStore.Delete();
        status("APIキーを削除しました。");
        ShowKeyState();
    }

    void ShowKeyState() =>
        KeyState.Text = CredentialStore.Read() is null ? "状態：未保存" : "状態：保存済み（変更するときは新しいキーを入力して保存）";
}
