using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Creating;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>作る（Kiln の統合。2026-12-16）の計算と決まり。画面は作らない。</summary>
public sealed class CreateRulesTests
{
    /// <summary>LoRA の語は、配布元のトリガー語の 1 つ目と、セットで入れる語だけ。足りないものだけを足し、外すと消える。</summary>
    /// <summary>LoRAを足す: 選んだモデルで使えないものも、系統ごとに押せない形で下に出す（2026-12-22 ユーザー「１つしかでない」）。使えるものがなければ、そう書く。</summary>
    [Fact]
    public void LoraMenu_ShowsWhyOthersAreMissing() => StaRunner.Run(() =>
    {
        LocalModel Lora(string name, ModelFamily? family, string genre) => new("LORA", name, name, 1, null, false, genre) { Family = family };
        List<LocalModel> loras = [Lora("a.safetensors", ModelFamily.Anima, "絵柄"), Lora("b.safetensors", ModelFamily.Anima, "キャラ"), Lora("s.safetensors", ModelFamily.Sdxl, "絵柄"), Lora("u.safetensors", null, "ポーズ")];
        string[] Headers(ModelFamily model)
        {
            var menu = new ContextMenu();
            CreatePages.FillLoras(menu, loras, _ => { }, m => ModelFamilies.Fits(model, m.Family), model);
            return [.. menu.Items.Cast<object>().Select(i => i is MenuItem m ? $"{m.Header}{(m.IsEnabled ? "" : "×")}" : "-")];
        }
        Assert.Equal(["絵柄（1）", "ポーズ（1）", "-", "Anima のLoRA（2）・このモデルでは使えません"], Headers(ModelFamily.Sdxl));
        Assert.Equal(["Z-Image のモデルに合うLoRAはありません（系統が分からないものだけ出しています）×", "ポーズ（1）", "-", "Anima のLoRA（2）・このモデルでは使えません", "SDXL 系のLoRA（1）・このモデルでは使えません"], Headers(ModelFamily.ZImage));
        return 0;
    });

    [Fact]
    public void PromptText_AddsAndRemovesOnlyTheNeededTags()
    {
        var heads = PromptText.Heads(["demo style, red dress", "other"], "pale color, Demo Style");
        Assert.Equal(["demo style", "pale color"], heads);
        var body = PromptText.Add("1girl, pale color", heads);
        Assert.Equal("demo style, 1girl, pale color", body);
        Assert.Equal("1girl", PromptText.Remove(body, heads));
        Assert.Equal("", PromptText.Add("", []));
    }

    [Theory]
    [InlineData("illustrious", "portrait", 832, 1216)]
    [InlineData("sdxl", "landscape", 1216, 832)]
    [InlineData("sd15", "square", 512, 512)]
    public void PromptText_SizeFollowsBaseModelAndShape(string model, string shape, int width, int height) =>
        Assert.Equal((width, height), PromptText.Size(model, shape));

    /// <summary>img2img の大きさは、もとの画像の縦横比のまま 8 の倍数にし、大きすぎ・小さすぎのときだけ画素数を合わせる。</summary>
    [Fact]
    public void PromptText_FitsToTheImage()
    {
        Assert.Equal((1000, 1000), PromptText.FitToImage(1001, 1003, (832, 1216)));
        var (w, h) = PromptText.FitToImage(4000, 3000, (832, 1216));
        Assert.Equal((0, 0), (w % 8, h % 8));
        Assert.InRange((double)w / h, 1.32, 1.35);
        Assert.InRange(w * h, 900_000, 1_120_000);
    }

    /// <summary>手で直したプロンプトは、上の文を変えても考え直さない。考えたままなら考え直す。</summary>
    [Fact]
    public void GenerateState_RedraftsOnlyWhenNotEdited()
    {
        var s = new GenerateState { Request = "海" };
        Assert.True(s.NeedsDraft);
        (s.Body, s.DraftedBody, s.DraftedFrom) = ("sea", "sea", "海");
        Assert.False(s.NeedsDraft);
        s.Request = "山";
        Assert.True(s.NeedsDraft);
        s.Body = "sea, boat";
        Assert.False(s.NeedsDraft);
    }

    [Fact]
    public void Explore_NextTimeIsTodayOrTomorrow()
    {
        var now = new DateTimeOffset(2026, 12, 16, 23, 0, 0, TimeSpan.FromHours(9));
        Assert.Equal(now.AddMinutes(30).UtcDateTime.Minute, ExploreState.NextTime("23:30", now)!.Value.UtcDateTime.Minute);
        Assert.True(ExploreState.NextTime("7:00", now) > now);
        Assert.True(ExploreState.NextTime("7:00", now) < now.AddHours(24));
        Assert.Null(ExploreState.NextTime("25:00", now));
        Assert.Null(ExploreState.NextTime("朝", now));
    }

    /// <summary>2026-12-17 ユーザー「AnimaはAnimaのモデルでないと使いにくいらしいから、自動ではじいてほしい」: 合わない LoRA は試さず、組には残す。</summary>
    [Fact]
    public void Explore_SkipsLorasOfAnotherFamily()
    {
        var state = new ExploreState { LoraGroups = [new("絵柄", ["a", "anima1", "b"]), new("背景", ["anima2"])], Strengths = "0.8", Words = [] };
        bool Fits(string lora) => !lora.StartsWith("anima", StringComparison.Ordinal);
        Assert.Equal(2, state.Combos(Fits));
        Assert.Equal(3, state.Combos(_ => true));
        var request = state.ToRequest(_ => "", Fits, DateTimeOffset.Now);
        Assert.Equal(["a", "b"], Assert.Single(request.LoraGroups).Loras.Select(l => l.Name).Distinct()); // 1 つも合わない組は外す
        Assert.Equal(["a", "anima1", "b"], state.LoraGroups[0].Loras);
    }

    [Fact]
    public void Characters_ParseLorasReadsNameAndStrength() => Assert.Equal(
        [new KilnLora("a/ink.safetensors", 0.8), new KilnLora("b.safetensors", 1), new KilnLora("C:x", 1)], PromptsPage.ParseLoras("a/ink.safetensors:0.8\n\nb.safetensors\nC:x"));

    [Fact]
    public void Guide_IsEmbeddedAndHasNoOldWords()
    {
        var parts = GuidePage.Load();
        Assert.True(parts.Length >= 5);
        var text = JsonSerializer.Serialize(parts, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        foreach (var old in new[] { "焼成", "窯", "ろくろ", "夜なべ", "試し焼き" })
            Assert.DoesNotContain(old, text);
    }

    /// <summary>進み具合：採用は並べ、同じ画像は 2 度並べない。終わったら動いていない。</summary>
    [Fact]
    public void RunProgress_FollowsTheEngine()
    {
        var run = new RunProgress();
        run.Reset(4, 20, clip: false, explore: false);
        Assert.True(run.IsActive);
        RunUpdate At(string phase, int fired, RunLast? last) => new(1, phase, fired, 1, 0, 4, 20, last, null, false);
        run.Apply(At("firing", 1, new(7, "a.png", "fired", [])));
        run.Apply(At("firing", 1, new(7, "a.png", "fired", [])));
        run.Apply(At("firing", 1, new(8, "b.png", "cracked", ["手の指が多い"])));
        Assert.Equal(("1/4", 1), (run.Short, run.Shots.Count));
        Assert.Equal(["手の指が多い"], run.Issues);
        run.Apply(At("paused", 1, null));
        Assert.Equal(RunPhase.Cooling, run.Phase);
        run.Apply(At("done", 4, null));
        Assert.False(run.IsActive);
        Assert.Equal("", run.Short);
    }

    /// <summary>設定のまとまりの既定は、本物のエンジンの既定と同じ（ずれると、1 項目を書いたときにほかの項目が変わる）。</summary>
    [Fact]
    public async Task EngineDefaults_MatchTheRealEngine()
    {
        if (Environment.GetEnvironmentVariable("MEDIASHELF_ENGINE_EXE") is not { Length: > 0 } exe || !File.Exists(exe))
            return; // engine/ をビルドしてあるときだけ比べる
        using var temp = new TempDirectory();
        await using var host = new EngineHost(exe, temp.Path, TimeSpan.Zero);
        var real = (JsonObject)JsonNode.Parse((await host.CallAsync<JsonElement>("get_settings")).GetRawText())!;
        static string Flat(JsonNode? n) => n switch
        {
            JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + ":" + Flat(p.Value))) + "}",
            JsonArray a => "[" + string.Join(",", a.Select(Flat)) + "]",
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => Math.Round(double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture), 4).ToString(System.Globalization.CultureInfo.InvariantCulture),
            null => "null",
            _ => n.ToJsonString(),
        };
        foreach (var (name, value) in EngineDefaults.All.Where(p => p.Key != "thermal")) // thermal は、決めるまで空
            Assert.Equal(name + Flat(real[name]), name + Flat(value));
        Assert.Equal(real["negative_presets"]!.AsArray().Select(p => ((string)p!["name"]!, (string)p["tags"]!)), EngineDefaults.NegativePresets);
        // 見本の画面・テストの表の形も、本物と同じ
        var demo = Path.Combine(temp.Path, "demo");
        DemoKiln.CreateDatabase(demo);
        await host.StopAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Columns(Path.Combine(CreateFolder.NewPath(temp.Path), "kiln.db")), Columns(Path.Combine(CreateFolder.NewPath(demo), "kiln.db")));
    }

    private static List<string> Columns(string file)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT m.name || '.' || c.name || ' ' || c.type || c.\"notnull\" || ifnull(c.dflt_value,'') FROM sqlite_master m, pragma_table_info(m.name) c WHERE m.type='table' AND m.name NOT LIKE 'sqlite%' ORDER BY m.name, c.cid";
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }
}

