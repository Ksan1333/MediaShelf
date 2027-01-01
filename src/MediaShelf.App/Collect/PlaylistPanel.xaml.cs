using MediaShelf.Collecting;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using Microsoft.Win32;
using MediaShelf.App.Collect.Ui;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace MediaShelf.App.Collect;

/// <summary>YouTube の再生リスト（設計書§2）。差分確認は手動。保存は yt-dlp で1本ずつ。</summary>
public partial class PlaylistPanel : UserControl
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    const int TilePage = 120;
    const string ViewKey = "youtube_video_view";

    readonly Store store;
    readonly DownloadService downloads;
    readonly string dataFolder;
    readonly Action<string> status;
    readonly HashSet<string> metaTried = new(StringComparer.Ordinal);
    readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    Dictionary<string, PlaylistMeta> meta;
    IReadOnlyList<YouTubeCandidate> candidates = [];
    /// <summary>右側に表示中の動画（archive にない動画か、選んだ再生リストの動画すべて）。</summary>
    List<VideoRow> videoRows = [];
    /// <summary>archive にない動画（カードの「未保存 n本」の計算に使う）。</summary>
    List<VideoRow> candidateRows = [];
    HashSet<string> archiveIds = new(StringComparer.Ordinal);
    /// <summary>
    /// 確認済み（保存しない）にした動画（2026-11-15 ユーザー希望「保存したくない YouTube 動画はスキップできるようにできませんか」
    /// 「DLしたくないボタンというか確認済みボタンでもいいかもしれません」）。
    /// </summary>
    HashSet<string> skipIds = new(StringComparer.Ordinal);
    /// <summary>確認済みにした動画（archive にないもの）。</summary>
    List<VideoRow> skippedRows = [];
    /// <summary>右側に確認済みにした動画を出している。</summary>
    bool showSkipped;
    /// <summary>カードで選んだ再生リスト。null なら archive にない動画すべて。</summary>
    string? selectedList;
    int tilesShown = TilePage;

    CancellationTokenSource? syncCancel;
    string? syncingId;
    string syncDetail = "";
    HashSet<string> syncFinished = new(StringComparer.Ordinal);
    /// <summary>いま確認しているリスト（全部か、カードで選んだ1件）。</summary>
    HashSet<string> syncTargets = new(StringComparer.Ordinal);
    bool syncing;

    /// <summary>再生リストの取得方法。APIキーがあれば YouTube Data API、なければ yt-dlp。</summary>
    sealed record Backend(string Name,
        Func<string, IProgress<string>, CancellationToken, Task<IReadOnlyList<PlaylistEntry>>> Items,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<PlaylistMeta>>> Meta);

    /// <summary>再生リスト1件のカード。</summary>
    public sealed record ListCard(string Input, string? Id, string Title, string SubText, string StatusText,
        string? Thumbnail, string CountText, string? ErrorText, bool IsBusy, int Savable, bool CanSync = false, bool IsSelected = false)
    {
        public bool IsValid => Id != null;
        public bool HasCount => CountText.Length > 0;
        public bool HasError => !string.IsNullOrEmpty(ErrorText);
        public bool CanSave => Savable > 0;
        public string SaveText => $"未保存の {Savable}本を保存";
    }

    /// <summary>archive.txt にない動画1本。</summary>
    public sealed record VideoRow(string VideoId, string Title, string BadgeText, string BadgeColor, string ListsText,
        IReadOnlyList<string> Lists, bool CanSave, bool IsSkipped = false, string DurationText = "", bool CanRedownload = false, bool IsSaved = false)
    {
        public bool HasDuration => DurationText.Length > 0;
        /// <summary>YouTube が公開しているサムネイル（320×180）。</summary>
        public string ThumbUrl => $"https://i.ytimg.com/vi/{VideoId}/mqdefault.jpg";
        public bool HasBadge => BadgeText.Length > 0;
    }

    public PlaylistPanel(Store store, DownloadService downloads, string dataFolder, Action<string> status)
    {
        InitializeComponent();
        this.store = store;
        this.downloads = downloads;
        this.dataFolder = dataFolder;
        this.status = status;
        meta = store.GetPlaylistMeta();
        // YouTube の画面はブラウザーではないので、見つかった一覧は既定のブラウザーで見る（気に入ったものの URL を、下の欄に入れて保存する）
        SearchHost.Content = Search = new SiteSearchBar(Sources.YouTube, "YouTube", "見つかったものは、既定のブラウザーで開きます") { Open = url => OpenOutside(url), Status = status };
        DataObject.AddPastingHandler(AddBox, OnPaste);
        if (store.GetSetting(ViewKey) == "list") SetVideoMode(tiles: false);

        // ダウンロードの状態が変わったら、サムネイルのバッジと「未保存 n本」を更新する
        refreshTimer.Tick += (_, _) => { refreshTimer.Stop(); _ = ReloadCandidatesAsync(); };
        downloads.Changed += (source, _) =>
        {
            // 見えていないときは何もしない（表示されたときに読み直す）
            if (source != Sources.YouTube || !IsVisible) return;
            refreshTimer.Stop();
            refreshTimer.Start();
        };
        // 設定画面でAPIキー・yt-dlp・保存先を変えて戻ってきたときにも更新する
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible) return;
            RefreshFolder();
            await ReloadCandidatesAsync();
            await FetchMissingMetaAsync();
        };
        RefreshFolder();
        ShowMethod();
        WhenRead = ReloadCandidatesAsync(); // 読み終わるまで、空の案内は出さない
    }

    /// <summary>言葉で探す段。</summary>
    internal SiteSearchBar Search { get; }

    /// <summary>探した一覧を開く（テストで差し替える）。</summary>
    internal Action<string> OpenOutside { get; set; } = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    // ───────────── 再生リストの登録（入力内容は1行1件で保存） ─────────────

    List<string> InputLines() =>
        (store.GetSetting(SettingKeys.PlaylistInput) ?? string.Join("\n", store.GetPlaylists().Select(p => p.Input)))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    void SaveInputLines(List<string> lines) =>
        store.SetSetting(SettingKeys.PlaylistInput, lines.Count == 0 ? null : string.Join("\n", lines));

    List<(string Line, string? Id, string? Error)> ParseInput() =>
        InputLines().Select(line => PlaylistInput.TryParse(line, out var id, out var error)
            ? (line, (string?)id, (string?)null) : (line, null, error)).ToList();

    void OnAdd(object sender, RoutedEventArgs e) => AddLines(AddBox.Text);

    void OnAddKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { AddLines(AddBox.Text); e.Handled = true; }
    }

    // 複数行を貼り付けたときは、まとめて追加する
    void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is string text && text.Contains('\n'))
        {
            e.CancelCommand();
            AddLines(text);
        }
    }

    /// <summary>再生リストの URL は登録し、動画の URL はそのまま保存する（上の段の URL の欄からも呼ぶ）。</summary>
    public async void AddLines(string text)
    {
        var lines = InputLines();
        var known = ParseInput().Where(p => p.Id != null).Select(p => p.Id!).ToHashSet(StringComparer.Ordinal);
        int added = 0;
        var errors = new List<string>();
        var videos = new List<string>();
        foreach (var raw in text.Split(['\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            // 動画のURL（list= なし）は、再生リストに登録せずそのまま保存する
            if (VideoInput.TryParse(raw, out var videoId)) { if (!videos.Contains(videoId)) videos.Add(videoId); continue; }
            if (!PlaylistInput.TryParse(raw, out var id, out var error)) { errors.Add(error!); continue; }
            if (!known.Add(id)) continue;
            lines.Add(raw.Trim());
            added++;
        }
        SaveInputLines(lines);
        AddBox.Text = "";
        if (errors.Count > 0) Show(InfoBarSeverity.Warning, "追加できなかった行があります", string.Join("\n", errors.Take(3)));
        else if (added == 0 && videos.Count == 0 && text.Trim().Length > 0) status("すでに登録済みの再生リストです。");
        if (videos.Count > 0) SaveVideos(videos);
        RefreshCards();
        await FetchMissingMetaAsync();
    }

    /// <summary>「音声だけ保存」がオンか。</summary>
    bool AudioOnly => AudioOnlyBox.IsChecked == true;

    /// <summary>URL を直接入力した動画を保存する。保存先は YouTube の保存先そのもの（再生リスト名のフォルダは作らない）。</summary>
    void SaveVideos(List<string> ids)
    {
        if (!ReadyToSave() || !ConfirmMany(ids.Count)) return;
        int queued = 0, queuedAlready = 0, unavailable = 0;
        var saved = new List<string>();
        var audio = AudioOnly;
        EnqueueResult Add(string id, bool force) => downloads.Enqueue(Sources.YouTube, id, Sources.CanonicalUrl(Sources.YouTube, id), null,
            force: force, thumbnailUrl: $"https://i.ytimg.com/vi/{id}/mqdefault.jpg", audioOnly: audio);
        foreach (var id in ids)
        {
            switch (Add(id, force: false))
            {
                case EnqueueResult.Added: queued++; break;
                case EnqueueResult.AlreadySaved: saved.Add(id); break;
                case EnqueueResult.AlreadyQueued: queuedAlready++; break;
                case EnqueueResult.Unavailable: unavailable++; break;
            }
        }
        // 保存済みの動画は、黙って飛ばさずにもう一度ダウンロードするか聞く
        // （2026-11-15 ユーザー報告「過去にダウンロードした動画を再ダウンロードしようとすると、いくら「追加」って押してもダウンロードされない」）
        if (saved.Count > 0 && ConfirmRedownload(saved.Count, audio))
        {
            foreach (var id in saved) if (Add(id, force: true) == EnqueueResult.Added) queued++;
            saved.Clear();
        }
        RefreshVideos();
        var notes = new List<string>();
        if (saved.Count > 0) notes.Add($"保存済み {saved.Count}本");
        if (queuedAlready > 0) notes.Add($"予約済み {queuedAlready}本");
        if (unavailable > 0) notes.Add($"取得できなかった動画 {unavailable}本（「ダウンロード」の欄の「取れなかったもの」から、もう一度保存できます）");
        var skipped = notes.Count > 0 ? $"（{string.Join("、", notes)}は飛ばしました）" : "";
        status(queued > 0 ? $"動画 {queued}本の保存{(audio ? "（音声だけ）" : "")}を予約しました{skipped}。進み具合は右の「ダウンロード」の欄で確認できます。"
            : $"保存を予約した動画はありません{skipped}。");
    }

    void OnRemoveList(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ListCard card) return;
        var lines = InputLines();
        lines.Remove(card.Input);
        SaveInputLines(lines);
        status($"「{card.Title}」を一覧から外しました（次に差分を確認したときに登録からも外れます）。");
        RefreshCards();
    }

    // ───────────── 取得方法とリストの情報 ─────────────

    Backend? ChooseBackend()
    {
        if (CredentialStore.Read() is { } key)
        {
            var api = new YouTubeClient(Http, key);
            return new("YouTube Data API（APIキー）", (id, p, ct) => api.GetPlaylistItemsAsync(id, p, ct), (ids, ct) => api.GetPlaylistMetaAsync(ids, ct));
        }
        if (YtDlpExe() is { } exe)
        {
            var y = new YtDlpPlaylistClient(exe);
            return new("yt-dlp（APIキーなし）", (id, p, ct) => y.GetPlaylistItemsAsync(id, p, ct), (ids, ct) => y.GetPlaylistMetaAsync(ids, ct));
        }
        return null;
    }

    string? YtDlpExe() => store.GetSetting(SettingKeys.YtDlpPath) is { } exe && File.Exists(exe) ? exe : null;

    /// <summary>「yt-dlp を更新」：配布元の最新を入手して置き換え、場所を設定する（2026-12-01）。</summary>
    async void OnUpdateYtDlp(object sender, RoutedEventArgs e)
    {
        UpdateYtDlpButton.IsEnabled = false;
        try
        {
            var before = await Task.Run(() => ToolInstaller.YtDlpVersion(YtDlpExe()));
            // Progress は作ったスレッドの文脈に知らせを返すので、画面のスレッドで作る（2.23.0 は Task.Run の中で作り、裏のスレッドから表示を変えて落ちていた）
            var progress = new Progress<string>(status);
            var path = await Task.Run(() => ToolInstaller.InstallYtDlpAsync(dataFolder, progress, CancellationToken.None));
            store.SetSetting(SettingKeys.YtDlpPath, path);
            var after = await Task.Run(() => ToolInstaller.YtDlpVersion(path));
            var text = before is not null && before == after
                ? $"yt-dlp はすでに最新です（{after}）。"
                : $"yt-dlp を最新にしました（{before ?? "なし"} → {after ?? "?"}）。失敗した動画は「ダウンロード」の「再開」で保存し直せます。";
            Show(InfoBarSeverity.Success, "yt-dlp を更新", text);
            status(text);
            ShowMethod();
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "yt-dlp を更新できませんでした", ex.Message);
            status("yt-dlp を更新できませんでした：" + ex.Message);
        }
        finally
        {
            UpdateYtDlpButton.IsEnabled = true;
        }
    }

    void ShowMethod()
    {
        var b = ChooseBackend();
        MethodText.Text = b is null
            ? "取得方法が未設定です。「設定」で APIキーを保存するか、yt-dlp を「自動で入手」してください。"
            : $"取得方法：{b.Name}";
    }

    async Task FetchMissingMetaAsync()
    {
        ShowMethod();
        if (syncing || ChooseBackend() is not { } backend) return;
        var missing = ParseInput().Where(p => p.Id != null && !meta.ContainsKey(p.Id) && metaTried.Add(p.Id)).Select(p => p.Id!).ToList();
        if (missing.Count == 0) return;
        try
        {
            store.SavePlaylistMeta(await backend.Meta(missing, CancellationToken.None));
            meta = store.GetPlaylistMeta();
        }
        catch (Exception ex) when (ex is HttpRequestException or YouTubeApiException or YtDlpException or TaskCanceledException
                                       or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            metaTried.ExceptWith(missing); // つながらなかっただけなので、次に開いたときにもう一度調べる（「見つからない」とは書かない）
            status("再生リストの情報を取得できませんでした：" + Explain(ex));
        }
        RefreshCards();
    }

    string ListTitle(string id) => meta.TryGetValue(id, out var m) && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : id;

    void RefreshCards()
    {
        var synced = store.GetPlaylists().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var savableByList = candidateRows.Where(v => v.CanSave).SelectMany(v => v.Lists).GroupBy(x => x)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var cards = new List<ListCard>();
        foreach (var (line, id, error) in ParseInput())
        {
            if (id is null)
            {
                cards.Add(new(line, null, line, "", "", null, "", error, false, 0));
                continue;
            }
            meta.TryGetValue(id, out var m);
            synced.TryGetValue(id, out var p);
            var title = m?.Title ?? (metaTried.Contains(id) && ChooseBackend() != null ? "（見つからないか、非公開のリスト）" : "（タイトル未取得）");
            var sub = string.Join("　・　", new[] { m?.Channel, id }.Where(s => !string.IsNullOrEmpty(s)));
            bool busy = syncing && syncingId == id;
            string statusText = busy ? "取得中…" + (syncDetail.Length > 0 ? $"　{syncDetail}" : "")
                : syncing && syncTargets.Contains(id) && !syncFinished.Contains(id) ? "順番待ち"
                : p?.LastSuccessAt is { } t ? $"最終確認 {Jst.Format(t)}　新規 {p.LastNewCount ?? 0}本"
                : "まだ差分を確認していません";
            cards.Add(new(line, id, title, sub, statusText, m?.Thumbnail, m?.ItemCount is { } n ? $"{n}本" : "",
                busy ? null : p?.LastError, busy, savableByList.GetValueOrDefault(id), CanSync: !syncing, IsSelected: selectedList == id));
        }
        ListCards.ItemsSource = cards;
        NoLists.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListHeader.Text = cards.Count == 0 ? "再生リスト" : $"再生リスト（{cards.Count}件）";
    }

    // ───────────── 差分確認 ─────────────

    async void OnSync(object sender, RoutedEventArgs e) => await SyncAsync(null);

    /// <summary>カードのボタン：このリストだけ差分を確認する。</summary>
    async void OnSyncList(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ListCard { Id: { } id }) await SyncAsync(id);
    }

    /// <summary>差分を確認する。onlyId を指定すれば、そのリストだけ。</summary>
    async Task SyncAsync(string? onlyId)
    {
        if (syncing) return;
        ResultBar.IsOpen = false;
        try
        {
            var backend = ChooseBackend() ?? throw new InvalidOperationException(
                "取得方法が設定されていません。「設定」で YouTube Data API キーを保存するか、yt-dlp を「自動で入手」してください。");
            var parsed = ParseInput();
            var valid = parsed.Where(p => p.Id != null).Select(p => (p.Id!, p.Line)).ToList();
            var invalid = onlyId is null ? parsed.Where(p => p.Id is null).Select(p => p.Error!).ToList() : [];
            if (valid.Count == 0) throw new InvalidOperationException(invalid.Count > 0 ? invalid[0] : "再生リストを追加してください。");
            store.SetPlaylists(valid);
            var archive = ReadArchive();
            archive.UnionWith(store.GetYouTubeSkips()); // 確認済み（保存しない）にした動画は、保存できる本数に数えない
            var targets = onlyId is null ? valid.Select(v => v.Item1).ToList() : [onlyId];

            syncTargets = new(targets, StringComparer.Ordinal);
            BeginSync(targets.Count, backend.Name);
            var ct = syncCancel!.Token;

            ProgressTitle.Text = "再生リストの情報を取得中…";
            store.SavePlaylistMeta(await backend.Meta(targets, ct));
            meta = store.GetPlaylistMeta();
            RefreshCards();

            var detail = new Progress<string>(text => { syncDetail = text; ProgressDetail.Text = text; RefreshCards(); });
            var listProgress = new Progress<SyncProgress>(p =>
            {
                if (syncingId != null) syncFinished.Add(syncingId);
                syncingId = p.PlaylistId;
                syncDetail = "";
                SyncBar.Value = p.Total == 0 ? 1 : (double)p.Done / p.Total;
                ProgressCount.Text = $"{p.Done} / {p.Total}" + (p.Failed > 0 ? $"（失敗 {p.Failed}）" : "");
                ProgressTitle.Text = p.PlaylistId is null ? "まとめています…" : $"{p.Done + 1}件目：{ListTitle(p.PlaylistId)}";
                ProgressDetail.Text = p.PlaylistId is not null && meta.TryGetValue(p.PlaylistId, out var m) && m.ItemCount is { } n ? $"{n}本のリスト" : "";
                RefreshCards();
            });
            var report = await PlaylistSync.RunAsync(store, (id, c) => backend.Items(id, detail, c), archive, ct, listProgress,
                onlyId is null ? null : targets);

            EndSync();
            SyncText.Text = $"最終確認 {DateTime.Now:HH:mm}";
            await ReloadCandidatesAsync(); // 削除済みを archive に記録し、非公開を外す
            int failed = report.Lists.Count(l => !l.Success);
            if (onlyId != null)
            {
                var one = report.Lists.FirstOrDefault();
                var name = $"「{ListTitle(onlyId)}」";
                if (one is null || !one.Success)
                {
                    status(name + "を取得できませんでした：" + one?.Error);
                    Show(InfoBarSeverity.Warning, "取得できませんでした", name + "：" + (one?.Error ?? "不明なエラー"));
                }
                else
                {
                    var text = $"{name}を確認しました：新規 {one.NewCount}本 ／ archive.txt にない動画 {one.SavableCount}本";
                    status(text);
                    Show(InfoBarSeverity.Success, "確認しました", text);
                }
                return;
            }
            var msg = $"archive.txt にない動画 {report.Candidates.Count(c => c.IsAvailable)}本 ／ 取得に失敗したリスト {failed}件";
            if (invalid.Count > 0) msg += $" ／ 認識できない行 {invalid.Count}件";
            status(msg);
            Show(failed > 0 || invalid.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                failed > 0 ? "一部のリストを取得できませんでした" : "確認しました",
                msg + (failed > 0 ? "\nカードに理由が出ています。" : ""));
        }
        catch (OperationCanceledException) when (syncCancel?.IsCancellationRequested == true)
        {
            EndSync();
            Show(InfoBarSeverity.Informational, "中止しました", "途中まで取得したリストの結果は保存されています。");
        }
        catch (Exception ex)
        {
            EndSync();
            status(ex.Message);
            Show(InfoBarSeverity.Error, "確認できませんでした", Explain(ex));
        }
        finally
        {
            EndSync();
            RefreshCards();
        }
    }

    void BeginSync(int total, string method)
    {
        syncing = true;
        syncCancel = new CancellationTokenSource();
        syncingId = null;
        syncDetail = "";
        syncFinished = new(StringComparer.Ordinal);
        SyncButton.IsEnabled = false;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        ProgressPanel.Visibility = Visibility.Visible;
        SyncBar.Value = 0;
        ProgressCount.Text = $"0 / {total}";
        ProgressDetail.Text = "";
        SyncText.Text = "";
        status($"{method}で {total}件のリストを確認しています…");
        RefreshCards();
    }

    void EndSync()
    {
        if (!syncing) return;
        syncing = false;
        syncingId = null;
        SyncButton.IsEnabled = true;
        StopButton.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;
    }

    void OnStop(object sender, RoutedEventArgs e)
    {
        syncCancel?.Cancel();
        StopButton.IsEnabled = false;
        ProgressTitle.Text = "中止しています…";
    }

    void Show(InfoBarSeverity severity, string title, string message)
    {
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    static string Explain(Exception ex) => ex switch
    {
        FileNotFoundException f => "archive.txt が見つかりません。「設定」で指定し直してください：" + f.FileName,
        HttpRequestException h => "YouTube に接続できませんでした：" + h.Message,
        TaskCanceledException => "YouTube からの応答がありませんでした（時間切れ）。",
        _ => ex.Message,
    };

    /// <summary>利用者の archive.txt（読むだけ）と、MediaPick が保存した記録を合わせたもの。</summary>
    HashSet<string> ReadArchive()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (store.GetSetting(SettingKeys.ArchivePath) is { } path) ids.UnionWith(ArchiveFile.ReadYouTubeIds(path));
        var own = YtDlpDownload.OwnArchive(dataFolder);
        if (File.Exists(own)) ids.UnionWith(ArchiveFile.ReadYouTubeIds(own));
        return ids;
    }

    // ───────────── archive.txt にない動画 ─────────────

    int reloading;

    /// <summary>開いたときの読み込み（テスト用）。</summary>
    internal Task WhenRead { get; }

    /// <summary>archive.txt と記録を裏で読み直す（保存の様子が変わるたびに呼ばれる）。続けて頼まれたら、最後の分だけを出す。</summary>
    async Task ReloadCandidatesAsync()
    {
        var turn = ++reloading;
        try
        {
            var read = await Task.Run(() =>
            {
                var archive = ReadArchive();
                return (archive, skips: store.GetYouTubeSkips(), found: store.GetYouTubeCandidates(archive));
            });
            if (turn != reloading) return;
            (archiveIds, skipIds) = (read.archive, read.skips);
            candidates = SkipUnreachable(read.found);
        }
        catch (FileNotFoundException)
        {
            VideoHeader.Text = "archive.txt が見つかりません（「設定」で指定し直してください）";
            return;
        }
        catch (IOException ex)
        {
            status("archive を更新できませんでした：" + ex.Message);
        }
        RefreshVideos();
    }

    /// <summary>候補から外した非公開の動画の数（表示用）。</summary>
    int hiddenPrivate;

    /// <summary>
    /// 削除済みの動画は MediaPick の archive に記録して、以後は候補に出さない（戻ってこないため）。
    /// 非公開の動画は archive に記録せずに候補から外すだけ（公開に戻れば、また候補に出る）。
    /// </summary>
    IReadOnlyList<YouTubeCandidate> SkipUnreachable(IReadOnlyList<YouTubeCandidate> all)
    {
        var deleted = all.Where(c => c.Status == "deleted").Select(c => c.VideoId).ToList();
        if (deleted.Count > 0)
        {
            var n = ArchiveFile.AppendYouTubeIds(YtDlpDownload.OwnArchive(dataFolder), deleted);
            if (n > 0) status($"削除済みの動画 {n}本を archive に記録しました。");
        }
        hiddenPrivate = all.Count(c => c.Status == "private");
        return all.Where(c => c.Status is not ("deleted" or "private")).ToList();
    }

    /// <summary>
    /// 動画1本の行を作る。ラベルは「保存済み（緑）／失敗（赤）／エラー（橙）／保存中（青）／未保存・非公開など（灰）」。
    /// showUnsaved なら、まだ保存していない動画にも「未保存」と出す（再生リストを選んだときの一覧）。
    /// </summary>
    VideoRow MakeRow(YouTubeCandidate c, IReadOnlyDictionary<string, DownloadJob> jobs, bool showUnsaved)
    {
        jobs.TryGetValue(c.VideoId, out var job);
        // 取得できなかった動画（失敗）も完了扱い：保存の対象にしない
        var saved = job?.State is DownloadState.Completed or DownloadState.Unavailable;
        var (badge, color) = job switch
        {
            { State: DownloadState.Waiting } => (job.SitePaused ? "一時停止中" : "保存待ち", StateColors.Neutral),
            { State: DownloadState.Preparing } => ("準備中", StateColors.Active),
            { State: DownloadState.Downloading } => (job.Progress >= 0 ? $"保存中 {job.Progress:0}%" : "保存中", StateColors.Active),
            { State: DownloadState.Completed } => ("✓ 保存済み", StateColors.Done),
            { State: DownloadState.Failed } => ("! エラー", StateColors.Error),
            { State: DownloadState.Unavailable } => ("✕ 失敗（取得不可）", StateColors.Failed),
            _ when c.Status == "deleted" => ("削除済み", StateColors.Neutral),
            _ when c.Status == "private" => ("非公開", StateColors.Neutral),
            _ when archiveIds.Contains(c.VideoId) => ("✓ 保存済み", StateColors.Done),
            _ when skipIds.Contains(c.VideoId) => ("✓ 確認済み", StateColors.Neutral),
            _ when showUnsaved => (c.Status == "unlisted" ? "未保存（限定公開）" : c.IsAvailable ? "未保存" : "未保存（状態不明）", StateColors.Neutral),
            _ => (c.Status switch { "unlisted" => "限定公開", "public" => "", _ => "状態不明" }, StateColors.Neutral),
        };
        var skipped = skipIds.Contains(c.VideoId) && job is not { IsActive: true } && !saved && !archiveIds.Contains(c.VideoId);
        // 保存済みの動画には再ダウンロード（2026-11-15 ユーザー希望「保存済みでも再ダウンロードボタンを出してほしい」）
        var redownload = c.IsAvailable && job is not { IsActive: true }
            && (job?.State == DownloadState.Completed || job is not { State: DownloadState.Unavailable } && archiveIds.Contains(c.VideoId));
        return new VideoRow(c.VideoId, c.Title ?? "（タイトル不明）", badge, color,
            string.Join(", ", c.Playlists.Select(ListTitle)), c.Playlists,
            c.IsAvailable && job is not { IsActive: true } && !saved && !archiveIds.Contains(c.VideoId) && !skipped, skipped,
            YouTubeCandidate.FormatDuration(c.DurationSec), redownload,
            job is not { IsActive: true } && (job?.State == DownloadState.Completed || archiveIds.Contains(c.VideoId)));
    }

    /// <summary>保存済みの動画の絵を灰色にする（薄くするのは XAML）。絵が届いてから変える。</summary>
    void OnThumbLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image { DataContext: VideoRow { IsSaved: true }, Source: System.Windows.Media.Imaging.BitmapSource picture } image)
            return;
        void Paint() => image.Source = Downloads.ArrivalPictures.GrayOf(picture) ?? picture;
        if (picture.IsDownloading)
            picture.DownloadCompleted += (_, _) => Paint();
        else if (picture.Format != System.Windows.Media.PixelFormats.Gray8)
            Paint();
    }

    /// <summary>リストの行も、保存済みは薄くする（行は使い回されるので、毎回入れる）。</summary>
    void OnLoadingRow(object? sender, DataGridRowEventArgs e) => e.Row.Opacity = e.Row.Item is VideoRow { IsSaved: true } ? 0.5 : 1;

    void RefreshVideos()
    {
        var keep = tilesShown;
        // 同じ動画の記録が複数あるときは、DownloadService.Find と同じく先頭のものを使う
        var jobs = new Dictionary<string, DownloadJob>(StringComparer.Ordinal);
        foreach (var j in downloads.Jobs) if (j.Source == Sources.YouTube) jobs.TryAdd(j.Id, j);

        var all = candidates.Select(c => MakeRow(c, jobs, showUnsaved: false)).ToList();
        candidateRows = all.Where(v => !v.IsSkipped).ToList();
        skippedRows = all.Where(v => v.IsSkipped).ToList();
        if (selectedList is { } sel && !ParseInput().Any(p => p.Id == sel)) selectedList = null; // 外したリスト
        if (showSkipped && skippedRows.Count == 0) showSkipped = false;
        if (showSkipped)
        {
            videoRows = skippedRows;
            VideoHeader.Text = $"確認済みの動画（{videoRows.Count}本）";
            VideoSummary.Text = "確認済み（保存しない）にした動画です。↶ で戻すと、また保存の対象になります。";
        }
        else if (selectedList is { } id)
        {
            videoRows = store.GetPlaylistVideos(id).Select(c => MakeRow(c, jobs, showUnsaved: true)).ToList();
            int done = videoRows.Count(v => v.BadgeColor == StateColors.Done);
            int failed = videoRows.Count(v => v.BadgeColor is StateColors.Failed or StateColors.Error);
            int unsaved = videoRows.Count(v => v.CanSave);
            VideoHeader.Text = $"{ListTitle(id)}（{videoRows.Count}本）";
            VideoSummary.Text = $"保存済み {done}本 ／ 未保存 {unsaved}本" + (failed > 0 ? $" ／ 失敗・エラー {failed}本" : "");
            NoVideos.Text = "このリストはまだ差分を確認していません。左のカードの ⟳ を押すと動画が並びます。";
        }
        else
        {
            videoRows = candidateRows;
            VideoHeader.Text = $"archive.txt にない動画（{videoRows.Count}本）";
            VideoSummary.Text = (hiddenPrivate > 0 ? $"非公開 {hiddenPrivate}本は除外　" : "")
                + (skippedRows.Count > 0 ? $"確認済み {skippedRows.Count}本は除外　" : "")
                + "左の再生リストを押すと、そのリストの動画すべてと保存できたかを表示します。";
            NoVideos.Text = "左で「差分を確認」を押すと、archive.txt にまだない動画がここに並びます。";
        }
        BackButton.Visibility = selectedList is null && !showSkipped ? Visibility.Collapsed : Visibility.Visible;
        SkippedButton.Visibility = skippedRows.Count > 0 && !showSkipped ? Visibility.Visible : Visibility.Collapsed;
        SkippedButton.Content = $"確認済み {skippedRows.Count}本";
        VideoGrid.ItemsSource = videoRows;
        tilesShown = Math.Max(TilePage, keep);
        ShowTiles();
        int savable = videoRows.Count(v => v.CanSave);
        SaveAllButton.Content = savable > 0 ? $"すべて保存（{savable}本）" : "すべて保存";
        SaveAllButton.IsEnabled = savable > 0;
        NoVideos.Visibility = videoRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshCards();
    }

    /// <summary>再生リストのカードを押したとき：右側をそのリストの動画すべてに切り替える（もう一度押すと戻る）。</summary>
    void OnSelectList(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ListCard { Id: { } id }) return;
        SelectList(selectedList == id ? null : id);
    }

    void OnBackToCandidates(object sender, RoutedEventArgs e) => SelectList(null);

    void SelectList(string? id)
    {
        selectedList = id;
        showSkipped = false;
        tilesShown = TilePage;
        TilePanel.ScrollToTop();
        RefreshVideos();
    }

    void ShowTiles()
    {
        VideoTiles.ItemsSource = videoRows.Take(tilesShown).ToList();
        MoreButton.Visibility = videoRows.Count > tilesShown ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Content = $"さらに表示（残り {Math.Max(0, videoRows.Count - tilesShown)}本）";
    }

    void OnMore(object sender, RoutedEventArgs e)
    {
        tilesShown += TilePage;
        ShowTiles();
    }

    void OnTileMode(object sender, RoutedEventArgs e) => SetVideoMode(tiles: true);
    void OnListMode(object sender, RoutedEventArgs e) => SetVideoMode(tiles: false);

    void SetVideoMode(bool tiles)
    {
        TilePanel.Visibility = tiles ? Visibility.Visible : Visibility.Collapsed;
        VideoGrid.Visibility = tiles ? Visibility.Collapsed : Visibility.Visible;
        TileModeButton.Appearance = tiles ? ControlAppearance.Primary : ControlAppearance.Transparent;
        ListModeButton.Appearance = tiles ? ControlAppearance.Transparent : ControlAppearance.Primary;
        store.SetSetting(ViewKey, tiles ? null : "list");
    }

    // ───────────── 保存（yt-dlp。保存先は「YouTube の保存先\再生リスト名」） ─────────────

    bool ReadyToSave()
    {
        string? problem = YtDlpExe() is null ? "yt-dlp が未設定です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してください。"
            : FileNames.ResolveFolder(store, Sources.YouTube) is null ? "YouTube の保存先が未設定です。右上の「保存先を選ぶ」で指定してください。"
            : null;
        if (problem is null) return true;
        Show(InfoBarSeverity.Warning, "まだ保存できません", problem);
        return false;
    }

    int Enqueue(IEnumerable<VideoRow> rows, Func<VideoRow, string> playlistOf)
    {
        int added = 0;
        foreach (var v in rows.Where(v => v.CanSave))
        {
            var r = downloads.Enqueue(Sources.YouTube, v.VideoId, Sources.CanonicalUrl(Sources.YouTube, v.VideoId), v.Title,
                thumbnailUrl: v.ThumbUrl, folder: ListTitle(playlistOf(v)), audioOnly: AudioOnly);
            if (r == EnqueueResult.Added) added++;
        }
        RefreshVideos();
        return added;
    }

    bool ConfirmRedownload(int count, bool audio) =>
        MessageBox.Show(Window.GetWindow(this),
            (count == 1 ? "この動画は保存済みです。" : $"{count}本は保存済みです。") + $"もう一度ダウンロード{(audio ? "（音声だけ）" : "")}しますか？\n\n"
            + "ダウンロードが終わってから、同じ名前の前のファイルをごみ箱へ移して置き換えます（途中で失敗しても前のファイルは残ります）。",
            "MediaShelf - 保存済みの動画", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    bool ConfirmMany(int count) =>
        count <= 20 || MessageBox.Show(Window.GetWindow(this), $"{count}本を保存します。よろしいですか？\n（1本ずつ順番に保存します）",
            "MediaShelf", MessageBoxButton.YesNo) == MessageBoxResult.Yes;

    async void OnSaveVideo(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // サムネイル全体の「YouTubeで開く」を動かさない
        if ((sender as FrameworkElement)?.DataContext is not VideoRow row || !ReadyToSave()) return;
        if (await CheckLocalAsync([row], download: true) is not { Count: > 0 } rows) return;
        if (Enqueue(rows, v => v.Lists[0]) > 0) status($"保存{(AudioOnly ? "（音声だけ）" : "")}を予約しました：{row.Title}");
    }

    async void OnSaveList(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ListCard { Id: { } id } card || !ReadyToSave()) return;
        var rows = await CheckLocalAsync(candidateRows.Where(v => v.CanSave && v.Lists.Contains(id)).ToList(), download: true);
        if (rows is not { Count: > 0 } || !ConfirmMany(rows.Count)) return;
        var n = Enqueue(rows, _ => id);
        status($"「{card.Title}」の {n}本の保存を予約しました。進み具合は右の「ダウンロード」の欄で確認できます。");
    }

    async void OnSaveAll(object sender, RoutedEventArgs e)
    {
        if (!ReadyToSave()) return;
        var rows = await CheckLocalAsync(videoRows.Where(v => v.CanSave).ToList(), download: true);
        if (rows is not { Count: > 0 } || !ConfirmMany(rows.Count)) return;
        var n = Enqueue(rows, v => v.Lists[0]);
        status($"{n}本の保存を予約しました。進み具合は右の「ダウンロード」の欄で確認できます。");
    }

    /// <summary>「フォルダと照合」：ダウンロードはせず、フォルダに既にある動画を保存履歴に記録するだけ。</summary>
    async void OnMatchFolder(object sender, RoutedEventArgs e)
    {
        if (FileNames.ResolveFolder(store, Sources.YouTube) is null)
        {
            Show(InfoBarSeverity.Warning, "照合できません", "YouTube の保存先が未設定です。右上の「保存先を選ぶ」で指定してください。");
            return;
        }
        await CheckLocalAsync(videoRows.Where(v => v.CanSave).ToList(), download: false);
    }

    /// <summary>
    /// YouTube に問い合わせる前に、保存先フォルダのファイル名と突き合わせる。既にありそうな動画は一覧で見せ、
    /// チェックしたものは MediaShelf の保存履歴（youtube-archive.txt）に記録して候補から外す。
    /// 戻り値はダウンロードする動画。キャンセルなら null。
    /// </summary>
    async Task<List<VideoRow>?> CheckLocalAsync(List<VideoRow> rows, bool download)
    {
        if (checkingLocal) { status("保存先フォルダと照合しています。終わるまでお待ちください。"); return null; }
        checkingLocal = true;
        try { return await CheckLocalOnceAsync(rows, download); }
        finally { checkingLocal = false; }
    }

    /// <summary>照合の途中か（続けて押して、照合と確認の画面を二重に出さない）。</summary>
    bool checkingLocal;

    async Task<List<VideoRow>?> CheckLocalOnceAsync(List<VideoRow> rows, bool download)
    {
        if (rows.Count == 0 || FileNames.ResolveFolder(store, Sources.YouTube) is not { } baseFolder) return rows;
        var template = store.GetSetting(SettingKeys.YouTubeTemplate) is { } t && YtDlpDownload.IsValidTemplate(t, out _)
            ? t : YtDlpDownload.DefaultTemplate;
        var videos = rows.Select(v => (v.VideoId, (string?)v.Title, (IReadOnlyList<string>)v.Lists.Select(ListTitle).ToList())).ToList();
        status("保存先フォルダと照合しています…");
        List<LocalMatch> matches;
        try
        {
            matches = await Task.Run(() => LocalLibrary.Match(videos, baseFolder, LocalLibrary.ScanFiles(baseFolder), template));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(InfoBarSeverity.Warning, "フォルダを読めませんでした", ex.Message);
            return download ? rows : null;
        }
        if (matches.Count == 0)
        {
            status(download ? "" : "保存先フォルダに、一致する動画はありませんでした。");
            return rows;
        }

        var title = rows.ToDictionary(v => v.VideoId, v => v.Title, StringComparer.Ordinal);
        var dialogRows = matches.Select(m => new LocalMatchDialog.Row(m.VideoId, title[m.VideoId], m.Path, m.ById)).ToList();
        var choice = LocalMatchDialog.Show(Window.GetWindow(this), dialogRows, download ? rows.Count : 0);
        if (choice == LocalMatchDialog.Choice.Cancel) { status(""); return null; }
        if (choice == LocalMatchDialog.Choice.DownloadAll) return rows;

        var skip = dialogRows.Where(r => r.Checked).ToList();
        try
        {
            await Task.Run(() =>
            {
                ArchiveFile.AppendYouTubeIds(YtDlpDownload.OwnArchive(dataFolder), skip.Select(r => r.VideoId));
                foreach (var r in skip)
                    store.RecordSaved(Sources.YouTube, r.VideoId, Sources.CanonicalUrl(Sources.YouTube, r.VideoId), r.Title, r.Path);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(InfoBarSeverity.Error, "保存履歴に記録できませんでした", ex.Message);
            return null;
        }
        status($"フォルダに既にある {skip.Count}本を保存履歴に記録しました。");
        await ReloadCandidatesAsync();
        var skipped = skip.Select(r => r.VideoId).ToHashSet(StringComparer.Ordinal);
        return rows.Where(v => !skipped.Contains(v.VideoId)).ToList();
    }

    /// <summary>入れるメディアを選ぶメニューを出す（なければフォルダーを選ぶ）。</summary>
    public Action<FrameworkElement>? ShowSavePlace { get; init; }

    /// <summary>今の入れ先の言い方（メディアの名前か、指定した場所）。</summary>
    public Func<string>? DescribeSavePlace { get; init; }

    public void RefreshFolder()
    {
        var folder = FileNames.ResolveFolder(store, Sources.YouTube);
        var place = DescribeSavePlace?.Invoke() is { Length: > 0 } text && !text.Contains('\\') ? text : null;
        FolderButton.Content = folder is null ? "入れ先を選ぶ" : place ?? (Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } n ? n : folder);
        FolderButton.Appearance = folder is null ? ControlAppearance.Caution : ControlAppearance.Secondary;
        FolderButton.ToolTip = (folder is null ? "YouTube の保存先が未設定です" : $"保存先：{folder}\\（再生リスト名）")
            + "\nクリックで変更";
    }

    void OnPickFolder(object sender, RoutedEventArgs e)
    {
        if (ShowSavePlace is { } show)
        {
            show((FrameworkElement)sender);
            return;
        }
        if (SavePlaceMenu.PickFolder(Window.GetWindow(this), store, Sources.YouTube, status)) RefreshFolder();
    }

    /// <summary>フォルダーを開く（CollectView が、今この画面を出している窓のフォルダー画面につなぐ）。</summary>
    public Action<string>? ShowFolder { get; init; }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var folder = FileNames.ResolveFolder(store, Sources.YouTube);
        if (folder is null) status("YouTube の保存先が未設定です。");
        else ShowFolder?.Invoke(folder);
    }

    void OnOpenList(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ListCard { Id: { } id })
            Process.Start(new ProcessStartInfo("https://www.youtube.com/playlist?list=" + Uri.EscapeDataString(id)) { UseShellExecute = true });
    }

    /// <summary>確認済み（保存しない）にした動画の一覧を出す。</summary>
    void OnShowSkipped(object sender, RoutedEventArgs e)
    {
        selectedList = null;
        showSkipped = true;
        tilesShown = TilePage;
        TilePanel.ScrollToTop();
        RefreshVideos();
    }

    /// <summary>動画を確認済み（保存しない）にする：一覧・すべて保存・未保存の本数から外す（保存の記録には入れないので、いつでも戻せる）。</summary>
    void OnSkipVideo(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // サムネイル全体の「YouTubeで開く」を動かさない
        if ((sender as FrameworkElement)?.DataContext is not VideoRow row) return;
        SetSkipped(row, true);
        status($"「{row.Title}」を確認済みにしました（保存しません。「確認済み」の一覧から戻せます）。");
    }

    void OnUnskipVideo(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not VideoRow row) return;
        SetSkipped(row, false);
        status($"「{row.Title}」を保存の対象に戻しました。");
    }

    void SetSkipped(VideoRow row, bool skipped)
    {
        store.SetYouTubeSkipped([row.VideoId], skipped);
        if (skipped) skipIds.Add(row.VideoId); else skipIds.Remove(row.VideoId);
        RefreshVideos();
    }

    /// <summary>保存済みの動画をもう一度ダウンロードする（前に保存したフォルダに、同じ名前なら置き換えて保存する）。</summary>
    void OnRedownloadVideo(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // サムネイル全体の「YouTubeで開く」を動かさない
        if ((sender as FrameworkElement)?.DataContext is not VideoRow row || !ReadyToSave()) return;
        var audio = AudioOnly;
        if (!ConfirmRedownload(1, audio)) return;
        var folder = SavedFolder(row.VideoId, out var known);
        var r = downloads.Enqueue(Sources.YouTube, row.VideoId, Sources.CanonicalUrl(Sources.YouTube, row.VideoId), row.Title,
            force: true, thumbnailUrl: row.ThumbUrl, folder: known ? folder : ListTitle(row.Lists[0]), audioOnly: audio, redownload: true);
        RefreshVideos();
        status(r == EnqueueResult.Added ? $"再ダウンロード{(audio ? "（音声だけ）" : "")}を予約しました：{row.Title}" : "すでに保存待ちに入っています。");
    }

    /// <summary>
    /// 前に保存したファイルのある、YouTube の保存先の中のサブフォルダ（保存先の直下なら null）。
    /// 記録がない・保存先の外なら known は false（そのときは再生リスト名のフォルダに保存する）。
    /// </summary>
    string? SavedFolder(string videoId, out bool known)
    {
        known = false;
        if (store.GetSavedPath(Sources.YouTube, videoId) is not { } path || FileNames.ResolveFolder(store, Sources.YouTube) is not { } baseFolder)
            return null;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        var root = Path.GetFullPath(baseFolder).TrimEnd('\\');
        if (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)) { known = true; return null; }
        if (string.Equals(Path.GetDirectoryName(dir), root, StringComparison.OrdinalIgnoreCase)) { known = true; return Path.GetFileName(dir); }
        return null;
    }

    void OnOpenVideo(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VideoRow row)
            Process.Start(new ProcessStartInfo(Sources.CanonicalUrl(Sources.YouTube, row.VideoId)) { UseShellExecute = true });
    }
}