/// <summary>作るの画面の動き。架空の生成の記録（DemoKiln）で動かし、生成エンジンは起動しない。</summary>
[Collection(ViewCollection.Name)]
public sealed class CreatePageTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    static CreatePageTests() => System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

    public void Dispose()
    {
        // 画面を閉じたあとに始まった裏の読み込みが、使い回すための接続（kiln.db）を残すことがあるので、消せるまで離させる
        for (var attempt = 0; attempt < 100 && Directory.Exists(_temp.Combine("ksan")); attempt++)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(_temp.Combine("ksan"), recursive: true); }
            catch (IOException) { Thread.Sleep(100); }
        }
        _temp.Dispose();
    }

    private void Run(Action<ShellViewModel, CreateHub> body, bool empty = false) => StaRunner.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var shell = new ShellViewModel(new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector())), new ShellFileOpener(_ => null),
            new Dialogs(_temp.Combine("E")), new ThumbnailService(_temp.Combine("thumbs"), null!));
        shell.Create = DemoKiln.Create(_temp.Combine("ksan"), _temp.Combine("data"), empty);
        body(shell, shell.Create);
        Dispatcher.CurrentDispatcher.InvokeShutdown();
        return true;
    });

    private static void Wait(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    /// <summary>サイドバーの「作る」に 5 つ並び（2027-01-02 の順）、モデルはプロンプトの画面のタブ、GPU の温度・ガイドは生成の中のページになる。「AIのサイト」は集めるのサイトの画面で出す（2026-12-22）。</summary>
    [Fact]
    public void Sidebar_HasTheCreateSection() => Run((shell, _) =>
    {
        Assert.Equal(["AIのサイト", "生成", "生成結果", "プロンプト・モデル", "生成の記録"], shell.NavItems.Where(n => n.Section == ShellViewModel.CreateSection && n.Host is null).Select(n => n.Label));
        var ai = shell.NavItems.Single(n => n.Label == ShellViewModel.CreateSitesLabel);
        Assert.Equal((true, false), (ai.IsCollect, ai.IsCreate));
        shell.SelectedNav = ai;
        Assert.Equal(ShellViewModel.CreateSitesLabel, shell.CollectPageName);
        shell.OpenCreatePage(ShellViewModel.ModelsLabel);
        Assert.Equal((ShellViewModel.ModelsLabel, true, ShellViewModel.PromptsLabel), (shell.CreatePageName, shell.HasPageTabs, shell.SidebarNav?.Label));
        Assert.Equal(["プロンプト", "モデル"], shell.PageTabs.Select(t => t.Text));
        shell.SelectedPageTab = shell.PageTabs[0];
        Assert.Equal(ShellViewModel.PromptsLabel, shell.CreatePageName);
        shell.OpenCreatePage(ShellViewModel.HeatLabel);
        Assert.Equal((ShellViewModel.HeatLabel, false), (shell.CreatePageName, shell.HasPageTabs));
        shell.OpenCreateSettings();
        Assert.Equal((ShellViewModel.CreateSection, true), (shell.SettingsSection, shell.IsSettingsPage));
    });

    /// <summary>動画の本数は、画像ごとに届いたものを足す（終わりの知らせの 0 で消えない）。</summary>
    [Fact]
    public void Clips_AreCountedOverAllImages()
    {
        var run = new RunProgress();
        ClipUpdate At(string phase, int item, int shaped, int attempts, long job = 7) => new(job, phase, item, 2, shaped, attempts, 1, 3, null);
        run.Apply(At("clip", 0, 1, 2));
        run.Apply(At("clip", 1, 1, 1));
        Assert.Equal((2, 1, 2), (run.Adopted, run.Cracked, run.Target));
        run.Apply(At("done", 2, 0, 0));
        Assert.Equal("採用が2本そろいました", run.Title);
        run.Apply(At("throwing", 0, 0, 0, job: 8));
        Assert.Equal(0, run.Adopted);
    }

    /// <summary>モデルのダウンロードは右下のパネルに出し、終わったら消して知らせる。AIのサイトの右の欄に並べている間は、パネルに出さない。</summary>
    [Fact]
    public void Downloads_ShowInTheCornerUnlessListed() => Run((shell, hub) =>
    {
        DownloadUpdate At(string state) => new("1-1", "架空のモデル", state, 50, 100, "", null, 1, 11);
        hub.Track(At("downloading"));
        Assert.Equal(50, Assert.Single(shell.Activities).Percent);
        shell.ShowNavPage(ShellViewModel.CreateSitesLabel);
        Assert.Single(shell.Activities);
        shell.ListsModelDownloads = true;
        Assert.Empty(shell.Activities);
        shell.OpenCreatePage(ShellViewModel.ResultsLabel);
        Assert.Single(shell.Activities);
        hub.Track(At("done"));
        Assert.Empty(shell.Activities);
        Assert.Equal("「架空のモデル」を ComfyUI に置きました", shell.StatusText);
        hub.ClearFinishedDownloads();
        Assert.Empty(hub.Downloads);
    });

    /// <summary>生成結果から開くと「情報」の欄が出て、プロンプトと設定が並ぶ。しまっても、ほかの作品を開いたときの設定は変えない。届いたもの（ダウンロード）からは出さない。</summary>
    [Fact]
    public void Results_OpenWithTheInfoPanel() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        Assert.False(shell.ShowWorkInfoOnOpen);
        var item = page.Items.First(i => i.Image is not null);
        Wait(page.OpenAsync(item));
        Wait(shell.WhenWorkInfoLoaded());
        Assert.True(shell.IsWorkInfoVisible);
        Assert.Equal(item.Image!.Positive, shell.MadeInfoRows.Single(r => r.Label == "プロンプト").Value);
        Assert.True(shell.MadeInfoRows.Single(r => r.Label == "シード").CanCopy);
        Assert.Contains(shell.WorkInfoRows, r => r.Label == "作成日時");
        Assert.DoesNotContain(shell.WorkInfoRows, r => r.Value.Length == 0);
        shell.ToggleWorkInfoCommand.Execute(null);
        Assert.False(shell.IsWorkInfoVisible);
        Assert.Empty(shell.MadeInfoRows);
        shell.ToggleWorkInfoCommand.Execute(null);
        Assert.False(shell.ShowWorkInfoOnOpen);
        shell.CloseViewerCommand.Execute(null);

        Assert.DoesNotContain(page.Items, i => i.Ref is not null); // 2027-01-02: 「すべて」は生成したものだけ
        page.OpenTab(OutTab.Refs);
        Wait(page.Loading);
        var reference = page.Items.First(i => i.Ref is not null);
        Wait(page.OpenAsync(reference));
        Wait(shell.WhenWorkInfoLoaded());
        Assert.Contains(shell.MadeInfoRows, r => r.Label == "プロンプト" && r.Value == reference.Prompt);
        shell.CloseViewerCommand.Execute(null);

        Wait(shell.OpenArrivalsAsync(item.Shown, [item.Shown], "届いたもの"));
        Assert.False(shell.IsWorkInfoVisible);
        shell.CloseViewerCommand.Execute(null);
        page.Close();
    });

    /// <summary>選んだモデルと系統の違う LoRA は、リストに残したまま使わない。合うモデルに替えれば使う。</summary>
    [Fact]
    public void Generate_LeavesOutLorasOfAnotherFamily() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var image = page.Image;
        image.State.Checkpoint = "Illustrious/架空の絵柄モデル.safetensors";
        image.State.Loras = [new("Illustrious/架空の水彩.safetensors", 0.8), new("Anima/架空の夜景.safetensors", 0.8)];
        Assert.Equal(["Illustrious/架空の水彩.safetensors"], image.ActiveLoras.Select(l => l.Name));
        Assert.DoesNotContain(image.UsableLoras(), m => m.BaseModel == "Anima");
        image.State.Checkpoint = "知らないモデル.safetensors"; // 系統が分からなければ、はじかない
        Assert.Equal(2, image.ActiveLoras.Count());
        page.Close();
    });

    /// <summary>生成結果の右端の日付の列（2026-12-16）: 押した日の見出しがいちばん上に来る。設定で、スクロールバーに戻せる。</summary>
    [Fact]
    public void Results_HaveTheDateRail() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        UiThread.Layout(page, 1200, 320);
        Wait(page.LoadAsync());
        UiThread.Layout(page, 1200, 320);
        var rail = (DayRail)page.FindName("Rail");
        var wall = (ItemsControl)page.FindName("Wall");
        Assert.Equal(Visibility.Visible, rail.Visibility);
        Assert.Equal(page.Items.Select(i => i.DayKey).Distinct().Count(), page.Marks.Count);
        Assert.Equal(page.Marks[0].Key, rail.Current);
        page.GoTo(page.Marks[1]);
        UiThread.Layout(page, 1200, 320);
        Assert.Equal(page.Marks[1].Key, rail.Current);
        Assert.True(((ResultLine)wall.Items[RailScroll.TopRow(wall)]).IsHeading);

        shell.DateRail = false;
        Assert.Equal(Visibility.Collapsed, rail.Visibility);
        Assert.Equal(ScrollBarVisibility.Visible, ScrollViewer.GetVerticalScrollBarVisibility(wall));
        page.Close();
    });

    /// <summary>生成結果も、ほかの一覧と同じボタンで並べ替え・グループ・表示・大きさを変える（2026-12-23）。選んだものは次に開いたときも残る。</summary>
    [Fact]
    public void Results_UseTheSameToolsAsTheOtherGalleries() => Run((shell, hub) =>
    {
        shell.OpenCreatePage(ShellViewModel.ResultsLabel);
        var page = new ResultsPage(shell, hub);
        shell.SetCreateGallery(page);
        UiThread.Layout(page, 1200, 700);
        Wait(page.LoadAsync());
        Assert.Equal((true, true, true, true, true), (shell.CanSortView, shell.CanGroupView, shell.CanLookView, shell.CanSwitchLook, shell.CanFilterView));
        Assert.Equal((true, "並べ替え: 日付（降順）", "グループ: 日時（日ごと）"), (shell.IsLookFit, shell.SortViewText, shell.GroupViewText));
        var newest = page.Items.Select(i => i.At).ToList();
        Assert.Equal(newest.OrderByDescending(at => at), newest);

        // 上の段のメニューから選ぶ
        var button = new Button();
        button.Resources["DarkContextMenu"] = new Style(typeof(ContextMenu));
        void Choose(string key, string header) =>
            GalleryMenus.Below(key, button, shell)!.Items.OfType<MenuItem>().Single(i => (string)i.Header == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Choose("SortMenu", "評価（★）");
        Wait(page.Loading);
        Assert.Equal(page.Items.Select(i => i.Rating).OrderDescending(), page.Items.Select(i => i.Rating));
        Assert.Equal("グループ: なし（グループに分けない）", shell.GroupViewText); // 日付の順でなければ、日ごとには分けない
        Choose("SortMenu", "昇順");
        Wait(page.Loading);
        Assert.Equal(page.Items.Select(i => i.Rating).Order(), page.Items.Select(i => i.Rating));
        Choose("GroupingMenu", "種類（生成・参考画像・動画）");
        Wait(page.Loading);
        Assert.Equal("グループ: 種類（生成・参考画像・動画）", shell.GroupViewText);

        // 右上の切り替えと大きさ。段組みのまま大きさを変え、リストから大きさを選ぶとカードに戻る
        Choose("ViewMenu", "大アイコン");
        Assert.Equal((true, CardSize.Large), (shell.IsLookFit, page.Size));
        shell.ShowListCommand.Execute(null);
        Assert.Equal((true, Visibility.Visible), (shell.IsLookList, ((FrameworkElement)page.FindName("ListHead")).Visibility));
        shell.SetCardSizeCommand.Execute(CardSize.Small);
        Assert.Equal((true, CardSize.Small), (shell.IsLookCards, page.Size));
        shell.ShowMasonryCommand.Execute(null);
        Assert.True(shell.IsLookFit);
        shell.ShowGridCommand.Execute(null);
        Assert.True(shell.IsLookCards);

        // 選ぶまでは、コピーとごみ箱は淡色。切り取りはない
        Assert.Equal((false, false, false), (shell.CanCopySelection, shell.CanDeleteSelection, shell.CanCutSelection));
        page.Select(page.Items[0]);
        Assert.Equal((true, true, false), (shell.CanCopySelection, shell.CanDeleteSelection, shell.CanCutSelection));
        page.Close();

        var again = new ResultsPage(shell, hub);
        Assert.Equal(("rating", false, "kind", GalleryLook.Cards, CardSize.Small), (again.Sort, ((IGalleryPage)again).Descending, again.Group, again.Look, again.Size));
        again.Close();
        shell.SetCreateGallery(null);
        Assert.Null(shell.GalleryPage);
    });

    /// <summary>モデルの並べ替えとLoRAのジャンル分けも、上の段のボタンから。大きさとフィルターは淡色のまま。</summary>
    [Fact]
    public void Models_UseTheSameToolsAsTheOtherGalleries() => Run((shell, hub) =>
    {
        shell.OpenCreatePage(ShellViewModel.ModelsLabel);
        var page = new ModelsPage(shell, hub);
        shell.SetCreateGallery(page);
        page.OnShown();
        Wait(page.Loading);
        Assert.Equal((true, true, false, false, false), (shell.CanSortView, shell.CanGroupView, shell.CanLookView, shell.CanSwitchLook, shell.CanFilterView));
        page.SetSort("name", descending: true);
        Wait(page.Loading);
        var checkpoints = page.Rows.Skip(1).TakeWhile(r => !r.IsHeading).Select(r => r.Name).ToList();
        Assert.Equal(checkpoints.OrderByDescending(n => n, StringComparer.CurrentCultureIgnoreCase), checkpoints);
        var by = page.Group;
        var headings = page.Rows.Count(r => r.IsHeading);
        page.SetGroup(by == "genre" ? "none" : "genre");
        Wait(page.Loading);
        Assert.NotEqual(headings, page.Rows.Count(r => r.IsHeading));
        page.Close();
        shell.SetCreateGallery(null);
    });

    /// <summary>生成中は、ほかの画面の右下に進み具合のバーを出す。「開く」で生成の画面へ移ると消える。温度とエンジンの欄は生成の画面にあり、サイドバーはふつうのツリー。</summary>
    [Fact]
    public void Run_ShowsABarOnOtherPages() => Run((shell, hub) =>
    {
        shell.OpenCreatePage(ShellViewModel.ResultsLabel);
        Assert.False(shell.ShowInnerTree);
        DemoKiln.PoseRun(hub);
        var bar = Assert.Single(shell.Activities);
        Assert.Equal(75, bar.Percent);
        Assert.True(bar.CanCancel);
        bar.Open!.Execute(null);
        Assert.Equal(ShellViewModel.GenerateLabel, shell.CreatePageName);
        Assert.Empty(shell.Activities);
        shell.OpenCreatePage(ShellViewModel.ModelsLabel);
        Assert.Single(shell.Activities);
        hub.Run.Phase = RunPhase.Done;
        Assert.Empty(shell.Activities);
        var page = new GeneratePage(shell, hub);
        Assert.IsType<HeatCard>(((System.Windows.Controls.ContentControl)page.FindName("HeatHost")).Content);
        page.Close();
    });

    /// <summary>生成の画面は、点が線で「生成結果」につながる（2027-01-02 ユーザー希望）。どの大きさの窓でも、点は重ならず、幅からはみ出さない。</summary>
    [Fact]
    public void Generate_IsABoardOfNodes() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        UiThread.Layout(page, 1600, 900);
        page.OnShown();
        Wait(page.Loading);
        var board = (FlowBoard)page.FindName("Board");
        var scroll = (ScrollViewer)page.FindName("BoardScroll");
        foreach (var mode in new[] { "txt2img", "img2img", "img2vid", "txt2vid" }) // 「画像から動画」を開く前でも、落ちずに開く
        {
            page.Mode = mode;
            foreach (var (width, height) in new[] { (2400.0, 1200.0), (1450, 700), (1100, 760), (700, 800), (420, 700) })
            {
                UiThread.Layout(page, width, height);
                UiThread.Layout(page, width, height);
                var spots = board.Buttons.Where(x => x.Visibility == Visibility.Visible)
                    .Select(x => (Id: ((FlowTile)x.DataContext).Node.Id, At: new Rect(x.TranslatePoint(default, board), x.RenderSize))).ToList();
                Assert.All(spots, p => Assert.True(p.At.Width > 0 && p.At.Left >= 0 && p.At.Right <= board.ActualWidth + 0.5, $"{mode} {width} {p}"));
                for (var i = 0; i < spots.Count; i++)
                    for (var j = i + 1; j < spots.Count; j++)
                        Assert.False(Rect.Intersect(spots[i].At, spots[j].At) is { IsEmpty: false, Width: > 1, Height: > 1 }, $"{mode} {width}×{height} {spots[i]} {spots[j]}");
                // どの点からも、たどると生成結果に着く
                foreach (var (id, _) in spots)
                {
                    var at = id;
                    for (var n = 0; at != "goal" && n < 12; n++)
                        at = board.Links.First(l => l.From == at).To;
                    Assert.Equal("goal", at);
                }
                if (width >= 1450)
                    Assert.Equal((true, 0), (board.IsWide, scroll.ScrollableHeight)); // 広い窓では、送らずに全部見える
            }
            Assert.False(board.IsWide);
        }
        page.Close();
    });

    /// <summary>点を押すと、その値だけを変える小さな窓が開く。変えた値は点の下に出て、Esc・外を押すと閉じる。</summary>
    [Fact]
    public void ANode_OpensItsValues_AndShowsThem() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        UiThread.Layout(page, 1300, 800);
        page.OnShown();
        Wait(page.Loading);
        var board = (FlowBoard)page.FindName("Board");
        var sheet = (FrameworkElement)page.FindName("Sheet");
        void Press(string id) => board.ButtonOf(id).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        page.Image.Load(new GeneratePreset { Body = "" });
        page.CloseNode();
        Assert.True(board.TileOf("prompt").NeedsCare);

        Press("prompt");
        Assert.Equal(("prompt", Visibility.Visible, true), (page.OpenedNode, sheet.Visibility, board.IsPaused));
        UiThread.Layout(page, 1300, 800);
        Descendants<TextBox>(page.Image.Prompt).First(t => t.IsVisible || t.AcceptsReturn).Text = "a quiet harbor at dawn";
        page.CloseNode();
        Assert.Equal((null, Visibility.Collapsed, false), (page.OpenedNode, sheet.Visibility, board.IsPaused));
        Assert.Equal(("a quiet harbor at dawn", false), (board.TileOf("prompt").Value, board.TileOf("prompt").NeedsCare));

        // どの点の窓も、幅 420 の画面に収まる
        foreach (var id in board.Buttons.Where(x => x.Visibility == Visibility.Visible).Select(x => ((FlowTile)x.DataContext).Node.Id).ToList())
        {
            Press(id);
            UiThread.Layout(page, 420, 700);
            var card = (FrameworkElement)page.FindName("SheetCard");
            Assert.True(card.ActualWidth is > 200 and <= 420 && card.ActualHeight <= 700, $"{id} {card.RenderSize}");
            page.CloseNode();
        }

        DemoKiln.PoseRun(hub); // 生成中は、進み具合の輪と今の絵
        Wait(page.Pictures);
        Assert.NotNull(board.Progress);
        Assert.True(board.TileOf("goal").HasPicture);
        page.Close();
    });

    private sealed class Venice(string content) : System.Net.Http.HttpMessageHandler
    {
        public int Asked { get; private set; }

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancel)
        {
            Asked++;
            var body = new System.Text.Json.Nodes.JsonObject { ["choices"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["message"] = new System.Text.Json.Nodes.JsonObject { ["content"] = content } }) };
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(body.ToJsonString()) });
        }
    }

    /// <summary>Venice の案を使って作った絵に「よい！」を付けると、案の題名でプロンプトが残る（2027-01-02）。ほかの絵は、題名を付けてもらう。</summary>
    [Fact]
    public void Venice_ThinksUpPrompts_AndKeepsTheGoodOnes() => Run((shell, hub) =>
    {
        foreach (var r in hub.Store.Recipes())
            hub.Store.DeleteRecipe(r.Id);
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        Assert.Empty(Descendants<TextBox>(page.Image.Assist)); // 使わない設定では、欄を出さない
        new VeniceSettings { IsOn = true, Model = "fake", ModelName = "架空のモデル" }.Save(hub);
        page.OnShown(); // 設定から戻ると、欄が出る
        Wait(page.Loading);
        page.Image.Load(new GeneratePreset { Body = "" });
        (page.Image.State.OrientationPicked, page.Image.State.Size) = (false, null);

        var image = hub.Store.Out(new OutFilter(OutTab.All), 50).Select(o => o.Image).OfType<KilnImage>().First(i => i.Adopted && PromptTags.OfImage(i.Positive).Count > 1);
        var body = string.Join(", ", PromptTags.OfImage(image.Positive).Take(2));
        var web = new Venice($$"""{"ideas":[{"title":"架空の題名","body":"{{body}}","note":"","orientation":"landscape"}]}""");
        page.Image.Assist.Client = () => new VeniceClient(() => "test-key", web);
        Descendants<TextBox>(page.Image.Assist).Single().Text = "夜の海";
        Wait(page.Image.Assist.AskAsync(change: false));
        var idea = Assert.Single(page.Image.Assist.Ideas);
        page.Image.Assist.Use(idea);
        Assert.StartsWith(body, page.Image.State.Body);
        Assert.Equal("landscape", page.Image.State.Orientation);
        page.Close();

        var client = new VeniceClient(() => "test-key", web);
        string? Rated(long id)
        {
            var work = GoodPrompts.RatedAsync(hub, id, client);
            Wait(work);
            return work.Result;
        }
        hub.Store.SetRating(image.Id, 4);
        Assert.Null(Rated(image.Id)); // 「いいね」では保存しない
        hub.Store.SetRating(image.Id, 5);
        Assert.Equal(("架空の題名", 1), (Rated(image.Id), web.Asked)); // 案の題名を使い、もう一度は送らない
        Assert.Contains(hub.Store.Recipes(), r => r.Name == "架空の題名" && r.Body == body);
        Assert.Null(Rated(image.Id)); // 2 回は保存しない

        hub.SaveUi("venice_ideas", Array.Empty<PromptIdea>());
        hub.Store.DeleteRecipe(hub.Store.Recipes().Single(r => r.Name == "架空の題名").Id);
        web = new Venice("""{"title":"付けてもらった題名"}""");
        client = new VeniceClient(() => "test-key", web);
        Assert.Equal("付けてもらった題名", Rated(image.Id));
        new VeniceSettings { IsOn = true, Model = "fake", KeepsGood = false }.Save(hub);
        hub.Store.DeleteRecipe(hub.Store.Recipes().Single(r => r.Name == "付けてもらった題名").Id);
        Assert.Null(Rated(image.Id));
    });

    /// <summary>ワイルドカードの案は、押すまで欄に入らず、「保存」を押すまで書かない。</summary>
    [Fact]
    public void Venice_ChangesWildcards_OnlyWhenAsked() => Run((shell, hub) =>
    {
        new VeniceSettings { IsOn = true, Model = "fake" }.Save(hub);
        hub.Store.SaveWildcard("架空の服", ["coat", "hat"]);
        var page = new PromptsPage(shell, hub) { Venice = () => new VeniceClient(() => "test-key", new Venice("""{"add":["scarf"],"remove":["hat"],"note":"冬らしく"}""")) };
        page.OnShown();
        Wait(page.Loading);
        page.Open(PromptsPage.Tab.Wildcards);
        Wait(page.Loading);
        var list = (ListBox)page.FindName("List");
        list.SelectedItem = list.Items.Cast<object>().Single(r => ((PromptRow)r).Title == "架空の服");
        Wait(page.Loading);
        var form = (Panel)page.FindName("Form");
        TextBox Box(string name) => Descendants<TextBox>(form).Single(t => System.Windows.Automation.AutomationProperties.GetName(t).StartsWith(name, StringComparison.Ordinal));
        void Press(string text) => Descendants<Button>(form).Single(b => b.Content as string == text).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Box("Veniceに頼むこと").Text = "冬の服に";
        Press("案を出す");
        Wait(page.Assisting);
        var words = Descendants<TextBox>(form).Single(t => t.Text.Contains("coat"));
        Assert.Contains("hat", words.Text);
        Press("この案を欄に入れる");
        Assert.Equal(["coat", "scarf"], words.Text.Split('\n', StringSplitOptions.TrimEntries));
        Assert.Equal(["coat", "hat"], hub.Store.Wildcards().Single(w => w.Name == "架空の服").Items);
    });

    /// <summary>キャラクターのタブは、作ったものがある間だけ出る。なければ「生成」の「キャラクターを作る…」から開ける。</summary>
    [Fact]
    public void Prompts_HideTheCharactersTab_UntilThereIsOne() => Run((shell, hub) =>
    {
        foreach (var c in hub.Store.Characters())
            hub.Store.DeleteCharacter(c.Id);
        var page = new PromptsPage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var tab = (RadioButton)((Panel)page.FindName("Tabs")).Children[(int)PromptsPage.Tab.Characters];
        Assert.Equal(Visibility.Collapsed, tab.Visibility);

        shell.OpenCharacters();
        Assert.Equal(ShellViewModel.PromptsLabel, shell.CreatePageName);
        page.OnShown();
        Wait(page.Loading);
        Assert.Equal((true, Visibility.Visible, false), (tab.IsChecked, tab.Visibility, shell.WantsCharacters));

        page.Open(PromptsPage.Tab.Recipes);
        Wait(page.Loading);
        Assert.Equal(Visibility.Collapsed, tab.Visibility);
        hub.Store.SaveCharacter(new KilnCharacter(0, "架空の子", "illustrious", "1girl", [], null, "", 0));
        page.OnShown();
        Assert.Equal(Visibility.Visible, tab.Visibility);
        page.Close();
    });

    /// <summary>プロンプトの画面: 広いときは、近い画像を入力の欄の右に並べる。品質タグ（masterpiece など）は見ない。</summary>
    [Fact]
    public void Prompts_ShowSimilarPictures_BesideTheForm() => Run((shell, hub) =>
    {
        var page = new PromptsPage(shell, hub);
        UiThread.Layout(page, 1600, 900);
        page.OnShown();
        Wait(page.Loading);
        page.PickRow(1);
        Wait(page.SideLoading);
        UiThread.Layout(page, 1600, 900);
        var (form, side) = ((FrameworkElement)page.FindName("Form"), (StackPanel)page.FindName("Side"));
        Assert.NotEmpty(side.Children.OfType<ShotWall>().Single().Shots);
        Assert.True(side.TranslatePoint(default, page).X > form.TranslatePoint(default, page).X + form.ActualWidth);
        UiThread.Layout(page, 900, 900);
        Assert.Equal(form.TranslatePoint(default, page).X, side.TranslatePoint(default, page).X);
        page.Close();
    });

    /// <summary>生成結果の右の欄は、はじめて選んだときに開く（しまってあれば開かない）。</summary>
    [Fact]
    public void Results_OpenTheSidePanel_OnlyWhenSomethingIsPicked() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        var pane = (FrameworkElement)page.FindName("PaneHost");
        Assert.Equal(Visibility.Collapsed, pane.Visibility);
        page.Select(page.Items[0]);
        Assert.Equal(Visibility.Visible, pane.Visibility);

        // 選んだ絵を、縦横の比のまま欄の上に出す。2 枚以上を選ぶと出さない（2027-01-02）
        UiThread.Layout(page, 1200, 800);
        var detail = (ResultDetail)((Panel)pane).Children[0];
        Wait(detail.PictureLoading);
        UiThread.Layout(page, 1200, 800);
        var picture = (Button)detail.FindName("PictureButton");
        Assert.IsType<System.Windows.Media.ImageBrush>(picture.Background);
        Assert.Equal(page.Items[0].Ratio, picture.ActualWidth / picture.ActualHeight, 2);
        Assert.True(picture.ActualWidth > 150, $"{picture.ActualWidth}");
        page.Select(page.Items[1], System.Windows.Input.ModifierKeys.Control);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)detail.FindName("PictureHost")).Visibility);
        page.Close();

        hub.SaveUi("resultsPane", false);
        page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        page.Select(page.Items[0]);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)page.FindName("PaneHost")).Visibility);
        page.Close();
    });

    /// <summary>アップスケールの順番待ちは右下のバーに出し、終わると消える。</summary>
    [Fact]
    public void Upscale_ShowsABarUntilDone() => Run((shell, hub) =>
    {
        void Say(long? current, long[] pending, int done, string? waiting = null) =>
            hub.OnEngineEvent("upscale-queue", JsonSerializer.SerializeToElement(new { current, currentPath = (string?)null, pending, done, failed = 0, dropped = 0, total = 4, waiting, error = (string?)null }, EngineProtocol.Json));
        Say(11, [12, 13], 1);
        var bar = Assert.Single(shell.Activities);
        Assert.Equal(25, bar.Percent);
        Assert.True(bar.CanCancel);
        Say(null, [13], 3, "heat");
        Assert.Equal("GPUが冷めるのを待っています", bar.Detail);
        Say(null, [], 4);
        Assert.Empty(shell.Activities);
    });

    /// <summary>生成エンジンが止まったら、ダウンロードと拡大を「動いている」まま残さない（残すと、入れ直すこともできない）。</summary>
    [Fact]
    public void WhenTheEngineStops_DownloadsAndUpscalesDoNotStayActive() => Run((shell, hub) =>
    {
        JsonElement Of(object data) => JsonSerializer.SerializeToElement(data, EngineProtocol.Json);
        hub.OnEngineEvent("download-update", Of(new { key = "model:1", name = "架空のモデル", state = "downloading", received = 5, total = 10, dest = "", message = (string?)null, modelId = 7, versionId = 8 }));
        hub.OnEngineEvent("download-update", Of(new { key = "model:2", name = "架空の済み", state = "done", received = 10, total = 10, dest = "", message = (string?)null, modelId = 7, versionId = 9 }));
        hub.OnEngineEvent("upscale-queue", Of(new { current = 11, pending = new[] { 12 }, done = 0, failed = 0, dropped = 0, total = 2, waiting = (string?)null, error = (string?)null }));
        Assert.Equal(1, hub.ActiveDownloads);
        Assert.Contains("ダウンロード中", hub.Unfinished?.Now); // 閉じる前に確かめる
        Assert.NotEmpty(shell.Activities);

        hub.LetGoOfWork();
        Assert.Equal(0, hub.ActiveDownloads);
        Assert.Null(hub.Unfinished);
        Assert.True(hub.Downloads.Single(d => d.Key == "model:1").IsFailed);
        Assert.Equal("done", hub.Downloads.Single(d => d.Key == "model:2").State);
        Assert.Empty(shell.Activities);
    });

    /// <summary>途中で止まった予約には「続きを生成する」が出る。</summary>
    [Fact]
    public void Queue_OffersToResumeInterruptedRuns() => Run((shell, hub) =>
    {
        var panel = new QueuePanel(new GeneratePage(shell, hub), shell, hub);
        Assert.Single(Descendants(panel).OfType<System.Windows.Controls.Button>(), b => b.Content is "続きを生成する");
        panel.Close();

        static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root) =>
            System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>().SelectMany(c => Descendants(c).Prepend(c));
    });

    /// <summary>気に入ったプロンプトは、できた絵からも、書いている欄からも名前を付けて保存できる（2026-12-22 ユーザー「良いプロンプトだなと思ったら保存したい」）。</summary>
    [Fact]
    public void AGoodPrompt_IsSavedFromThePictureAndTheForm() => Run((shell, hub) =>
    {
        var results = new ResultsPage(shell, hub);
        Wait(results.LoadAsync());
        var item = results.Items.First(i => i.Image is { Seed: not null, Checkpoint: not null } && i.Prompt.Length > 0);
        var before = hub.Store.Recipes().Select(r => r.Id).ToHashSet();
        var menu = new ContextMenu();
        results.FillMenu(menu, item);
        if (results.Items.Count(i => i.IsSelected) != 1)
        {
            results.Select(item);
            menu.Items.Clear();
            results.FillMenu(menu, item);
        }
        menu.Items.OfType<MenuItem>().Single(m => (string)m.Header == "プロンプトを保存…").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (hub.Store.Recipes().All(r => before.Contains(r.Id)) && DateTime.UtcNow < until)
            Wait(Task.Delay(20));
        var saved = Assert.Single(hub.Store.Recipes(), r => !before.Contains(r.Id));
        Assert.Equal(("お気に入り", item.Prompt.Trim()), (saved.Name, saved.Body));
        Assert.Contains($"シード: {item.Image!.Seed}", saved.Note);
        Assert.Contains("モデル: ", saved.Note);
        results.Close();

        shell.PendingPreset = new GeneratePreset { Label = "見本", Mode = "txt2img", Body = "a quiet harbor at dawn", BaseModel = "z_image" };
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        before = hub.Store.Recipes().Select(r => r.Id).ToHashSet();
        Descendants<Button>(page.Image.Prompt).Single(b => b.Content as string == "保存").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        saved = Assert.Single(hub.Store.Recipes(), r => !before.Contains(r.Id));
        Assert.Equal(("a quiet harbor at dawn", "z_image"), (saved.Body, saved.BaseModel));
        page.Close();
    });

    /// <summary>「生成の値」の窓には、それぞれの値の意味を小さく出す。たたんだ欄は作らない（2026-12-22 ユーザー指定）。</summary>
    [Fact]
    public void TheValuesNode_ExplainsEachValue() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var values = page.Image.Values;
        Assert.All([page.Image.Prompt, page.Image.Negative, page.Image.Finish, values], p => Assert.Empty(Descendants<Expander>(p)));
        Assert.Contains(Descendants<TextBox>(values), t => System.Windows.Automation.AutomationProperties.GetName(t) == "CFG");
        // それぞれの値の意味を、欄のそばに小さく出す（2026-12-22 ユーザー指定）。サンプラーは、選んだもののひとことに替わる
        var texts = Descendants<TextBlock>(values).ToList();
        Assert.All(["base", "steps", "cfg", "clipSkip", "seed"], k => Assert.Contains(texts, t => t.Text == CreateHelp.Of(k)));
        page.Image.State.Sampler = "er_sde";
        page.Image.PoseValues(run: true);
        texts = Descendants<TextBlock>(values).ToList();
        Assert.Contains(texts, t => t.Text.StartsWith(CreateHelp.Of("sampler") + "er_sde：", StringComparison.Ordinal));
        page.Close();
    });

    /// <summary>参考プロンプトは、取り込んだものがある間だけタブを出し、中身でも探せて、保存したプロンプトに写せる（2026-12-22 ユーザー希望）。壊れたファイルは飛ばす。</summary>
    [Fact]
    public void ThePromptLibrary_CanBeSearchedAndKept() => Run((shell, hub) =>
    {
        var page = new PromptsPage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var tab = (RadioButton)((Panel)page.FindName("Tabs")).Children[(int)PromptsPage.Tab.Library];
        Assert.Equal(Visibility.Collapsed, tab.Visibility);

        DemoKiln.WriteLibrary(hub.Store.DataDir);
        File.WriteAllText(Path.Combine(PromptLibrary.FolderOf(hub.Store.DataDir), "broken.json"), "{");
        page.OnShown();
        Wait(page.Loading);
        Assert.Equal(Visibility.Visible, tab.Visibility);
        page.Open(PromptsPage.Tab.Library);
        Wait(page.Loading);
        Assert.Equal(40, page.Rows.Count);
        page.PickRow(0);
        Wait(page.SideLoading);
        var side = (Panel)page.FindName("Side"); // 作例は、控えがあれば取りに行かずに出す
        Assert.Equal(2, side.Children.OfType<ShotWall>().Single().Shots.Count);
        Assert.Equal("作例", side.Children.OfType<TextBlock>().First().Text);
        page.PickRow(2);
        Wait(page.SideLoading);
        Assert.Equal("同じ見出しの作例", side.Children.OfType<TextBlock>().First().Text);
        page.PickRow(4);
        Assert.Empty(side.Children);
        var genres = (ListBox)page.FindName("Genres"); // 見出しの中のジャンル。「そのほか」は最後
        Assert.Equal([("", "すべて"), ("服・小物", "全身コーデ"), ("服・小物", "和服・民族衣装"), ("画面づくり", "背景・場所"), ("そのほか", "そのほか")], genres.Items.Cast<GenreRow>().Select(g => (g.Group, g.Name)));
        genres.SelectedIndex = 4;
        var list = (ListBox)page.FindName("List");
        Assert.Equal([("架空の海辺のプロンプト集", 2, true), ("架空の服のプロンプト集", 2, true)], page.Heads.Select(h => (h.Article, h.Count, h.IsOpen)));
        Assert.Equal(6, list.Items.Count); // 記事の見出し 2 つと、その中のプロンプト
        genres.SelectedIndex = 0;
        page.Search.Text = "wool 07";
        Assert.Equal(["架空の灯台 07"], list.Items.OfType<PromptRow>().Select(r => r.Title));

        var before = hub.Store.Recipes().Count;
        Descendants<Button>((Panel)page.FindName("Bar")).Single(b => (string)b.Content == "保存したプロンプトに入れる").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var kept = hub.Store.Recipes().Single(r => r.Name == "架空の灯台 07");
        Assert.Equal(before + 1, hub.Store.Recipes().Count);
        Assert.Contains("https://example.com/7", kept.Note);
        page.Close();
    });

    /// <summary>参考プロンプトが多いときは記事をしまって出し、押すと開く。しまっても、右の詳細は消さない（2026-12-23 ユーザー希望「グループ分けして見やすくしてほしい」）。</summary>
    [Fact]
    public void ThePromptLibrary_FoldsTheArticles() => Run((shell, hub) =>
    {
        var folder = Directory.CreateDirectory(PromptLibrary.FolderOf(hub.Store.DataDir)).FullName;
        File.WriteAllText(Path.Combine(folder, "a.json"), System.Text.Json.JsonSerializer.Serialize(new { name = "架空のサイト", items = Enumerable.Range(0, 90)
            .Select(i => new LibraryPrompt($"架空の題 {i}", $"架空の記事 {i / 30}", "https://example.com/", [], $"prompt {i}") { Genre = i < 60 ? "服：和服" : "絵柄" }) }));
        var page = new PromptsPage(shell, hub);
        page.Open(PromptsPage.Tab.Library);
        Wait(page.Loading);
        var list = (ListBox)page.FindName("List");
        Assert.Equal([("服：和服", "架空の記事 0"), ("服：和服", "架空の記事 1"), ("絵柄", "架空の記事 2")], page.Heads.Select(h => (h.Genre, h.Article)));
        Assert.Equal((3, "90 件・3 記事"), (page.ShownRows, shell.CreateCountText));

        void Press(PromptHead head)
        {
            page.Measure(new Size(1200, 900));
            page.Arrange(new Rect(0, 0, 1200, 900));
            page.UpdateLayout();
            list.ScrollIntoView(head);
            page.UpdateLayout();
            ((UIElement)list.ItemContainerGenerator.ContainerFromItem(head)).RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseUpEvent });
        }
        var second = page.Heads[1];
        Press(second);
        Assert.Equal((33, true), (page.ShownRows, second.IsOpen));
        Assert.Equal("架空の題 30", ((PromptRow)list.Items[2]).Title);
        list.SelectedIndex = 4;
        var form = (Panel)page.FindName("Form");
        Assert.Equal("架空の題 32", form.Children.OfType<TextBlock>().First().Text);
        list.SelectedIndex = 1; // 矢印で見出しへ移っても、右はそのまま
        Assert.Equal("架空の題 32", form.Children.OfType<TextBlock>().First().Text);
        Press(second);
        Assert.Equal((3, false), (page.ShownRows, second.IsOpen));
        Assert.Equal("架空の題 32", form.Children.OfType<TextBlock>().First().Text);
        Press(second);
        Assert.Equal("架空の題 32", ((PromptRow)list.SelectedItem).Title);

        page.Search.Text = "題 8"; // 少なければ、押さなくても開いている
        Assert.All(page.Heads, h => Assert.True(h.IsOpen));
        page.Search.Text = ""; // 自分で開いた記事だけ、開いたまま
        Assert.Equal([false, true, false], page.Heads.Select(h => h.IsOpen));
        page.Close();
    });

    /// <summary>退避先を読み終わるまで、前に読んだ OFF を残す。ON に戻したものは 2 行にしない。</summary>
    [Fact]
    public void ArchivedModels_StayUntilReadAgain_WithoutTwins()
    {
        static LocalModel M(string name, bool archived) => new("LORA", name, name, 1, null, archived, null);
        var shown = CreateHub.WithArchived([M("a/one.safetensors", false)], [M("A/One.safetensors", true), M("two.safetensors", true), M("three.safetensors", false)]);
        Assert.Equal([("a/one.safetensors", false), ("two.safetensors", true)], shown.Select(m => (m.Name, m.Archived)));
    }

    /// <summary>「日本語を英語にする」は、訳す日本語があるときだけ押せる。頼めなければ、書いた文を残して理由を出す（2026-12-22 ユーザー希望）。</summary>
    [Fact]
    public void Translating_NeedsJapanese_AndKeepsTheTextWhenItFails() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var form = page.Image;
        var button = Descendants<Button>(form.Prompt).Single(b => b.Content as string == "日本語を英語にする");
        form.SetBody("red umbrella, __天気__, {場所}, <lora:架空:0.8>");
        Assert.False(button.IsEnabled);
        form.SetBody("赤い傘, __天気__");
        Assert.True(button.IsEnabled);
        Wait(form.TranslateAsync()); // 見本の生成エンジンは中身がないので、起動できない
        Assert.Equal("赤い傘, __天気__", form.State.Body);
        Assert.True(button.IsEnabled);
        Assert.Contains(((Panel)button.Parent).Children.OfType<TextBlock>(), t => t.Visibility == Visibility.Visible && t.Text.Length > 0);
        page.Close();
    });

    /// <summary>作例は、記事と同じサイトの https の画像だけ（取り込んだファイルに書かれた、よその場所へつながない）。</summary>
    [Theory]
    [InlineData("https://example.com/a/b.webp", ".webp")]
    [InlineData("https://example.com/a/b.PNG?x=1", ".png")]
    [InlineData("http://example.com/a/b.webp", null)]
    [InlineData("https://example.com:8443/a/b.webp", null)]
    [InlineData("https://other.example.com/a/b.webp", null)]
    [InlineData("https://example.com/a/b.exe", null)]
    [InlineData("file:///C:/a/b.png", null)]
    [InlineData("b.png", null)]
    public void LibraryPictures_ComeOnlyFromTheArticlesSite(string image, string? kind)
    {
        var name = PromptLibrary.PictureName(new LibraryPrompt("架空", "架空の記事", "https://example.com/article", [], "a lighthouse"), image);
        Assert.Equal(kind, name is null ? null : Path.GetExtension(name));
        Assert.Matches("^([0-9a-f]{24}\\.[a-z]+)?$", name ?? "");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T t ? [t] : Array.Empty<T>()).Concat(Descendants<T>(c)));

    private static readonly PartsInfo NeedsParts = new(true, true, true, "z_image", "", ["架空の文.safetensors"], ["架空の絵.safetensors"], "架空の文.safetensors", "架空の絵.safetensors", []);

    /// <summary>予約にも、別に読み込むもの（テキストエンコーダー・VAE）を付ける。一覧は ComfyUI に聞くので、動いていなければ起動してから聞く。</summary>
    [Fact]
    public void QueuedRuns_CarryTheirParts() => Run((shell, hub) =>
    {
        var asked = new List<string>();
        var up = false;
        hub.FakeEngine = (cmd, args, _) =>
        {
            up |= cmd == "comfy_demand";
            asked.Add(cmd == "comfy_demand" ? $"{cmd} {args.GetProperty("asked").GetBoolean()}" : cmd);
            object? answer = cmd switch
            {
                "comfy_demand" => "ready",
                "model_parts" => up ? NeedsParts : NeedsParts with { TextEncoders = [], Vaes = [], SuggestTextEncoder = null, SuggestVae = null, ComfyError = "つながりません" },
                _ => null,
            };
            return Task.FromResult(answer);
        };
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var task = page.Image.FillForQueueAsync(new RunRequest { Params = new GenParams { Checkpoint = page.Image.State.Checkpoint }, Target = 1 });
        Wait(task);
        var (request, error) = task.Result;
        Assert.Equal("", error);
        Assert.Equal(("架空の文.safetensors", "架空の絵.safetensors"), (request!.Params.Parts!.TextEncoder, request.Params.Parts.Vae));
        Assert.Contains("comfy_demand True", asked);
        page.Close();
    });

    /// <summary>落ちた ComfyUI は、頼んだときに 1 回だけ起動し直す。また落ちたら、繰り返さずに止まったと知らせる。</summary>
    [Fact]
    public void ACrashedComfyUi_IsStartedAgainOnce_WhenAsked() => Run((_, hub) =>
    {
        var asked = new List<bool>();
        hub.FakeEngine = (_, args, _) =>
        {
            asked.Add(args.GetProperty("asked").GetBoolean());
            if (asked.Count > 1)
                hub.ComfyState = "crashed";
            return Task.FromResult<object?>(asked.Count == 1 ? "starting" : "off");
        };
        var error = Assert.Throws<EngineException>(() => Wait(hub.EnsureComfyAsync(asked: true)));
        Assert.Equal([true, false], asked);
        Assert.Contains("ComfyUI が止まりました", error.Message);
    });

    /// <summary>選んでいるモデルが手元にない・OFF のときは、始める前に止めて理由を出す（それまでは、始めてから失敗した）。</summary>
    [Fact]
    public void AMissingModel_IsToldBeforeStarting() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        page.Image.SetBody("1girl, sunset");
        Assert.True(page.StartButton.IsEnabled);
        page.Image.State.Checkpoint = "消した架空のモデル.safetensors";
        page.Image.SetBody("1girl, sunset, sea");
        Assert.False(page.StartButton.IsEnabled);
        Assert.Contains("選んでいるモデルがありません", page.Image.Blocked);
        page.Close();
    });

    /// <summary>設定の食い違いの注意は、プロンプトを消したら消える。翻訳を待つ間にほかのプロンプトを読み込んだら、そちらを残す。</summary>
    [Fact]
    public void LateAnswers_DoNotOverwriteTheForm() => Run((shell, hub) =>
    {
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var form = page.Image;
        var late = new TaskCompletionSource<object?>();
        hub.FakeEngine = (cmd, _, _) => cmd == "llm_translate" ? late.Task : Task.FromResult<object?>(null);
        form.SetBody("赤い傘");
        var translating = form.TranslateAsync();
        form.SetBody("1girl, sunset");
        late.SetResult("red umbrella");
        Wait(translating);
        Assert.Equal("1girl, sunset", form.State.Body);
        page.Close();
    });

    /// <summary>選んでいた絵をごみ箱・除外にしたあとの矢印は、その場所から続ける（先頭に戻らない）。</summary>
    [Fact]
    public void Results_ArrowsGoOnFromTheGap() => Run((shell, hub) =>
    {
        foreach (var (key, step) in new[] { (Key.Right, 0), (Key.Left, -1) })
        {
            var page = new ResultsPage(shell, hub);
            Wait(page.LoadAsync());
            var at = Enumerable.Range(3, page.Items.Count - 5).First(i => page.Items[i].Image is not null);
            var (item, next) = (page.Items[at], page.Items[key == Key.Right ? at + 1 : at - 1]);
            page.Select(item);
            page.SetAdopted([item], false);
            Wait(page.LoadAsync());
            Assert.DoesNotContain(page.Items, i => i.Key == item.Key);
            Assert.True(page.HandleKey(key, ModifierKeys.None));
            Assert.Equal(next.Key, Assert.Single(page.Selected).Key);
            Assert.Equal(at + step, page.Items.ToList().IndexOf(page.Selected[0]));
            page.Close();
        }
    });

    /// <summary>絞り込んでいたタグの付いたプロンプトがなくなったら、絞り込みをやめる（空の一覧から戻れなくなるため）。</summary>
    [Fact]
    public void Prompts_ForgetATagNobodyHas() => Run((shell, hub) =>
    {
        hub.Store.SaveRecipe(new KilnRecipe(0, "架空の札つき", "lighthouse", "illustrious", ["架空の札"], "", 0, 0, 0));
        var page = new PromptsPage(shell, hub);
        page.OnShown();
        page.Open(PromptsPage.Tab.Recipes);
        Wait(page.ReloadAsync());
        var all = page.Rows.Count;
        page.PickTag("架空の札");
        Assert.Equal(1, page.ShownRows);
        hub.Store.DeleteRecipe(hub.Store.Recipes().Single(r => r.Name == "架空の札つき").Id);
        Wait(page.ReloadAsync());
        Assert.Equal(all - 1, page.ShownRows);
        page.Close();
    });

    /// <summary>今は手元にないモデルを決めてあるキャラクターを直して保存しても、モデルは消えない。</summary>
    [Fact]
    public void Characters_KeepAModelThatIsMissing() => Run((shell, hub) =>
    {
        foreach (var c in hub.Store.Characters())
            hub.Store.DeleteCharacter(c.Id);
        hub.Store.SaveCharacter(new KilnCharacter(0, "架空の子", "illustrious", "1girl", [], "消した架空のモデル.safetensors", "", 0));
        var page = new PromptsPage(shell, hub);
        page.OnShown();
        page.Open(PromptsPage.Tab.Characters);
        Wait(page.ReloadAsync());
        page.PickRow(0);
        var view = (DependencyObject)page;
        Descendants<Button>(view).First(b => b.Content as string == "保存").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal("消した架空のモデル.safetensors", hub.Store.Characters().Single().Checkpoint);
        page.Close();
    });

    /// <summary>保存していない「セットで入れる語」は、一覧を読み直しても残る。</summary>
    [Fact]
    public void Models_KeepUnsavedWords_WhenTheListIsReadAgain() => Run((shell, hub) =>
    {
        var page = new ModelsPage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        page.PickFirst("LORA");
        Wait(page.DetailLoading);
        TextBox Words() => ((Panel)page.FindName("Detail")).Children.OfType<TextBox>().Single(t => System.Windows.Automation.AutomationProperties.GetName(t) == "セットで入れる語");
        Words().Text = "書きかけの語";
        var before = Words();
        Wait(page.ReloadAsync());
        Wait(page.DetailLoading);
        Assert.NotSame(before, Words());
        Assert.Equal("書きかけの語", Words().Text);
        page.Close();
    });

    /// <summary>★を付けると記録に書かれ、除外にすると「すべて」から消える。</summary>
    [Fact]
    public void Results_StarsAndRejectingAreSaved() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        var item = page.Items.First(i => i.Image is { Rating: 0 });
        var count = page.Items.Count;
        page.SetRating([item], 6);
        Assert.Equal(6, hub.Store.Image(item.Image!.Id)!.Rating);
        page.SetAdopted([item], false);
        Wait(page.LoadAsync());
        Assert.Equal(count - 1, page.Items.Count);
        Assert.NotEqual("fired", hub.Store.Image(item.Image.Id)!.Verdict);
        page.Close();
    });

    /// <summary>生成結果から開いたビューアで★を付けると、生成の記録に書かれ、生成結果の一覧も変わる。参考画像は「お気に入り」の★ 1 つ。ライブラリに入れたものは、作品の★も変わる。</summary>
    [Fact]
    public void Results_StarsInTheViewerGoToTheRecord() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        var item = page.Items.First(i => i.Image is { Rating: 4 });
        Wait(page.OpenAsync(item));
        Wait(shell.WhenViewedRatingLoaded());
        Assert.Equal((6, 4), (shell.ViewedStars.Count, shell.ViewedRating));
        Wait(shell.RateViewedAsync(6));
        Wait(shell.WhenViewedRatingLoaded());
        Assert.Equal((6, 6), (shell.ViewedRating, hub.Store.Image(item.Image!.Id)!.Rating));
        shell.CloseViewerCommand.Execute(null);
        Wait(page.LoadAsync());
        Assert.Equal(6, page.Items.First(i => i.Image?.Id == item.Image.Id).Rating);

        page.OpenTab(OutTab.Refs);
        Wait(page.Loading);
        var reference = page.Items.First(i => i.Ref is { FavoriteAt: null });
        Wait(page.OpenAsync(reference));
        Wait(shell.WhenViewedRatingLoaded());
        Assert.Equal("お気に入り", Assert.Single(shell.ViewedStars).Name);
        Wait(shell.PressStarCommand.ExecuteAsync(shell.ViewedStars[0]));
        Assert.NotNull(hub.Store.Find(reference.Shown).Ref!.FavoriteAt);
        shell.CloseViewerCommand.Execute(null);
        page.Close();

        Directory.CreateDirectory(_temp.Combine("E"));
        Wait(shell.ReloadAsync());
        var image = hub.Store.Out(new OutFilter(OutTab.Adopted), 50).Select(o => o.Image!).First(i => i.Rating == 5);
        Wait(shell.AddCreatedToLibraryAsync([new CreatedFile(image.Path, image.Rating)], (_, to) => hub.Store.MoveImage(image.Path, to)));
        Wait(shell.ReloadAsync());
        var moved = hub.Store.Image(image.Id)!.Path;
        Wait(shell.OpenArrivalsAsync(moved, [moved], "生成結果", showInfo: true));
        Wait(shell.RateViewedAsync(2));
        Assert.Equal(2, hub.Store.Image(image.Id)!.Rating);
        Assert.Equal(2, shell.Works.Single().Work.Rating);
        Assert.False(shell.ShowRatings); // 作品の★を使わない設定でも、生成したものには付けられる
        shell.CloseViewerCommand.Execute(null);
    });

    /// <summary>生成結果のビューア（2027-01-02）: 情報の欄を閉じても「詳細」で出し直せる。除外すると次の画像へ送り、戻ると採用に戻せる。</summary>
    [Fact]
    public void Results_ViewerBringsTheInfoBack_AndExcludes() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        var item = page.Items.Where(i => i.Image is { Adopted: true }).First();
        Wait(page.OpenAsync(item));
        Wait(shell.WhenViewedRatingLoaded());
        var actions = new WorkActions { DataContext = shell };
        UiThread.Layout(actions, 300, 60);
        Assert.False(shell.HasActionWork);
        var info = (Button)actions.FindName("InfoButton");
        Assert.Equal((true, false), (info.IsEnabled, actions.DeleteButton.IsEnabled));
        info.Command.Execute(null);
        Assert.False(shell.IsWorkInfoVisible);
        info.Command.Execute(null);
        Assert.True(shell.IsWorkInfoVisible);

        Assert.Equal((true, "除外"), (shell.CanExcludeViewed, shell.ExcludeViewedText));
        Wait(shell.ToggleViewedAdoptedCommand.ExecuteAsync(null));
        Wait(shell.WhenViewedRatingLoaded());
        Assert.False(hub.Store.Image(item.Image!.Id)!.Adopted);
        Assert.NotEqual(item.Shown, shell.ActionWork!.Work.SourcePath);
        Assert.Equal("除外", shell.ExcludeViewedText);
        shell.CloseViewerCommand.Execute(null);

        page.OpenTab(OutTab.Rejected);
        Wait(page.Loading);
        var excluded = page.Items.Single(i => i.Image!.Id == item.Image.Id);
        Wait(page.OpenAsync(excluded));
        Wait(shell.WhenViewedRatingLoaded());
        Assert.Equal("採用に戻す", shell.ExcludeViewedText);
        Wait(shell.ToggleViewedAdoptedCommand.ExecuteAsync(null));
        Assert.True(hub.Store.Image(item.Image.Id)!.Adopted);
        shell.CloseViewerCommand.Execute(null);
        page.Close();
    });

    /// <summary>未評価の仕分け（2027-01-02）: 左右に払う・矢印キーで 4 段に分け、Z で戻す。終わると一覧を 1 回読み直す。</summary>
    [Fact]
    public void Results_JudgeTheUnrated_OneByOne() => Run((shell, hub) =>
    {
        var page = new ResultsPage(shell, hub);
        Wait(page.LoadAsync());
        var waiting = ResultJudge.Waiting(hub.Store, _ => false);
        Assert.True(waiting.Count >= 5);
        var button = (Button)page.FindName("JudgeButton");
        Assert.Equal((Visibility.Visible, $"未評価 {waiting.Count:N0} 枚を仕分ける"), (button.Visibility, button.Content));

        Wait(page.OpenDeckAsync());
        var deck = page.Deck!;
        UiThread.Layout(page, 1200, 800);
        Wait(deck.PictureLoading);
        Assert.Equal((Visibility.Collapsed, waiting.Count, waiting[0].Id), (((FrameworkElement)page.FindName("Gallery")).Visibility, deck.Left, deck.Current!.Id));
        Assert.NotNull(((Border)deck.FindName("Pic")).Background);

        void Press(Key key, int left)
        {
            Assert.True(deck.HandleKey(key));
            Wait(deck.Writing);
            Assert.Equal(left, deck.Left);
        }
        deck.Release(-40); // 少し動かしただけなら付けない
        Assert.Equal(waiting.Count, deck.Left);
        deck.Release(-300);
        Wait(deck.Writing);
        Assert.Equal(waiting.Count - 1, deck.Left);
        Press(Key.Right, waiting.Count - 2);
        Press(Key.Up, waiting.Count - 3);
        Press(Key.Down, waiting.Count - 4);
        Assert.Equal([(true, 2), (true, 4), (true, 5), (false, 0)], waiting.Take(4).Select(w => hub.Store.Image(w.Id)!).Select(i => (i.Adopted, i.Rating)));
        Press(Key.Z, waiting.Count - 3);
        Assert.Equal((waiting[3].Id, true, 0), (deck.Current!.Id, hub.Store.Image(waiting[3].Id)!.Adopted, hub.Store.Image(waiting[3].Id)!.Rating));
        Assert.False(deck.HandleKey(Key.A));

        Assert.True(deck.HandleKey(Key.Escape));
        Assert.Null(page.Deck);
        Assert.Equal(Visibility.Visible, ((FrameworkElement)page.FindName("Gallery")).Visibility);
        page.Close();
    });

    /// <summary>「ライブラリに入れる」で、メディア「生成作品」の年-月へ移り、★と記録の場所も付いていく。</summary>
    [Fact]
    public void Results_AddToLibraryMovesFilesAndRecords() => Run((shell, hub) =>
    {
        Directory.CreateDirectory(_temp.Combine("E"));
        Wait(shell.ReloadAsync());
        var image = hub.Store.Out(new OutFilter(OutTab.Adopted), 50).Select(o => o.Image!).First(i => i.Rating == 5);
        var add = shell.AddCreatedToLibraryAsync([new CreatedFile(image.Path, image.Rating)], (_, to) => hub.Store.MoveImage(image.Path, to));
        Wait(add);
        Assert.True(add.Result.Added == 1, shell.StatusText + string.Join(",", add.Result.Failed));
        var moved = hub.Store.Image(image.Id)!.Path;
        Assert.StartsWith(_temp.Combine("E", "生成作品"), moved);
        Assert.True(File.Exists(moved));
        Assert.False(File.Exists(image.Path));
        Assert.True(shell.IsInCreatedLibrary(moved));
        Wait(shell.ReloadAsync());
        Assert.Equal(5, shell.Works.Single().Work.Rating);
    });

    /// <summary>モデルを OFF にすると退避先へ移り、一覧にも出る。</summary>
    [Fact]
    public void Models_TurningOffMovesToTheArchive() => Run((shell, hub) =>
    {
        var page = new ModelsPage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        Assert.Equal(10, page.Rows.Count(r => !r.IsHeading));
        var row = page.Rows.First(r => r.Name == "架空の線画");
        Wait(page.SetActiveAsync(row, false));
        Assert.True(File.Exists(Path.Combine(hub.Store.ArchiveRoot!, "loras", "Illustrious", "架空の線画.safetensors")));
        Assert.False(File.Exists(Path.Combine(hub.Store.ModelsRoot!, "loras", "Illustrious", "架空の線画.safetensors")));
        page.Close();
    });

    /// <summary>モデルの画面の右の詳細（2026-12-22 ユーザー「LoRAをモデルに移して」）: LoRA を選ぶと、セットで入れる語・ジャンルを直して保存でき、それで作った画像が並ぶ。閉じると隠れる。</summary>
    [Fact]
    public void Models_ShowTheLoraDetail_AndSaveItsWords() => Run((shell, hub) =>
    {
        var page = new ModelsPage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        var pane = (FrameworkElement)page.FindName("DetailPane");
        Assert.Equal(Visibility.Collapsed, pane.Visibility);
        page.PickFirst("LORA");
        Wait(page.DetailLoading);
        Assert.Equal(Visibility.Visible, pane.Visibility);
        var detail = (Panel)page.FindName("Detail");
        Assert.Contains(detail.Children.OfType<WrapPanel>().SelectMany(w => w.Children.OfType<Button>()), b => (string)b.Content == "このLoRAを足して生成");
        var words = detail.Children.OfType<TextBox>().Single(t => System.Windows.Automation.AutomationProperties.GetName(t) == "セットで入れる語");
        words.Text = "pale color、 soft light";
        detail.Children.OfType<Button>().Single(b => (string)b.Content == "保存").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var lora = page.Rows.First(r => r.Model?.Kind == "LORA").Model!;
        Assert.Equal("pale color, soft light", hub.Setting<Dictionary<string, string>>("lora_words", [])[CreateHub.LoraKey(lora.Name)]);

        ((ListBox)page.FindName("List")).SelectedItem = null;
        Assert.Equal(Visibility.Collapsed, pane.Visibility);
        page.Close();
    });

    /// <summary>生成結果から「この設定で」を渡すと、プロンプトとモデルが入り、生成できる状態になる。</summary>
    [Fact]
    public void Generate_TakesAPresetAndCanStart() => Run((shell, hub) =>
    {
        shell.PendingPreset = new GeneratePreset { Label = "見本", Mode = "txt2img", Body = "1girl, sunset" };
        var page = new GeneratePage(shell, hub);
        page.OnShown();
        Wait(page.Loading);
        Assert.Null(shell.PendingPreset);
        Assert.Equal("1girl, sunset", page.Image.State.Body);
        Assert.True(page.StartButton.IsEnabled);
        page.Mode = "img2vid";
        Assert.False(page.StartButton.IsEnabled); // 動かす画像を選ぶまで作れない
        page.Close();
    });

    /// <summary>サイトの右の欄は、中身のあるページでだけ出す。自分で閉じた・一覧で出したときは、次からもそうする。</summary>
    [Fact]
    public void SitePanel_OpensOnlyForPagesWithContent() => Run((shell, hub) =>
    {
        var page = new CreateSitePage(shell, hub, CreateSites.All[0], _ => { });
        void Go(SiteItem? item, bool open)
        {
            page.Pose(item, null);
            Assert.Equal(open, page.IsPanelOpen);
        }
        Go(null, false);
        Go(new SiteItem.Post(1), true);
        Go(null, false);
        page.TogglePanel(); // 一覧で出す → 出したまま
        Go(new SiteItem.Post(1), true);
        Go(null, true);
        page.TogglePanel(); // 一覧で閉じる → はじめの出し方
        Go(null, false);
        Go(new SiteItem.Post(1), true);
        page.TogglePanel(); // 中身のあるページで閉じる → 閉じたまま
        Go(new SiteItem.Post(2), false);
        Assert.False(new CreateSitePage(shell, hub, CreateSites.All[0], _ => { }).IsPanelOpen); // 作り直しても覚えている
        page.TogglePanel();
        Go(null, false);
        Go(new SiteItem.Post(2), true);
    });

    /// <summary>AIのサイトの「ダウンロード」: 右の欄に進み具合を並べ、ページを移っても出しておく。もう一度押すと、前の出し方に戻る。</summary>
    [Fact]
    public void SitePanel_ListsTheDownloads() => Run((shell, hub) =>
    {
        var page = new CreateSitePage(shell, hub, CreateSites.All[0], _ => { });
        Assert.Equal((false, false), (page.IsPanelOpen, page.ShowsDownloads));
        page.ToggleDownloads();
        Assert.Equal((true, true), (page.IsPanelOpen, page.ShowsDownloads));
        List<CreateDownload> Rows() => [.. Descendants(page.Panel).OfType<CreateDownloadRow>().Select(r => (CreateDownload)r.DataContext)];
        Assert.Empty(Rows());
        page.ToggleDownloads();
        Assert.Equal((false, false), (page.IsPanelOpen, page.ShowsDownloads));

        hub.Track(new DownloadUpdate("1-1", "架空のモデル", "downloading", 50, 100, "", null, 1, 11));
        page.ToggleDownloads();
        Assert.Equal("架空のモデル", Assert.Single(Rows()).Name);

        static IEnumerable<object> Descendants(DependencyObject root) =>
            LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => Descendants(c).Prepend(c));
    });

    /// <summary>ComfyUI の場所が決まっていなければ、準備の画面を出す。生成の記録がまだないときの設定の「作る」は、準備への案内だけ。</summary>
    [Fact]
    public void WithoutComfyUi_ShowsSetup() => Run((shell, ready) =>
    {
        Assert.True(ready.IsReady);
        Assert.True(SetupPanel.IsNeeded(ready));
        var hub = new CreateHub(_temp.Combine("none"), _temp.Combine("none-ui"), new FakeRecycleBin(), _temp.Combine("none.exe"));
        var host = new System.Windows.Controls.StackPanel();
        host.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Create/CreateParts.xaml", UriKind.Relative) });
        Assert.Single(new CreateSettings(host, shell, hub).Groups);
    }, empty: true);

    /// <summary>設定の「作る」は、変えた 1 項目だけを書き、同じまとまりのほかの値を残す。検索でも見つかる。</summary>
    [Fact]
    public void Settings_WriteOneItemAndKeepTheRest() => Run((shell, hub) =>
    {
        Assert.Null(hub.SetSetting("llm.unload_after", false));
        Assert.Equal(("架空のモデル:12b", false), (hub.Setting("llm.model", ""), hub.Setting("llm.unload_after", true)));
        Assert.Null(hub.SetSetting("launch.args", "--lowvram"));
        Assert.Equal(5, hub.Store.Settings()["launch"]!.AsObject().Count); // 土台ごと書く
        shell.OpenCreateSettings();
        var view = new ShellView { DataContext = shell };
        SnapshotRenderer.Render(view, 1400, 900);
        shell.SettingsSearch = "ComfyUI";
        SnapshotRenderer.Render(view, 1400, 900);
        var section = (FrameworkElement)view.FindPart("SettingsSectionCreate")!;
        Assert.Equal(Visibility.Visible, section.Visibility);
    });

    /// <summary>
    /// 本物の生成エンジンと ComfyUI で、生成の画面から 1 つ作る（GPU を使うので、環境変数を決めたときだけ）。
    /// MEDIASHELF_GENERATE_HOME＝kiln.db の写しを Kiln に置いた一時フォルダー（本物の .ksanhub は使わない）、MEDIASHELF_GENERATE_MODE＝txt2img・img2img・img2vid。
    /// </summary>
    [Fact]
    public void RealEngine_GeneratesFromThePage()
    {
        if (Environment.GetEnvironmentVariable("MEDIASHELF_GENERATE_HOME") is not { Length: > 0 } home || Environment.GetEnvironmentVariable("MEDIASHELF_ENGINE_EXE") is not { Length: > 0 } exe)
            return;
        Assert.DoesNotContain(".ksanhub", home);
        var mode = Environment.GetEnvironmentVariable("MEDIASHELF_GENERATE_MODE") is { Length: > 0 } m ? m : "txt2img";
        Run((shell, _) =>
        {
            var hub = shell.Create = new CreateHub(home, _temp.Combine("data"), new FakeRecycleBin(), exe);
            var log = new List<string>();
            hub.Notice += log.Add;
            hub.Run.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(RunProgress.Title) or nameof(RunProgress.Message) && $"{DateTime.Now:HH:mm:ss} {hub.Run.Title} {hub.Run.Message}" is var line && (log.Count == 0 || log[^1][9..] != line[9..]))
                    log.Add(line);
            };
            string[] Made() => mode == "img2vid" ? [.. hub.Store.Clips(limit: 10_000).Select(c => c.Path)] : [.. hub.Store.Out(new OutFilter(OutTab.Adopted), 10_000).Select(o => o.Image!.Path)];
            var before = Made();
            var source = mode == "txt2img" ? null : hub.Store.Out(new OutFilter(OutTab.Adopted), 500).Select(o => o.Image!).FirstOrDefault(i => File.Exists(i.Path));
            shell.PendingPreset = mode == "txt2img" ? new GeneratePreset { Label = "試し", Mode = mode, Body = "scenery, lake, mountain, morning, no humans" }
                : new GeneratePreset { Label = "試し", Mode = mode, Body = "scenery, lake, mountain, sunset, no humans", InitImage = source!.Path };
            var page = new GeneratePage(shell, hub);
            page.OnShown();
            Wait(page.Loading);
            page.Count = 1;
            Wait(page.StartAsync());
            var until = DateTime.UtcNow.AddMinutes(25);
            while (hub.Run.IsActive && DateTime.UtcNow < until)
                Wait(Task.Delay(500));
            File.WriteAllLines(Path.Combine(home, "generate.log"), log.Append(shell.StatusText).Append(hub.EngineDetail));
            Assert.True(hub.Run.Phase == RunPhase.Done, string.Join("\n", log));
            Assert.True(File.Exists(Assert.Single(Made().Except(before))));
            page.Close();
            hub.StopTimers();
            Wait(Task.Run(hub.StopForExitAsync));
            Assert.Equal(EngineState.Stopped, hub.Engine.State);
        });
    }

    private sealed class Dialogs(string folder) : IDialogService
    {
        public string? PickFolder(string title) => folder;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            heading == "プロンプトを保存" ? " お気に入り " : null;
    }
}
