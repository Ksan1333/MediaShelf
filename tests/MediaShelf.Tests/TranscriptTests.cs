using System.IO;
using System.Text;
using MediaShelf.App;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.Transcription;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>動画と音声の文字起こし（docs/design/features/search.md B）。文字に起こすものは偽物。</summary>
[Collection(ViewCollection.Name)]
public sealed class TranscriptTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeTranscriber _fake = new();
    private readonly string _root;

    public TranscriptTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _root = DemoLibrary.Create(_temp.Combine("E"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector())) { TranscriberFactory = () => _fake };
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class FakeTranscriber : ITranscriber
    {
        public List<string> Heard { get; } = [];
        public Action<CancellationToken>? While { get; set; }
        public string ModelName => "fake";
        public bool UsesGpu => true;
        public bool Adult { get; set; }
        public bool English { get; set; }
        public List<bool> AdultHeard { get; } = [];
        public IReadOnlyList<SpokenLine>? Said { get; set; }

        public bool TakeSound(string path, CancellationToken cancel)
        {
            if (path.Contains("壊れた", StringComparison.Ordinal))
                throw new InvalidDataException("読めません");
            Heard.Add(Path.GetFileName(path));
            return true;
        }

        public IReadOnlyList<SpokenLine> Listen(Action<double> progress, CancellationToken cancel)
        {
            AdultHeard.Add(Adult);
            While?.Invoke(cancel);
            progress(0.5);
            return Said ?? [new(1000, 2500, "今日は架空の島に来ています"), new(872_000, 875_000, "海に沈む夕日がきれい")];
        }
    }

    private IReadOnlyList<ContentHit> Find(string words) => _library.SearchTexts(words, 100, [], (_, _) => true);

    private string Video(string name)
    {
        var folder = Directory.CreateDirectory(_temp.Combine("E", "架空の旅")).FullName;
        File.WriteAllText(Path.Combine(folder, name), name);
        return Path.Combine(folder, name);
    }

    /// <summary>まとめて起こすときは、起こし終わったものを飛ばす。変わったもの・R18 の書き方が違うものは起こし直す。</summary>
    [Fact]
    public void Bulk_SkipsWhatIsAlreadyTranscribed()
    {
        var (plain, adult, changed) = (Video("旅.mp4"), Video("夜.mp4"), Video("朝.mp4"));
        _library.Transcribe([plain, adult, changed], () => false, adult: p => p == adult);
        Assert.Equal("fake ja r18", _library.GetTranscript(adult)!.Value.Info.Model);
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddMinutes(5));

        Assert.Equal([changed], _library.NotYetTranscribed([plain, adult, changed], p => p == adult));
        Assert.Equal([plain, adult, changed], _library.NotYetTranscribed([plain, adult, changed], p => p != adult)); // R18 にした・外したものは、起こし直す
    }

    /// <summary>
    /// 言葉を自動で決めていたころに、日本語を韓国語などと取り違えて起こしたもの（ハングルが混ざる・かなも英字もない）は、起こし直す。
    /// 英語だけのものは、英語の動画かもしれないので起こし直さない。
    /// </summary>
    [Fact]
    public void TranscriptsInTheWrongLanguage_AreRedone()
    {
        var (english, korean, japanese, silent, fresh, other) = (Video("英.mp4"), Video("韓.mp4"), Video("日.mp4"), Video("無.mp4"), Video("新.mp4"), Video("他.mp4"));
        var index = new IndexStore(_temp.Combine("data", IndexStore.FileName));
        void Made(string path, string model, params string[] said)
        {
            var file = new FileInfo(path);
            index.SaveTranscript(new(CatalogStore.PathKey(path), path, file.Length, MediaShelf.Organizing.FileWatcher.StampOf(file.LastWriteTimeUtc), TextState.Done, model, DateTime.UtcNow, 60),
                [.. said.Select((t, i) => new SpokenLine(i * 1000, i * 1000 + 900, t))]);
        }
        Made(english, "large-v3", "It feels so good.", "Huff...");
        Made(korean, "large-v3", "아아악!", "気持ちいい");
        Made(japanese, "large-v3", "あっ", "気持ちいいやばい", "OK");
        Made(silent, "large-v3");
        Made(fresh, "large-v3 ja", "♪"); // 日本語に決めて起こしても、かなが出なかったもの
        Made(other, "large-v3", "♪", "・・・");
        static string[] Names(IEnumerable<string> paths) => [.. paths.Select(p => Path.GetFileNameWithoutExtension(p).ToUpperInvariant()).Order(StringComparer.Ordinal)];
        Assert.Equal(["他", "新", "韓"], Names(index.TranscriptsInWrongLanguage()));

        var folder = Path.GetDirectoryName(english)!;
        Assert.Equal(["他", "韓"], Names(_library.FindUntranscribed([folder])));
        Assert.Equal(["他", "韓"], Names(_library.NotYetTranscribed([english, korean, japanese, silent, fresh, other], _ => false)));
        Assert.False(LibraryService.IsOldMethod(_library.GetTranscript(fresh)!.Value.Info, wrongLanguage: true));
        Assert.Contains("--language ja", string.Join(" ", WhisperTranscriber.Arguments(true)), StringComparison.Ordinal);
        Assert.True(TranscriptViewModel.LooksWrongLanguage(_library.GetTranscript(korean)!.Value.Lines));
        Assert.False(TranscriptViewModel.LooksWrongLanguage(_library.GetTranscript(japanese)!.Value.Lines));
        Assert.False(TranscriptViewModel.LooksWrongLanguage(_library.GetTranscript(english)!.Value.Lines));
    }

    /// <summary>英語の動画は、右クリックの「英語で文字に起こす」で英語として起こす。そのあとは、まとめて起こしても英語のまま（飛ばす）。</summary>
    [Fact]
    public void English_IsChosenPerFile_AndKept()
    {
        var (us, jp) = (Video("英語.mp4"), Video("日本語.mp4"));
        _library.Transcribe([us, jp], () => false, adult: _ => true, english: p => p == us);
        Assert.Equal("fake en", _library.GetTranscript(us)!.Value.Info.Model); // 英語では R18 の書き方（日本語の手がかり）を使わない
        Assert.Equal("fake ja r18", _library.GetTranscript(jp)!.Value.Info.Model);
        Assert.Equal([us], _library.TranscribedInEnglish([us, jp]));

        Assert.Empty(_library.NotYetTranscribed([us, jp], _ => true)); // まとめて（日本語）: 英語のものは英語のまま飛ばす
        Assert.Equal([jp], _library.NotYetTranscribed([us, jp], _ => true, _ => true)); // まとめて英語で: 日本語で起こしたものだけ
        Assert.Contains("--language en", string.Join(" ", WhisperTranscriber.Arguments(true, english: true)), StringComparison.Ordinal);
    }

    [Fact]
    public void Lines_AreKept_AndFoundWithTheirTime()
    {
        var path = Video("旅.mp4");
        Assert.Equal(new IndexResult(1, 0, false), _library.Transcribe([path], () => false));
        var made = _library.GetTranscript(path)!.Value;
        Assert.Equal([1000, 872_000], made.Lines.Select(l => l.StartMs));
        Assert.Equal("fake ja", made.Info.Model);
        Assert.Equal(872_000, Assert.Single(Find("夕日"), h => h.Path == path).Place);
        _library.ReadDocuments(_library.FindUnreadDocuments([])); // 書類の索引を作り直しても、起こした文は残る
        Assert.Single(Find("夕日"), h => h.Path == path);

        // 1 本ごとの記録（行の数と最後の時刻。名前は入れない）
        var log = File.ReadAllText(_temp.Combine("data", "transcribe.log"));
        Assert.Contains("fake", log, StringComparison.Ordinal);
        Assert.Contains("行 2 最後 14:35", log, StringComparison.Ordinal);
        Assert.DoesNotContain("旅", log, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyNewAndChangedFiles_AreTakenFromTheFolder_AndBrokenOnesAreNotRetried()
    {
        var (good, broken) = (Video("旅.mp4"), Video("壊れた.mp4"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(good)!, "メモ.txt"), "");
        var folder = Path.GetDirectoryName(good)!;
        Assert.Equal(2, _library.FindUntranscribed([folder]).Count);
        Assert.Equal(1, _library.Transcribe([good, broken], () => false).Failed);
        Assert.Empty(_library.FindUntranscribed([folder]));
        // 前の起こし方で起こしたものは、まだのものに続けて起こし直す（読めなかったものはしない）
        var fresh = Video("新しい.mp4");
        Assert.Equal([fresh, good], _library.FindUntranscribed([folder], oldMethodBeforeUtc: DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal([fresh], _library.FindUntranscribed([folder]));
        File.Delete(fresh);
        File.WriteAllText(good, "中身を替えた");
        Assert.Equal([good], _library.FindUntranscribed([folder]));
        File.Delete(good);
        _library.FindUntranscribed([folder]);
        Assert.Null(_library.GetTranscript(good));
        Assert.Empty(Find("夕日"));
    }

    [Fact]
    public void WhenGenerationStarts_TheFileIsGivenUp_AndDoneAgainAfterwards()
    {
        var busy = false;
        var waited = 0;
        _fake.While = cancel =>
        {
            if (_fake.Heard.Count > 1)
                return;
            busy = true;
            Assert.True(cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)));
            cancel.ThrowIfCancellationRequested();
        };
        var path = Video("旅.mp4");
        var result = _library.Transcribe([path], () => busy, p =>
        {
            if (p.Part is null && ++waited == 1)
                busy = false;
        });
        Assert.Equal((1, 2, true), (result.Done, _fake.Heard.Count, waited >= 1));
        Assert.Equal(2, _library.GetTranscript(path)!.Value.Lines.Count);
    }

    [Fact]
    public void Remaining_IsEstimatedFromTheTimeSoFar()
    {
        Assert.Equal("", ShellViewModel.RemainingText(TimeSpan.FromMinutes(3), 0.3, 10)); // まだ分からない
        Assert.Equal("・残り約 1 時間 3 分", ShellViewModel.RemainingText(TimeSpan.FromMinutes(7), 1, 10));
        Assert.Equal("・残り約 18 分", ShellViewModel.RemainingText(TimeSpan.FromMinutes(2), 1, 10));
        Assert.Equal("・残り約 2 時間 6 分", ShellViewModel.RemainingText(TimeSpan.FromMinutes(14), 1, 10));
        Assert.Equal("・残り 1 分ほど", ShellViewModel.RemainingText(TimeSpan.FromMinutes(5), 9.9, 10));
        Assert.Equal("", ShellViewModel.RemainingText(TimeSpan.FromMinutes(5), 10, 10));
    }

    /// <summary>Go のフォルダーの検索: フォルダーの下で、起こした文に言葉が全部入った行（2026-12-21）。</summary>
    [Fact]
    public void SpokenLines_AreFoundUnderAFolder()
    {
        var path = Video("島.mp4");
        _library.Transcribe([path], () => false);
        var folder = Path.GetDirectoryName(path)!;
        Assert.Equal([(path, 1000, "今日は架空の島に来ています")], _library.FindSpoken(folder, ["架空の", "島"], 10));
        Assert.Equal([(path, 872_000, "海に沈む夕日がきれい")], _library.FindSpoken(Path.GetDirectoryName(folder)!, ["夕日"], 10));
        Assert.Empty(_library.FindSpoken(folder, ["架空の", "夕日"], 10)); // 同じ行に全部
        Assert.Empty(_library.FindSpoken(folder + "の外", ["島"], 10)); // 名前が同じで始まるだけのフォルダーは入れない
    }

    /// <summary>再生の字幕の一時ファイルは、起こし直すまで書き直さない。起こしていなければ作らない。</summary>
    [Fact]
    public void SubtitleFile_IsWrittenOnce_UntilTranscribedAgain()
    {
        var path = Video("字幕.mp4");
        Assert.Null(_library.TranscriptSubtitleFile(path));
        _library.Transcribe([path], () => false);
        var file = _library.TranscriptSubtitleFile(path)!;
        try
        {
            Assert.Contains("今日は架空の島に来ています", File.ReadAllText(file), StringComparison.Ordinal);
            File.WriteAllText(file, "前に書いたもの");
            Assert.Equal(file, _library.TranscriptSubtitleFile(path));
            Assert.Equal("前に書いたもの", File.ReadAllText(file));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1)); // 起こしたあとに書いたものでなければ、書き直す
            _library.TranscriptSubtitleFile(path);
            Assert.Contains("今日は架空の島に来ています", File.ReadAllText(file), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    /// <summary>前の起こし方で DB に残った長い繰り返しは、読むときに縮める（2026-12-21）。</summary>
    [Fact]
    public void StoredRepeats_AreShortenedWhenRead()
    {
        var path = Video("叫び.mp4");
        _fake.Said = [new(0, 30_000, new string('あ', 600)), new(30_000, 31_000, "ふつうの文")];
        _library.Transcribe([path], () => false);
        Assert.Equal(["ああああ…", "ふつうの文"], _library.GetTranscript(path)!.Value.Lines.Select(l => l.Text));
    }

    [Fact]
    public void MovedFolder_TakesItsTextsAlong()
    {
        var path = Video("旅.mp4");
        _library.Transcribe([path], () => false);
        var index = new IndexStore(_temp.Combine("data", IndexStore.FileName));
        var (from, to) = (Path.GetDirectoryName(path)!, _temp.Combine("E", "🍓移した先"));
        var taken = Path.Combine(to, "旅.mp4");
        index.SaveTranscript(new(CatalogStore.PathKey(taken), taken, 1, "", TextState.Done, "", DateTime.UtcNow, 0), [new(0, 1, "前にあった文")]);
        index.RelocateTexts([(from, to)]);
        Assert.Null(_library.GetTranscript(path));
        Assert.Equal(2, _library.GetTranscript(taken)!.Value.Lines.Count);
        Assert.Equal(taken, Assert.Single(Find("夕日")).Path);
        Assert.Empty(Find("前にあった"));
        Assert.Equal(taken, Assert.Single(_library.FindSpoken(to, ["夕日"], 10)).Path);
    }

    /// <summary>行の始まりは、前の行の終わりではなく、言葉を話し始める所。言葉の時刻は、声だけをつないだ音から元の音に直す。</summary>
    [Fact]
    public void WordTimes_ComeFromTheWords_OnTheOriginalSound()
    {
        SpokenPiece[] voices = [.. new[]
        {
            "whisper_vad: vad_segment_info: orig_start: 10.00, orig_end: 20.00, vad_start: 0.00, vad_end: 10.00",
            "whisper_vad: detected 2 speech segments",
            "whisper_vad: vad_segment_info: orig_start: 60.00, orig_end: 70.00, vad_start: 10.20, vad_end: 20.20",
        }.Select(SpokenPiece.Parse).OfType<SpokenPiece>()];
        Assert.Equal(2, voices.Length);
        static string Token(string text, int time) => $$"""{"text":"{{text}}","offsets":{"from":0,"to":0},"t_dtw":{{time}}}""";
        var json = $$"""
            {"transcription":[
            {"offsets":{"from":10000,"to":14000},"text":" 今日は架空の島に","tokens":[{{Token("[_BEG_]", 1)}},{{Token(" 今日", 120)}},{{Token("は", 160)}},{{Token("架空", 200)}},{{Token("の島に", 280)}}]},
            {"offsets":{"from":14000,"to":63000},"text":"夕日を見に行く。","tokens":[{{Token("夕日", 1120)}},{{Token("\uFFFD", 1130)}},{{Token("見に", 1200)}},{{Token("行く", 1260)}},{{Token("。", 1300)}}]},
            {"offsets":{"from":63000,"to":66000},"text":"遠い時刻","tokens":[{{Token("遠い", 1)}}]},
            {"offsets":{"from":66000,"to":68000},"text":"言葉の時刻がない行"}]}
            """;
        var lines = WhisperTranscriber.Parse(Encoding.UTF8.GetBytes(json), voices);
        Assert.Equal([(11_000, 14_000), (60_800, 63_000), (63_000, 66_000), (66_000, 68_000)], lines.Select(l => (l.StartMs, l.EndMs)));
        Assert.Equal("8|0:0 2:400 3:800 5:1600", lines[0].Words);
        Assert.Equal("7|0:0 3:800 5:1400", lines[1].Words);
        Assert.Null(lines[2].Words); // 行の時刻から離れすぎた言葉の時刻は使わない
        Assert.Null(lines[3].Words);

        // 残して、読み直しても同じ。前の版が作った表にも列を足す
        var file = _temp.Combine("words", IndexStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var old = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file}"))
        {
            old.Open();
            using var make = old.CreateCommand();
            make.CommandText = "CREATE TABLE transcripts (path_key TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, text TEXT NOT NULL); INSERT INTO transcripts VALUES ('前', 1, 2, '前の文');";
            make.ExecuteNonQuery();
        }
        var index = new IndexStore(file);
        index.SaveTranscript(new("新", @"E:\架空\曲.mp3", 1, "", TextState.Done, "", DateTime.UtcNow, 0), lines);
        Assert.Equal(lines, new IndexStore(file).GetTranscript("新")!.Value.Lines);
        Assert.Contains("--dtw large.v3 --no-flash-attn", string.Join(" ", WhisperTranscriber.Arguments(true)), StringComparison.Ordinal);
        Assert.Contains("--dtw large.v3.turbo", string.Join(" ", WhisperTranscriber.Arguments(false)), StringComparison.Ordinal);
        Assert.DoesNotContain("--dtw", WhisperTranscriber.Arguments(true, words: false));
    }

    [Fact]
    public void WhisperOutput_AndSubtitles()
    {
        var json = """{"result":{"language":"ja"},"transcription":[{"timestamps":{"from":"00:00:00,000","to":"00:00:01,720"},"offsets":{"from":0,"to":1720},"text":" 今日は架空の島に"},{"offsets":{"from":1720,"to":1800},"text":"  "},{"offsets":{"from":3723004,"to":3724000},"text":"夕日X"}]}""";
        var bytes = Encoding.UTF8.GetBytes(json);
        bytes[Array.IndexOf(bytes, (byte)'X')] = 0xE3; // 文字の途中で切れた
        var lines = WhisperTranscriber.Parse(bytes);
        Assert.Equal([new(0, 1720, "今日は架空の島に"), new(3_723_004, 3_724_000, "夕日")], lines);
        Assert.Equal("1\r\n00:00:00,000 --> 00:00:01,720\r\n今日は架空の島に\r\n\r\n2\r\n01:02:03,004 --> 01:02:04,000\r\n夕日\r\n\r\n", LibraryService.ToSubtitles(lines));
        Assert.Throws<IOException>(() => WhisperTranscriber.Parse("{"u8.ToArray()));
        Assert.All(WhisperTranscriber.Arguments(true), a => Assert.True(Ascii.IsValid(a)));
        Assert.Contains("--max-context 0", string.Join(" ", WhisperTranscriber.Arguments(true)), StringComparison.Ordinal); // 前の文を手がかりにしない（繰り返し・途中で止まるのを防ぐ）
        Assert.Contains("--vad-min-silence-duration-ms 2000 --vad-speech-pad-ms 400", string.Join(" ", WhisperTranscriber.Arguments(false)), StringComparison.Ordinal); // 話し声を細かくちぎらない
        Assert.DoesNotContain(WhisperTranscriber.Arguments(true, voiceOnly: false), a => a.Contains("vad", StringComparison.Ordinal)); // 声が少なすぎたときの聞き直し
        Assert.Contains("--max-context", WhisperTranscriber.Arguments(true, voiceOnly: false));
        // whisper.cpp の行から残した割合を読む（25 分のうち 28.7 秒 → 2%）
        Assert.Equal(464160 / 24286891.0, WhisperTranscriber.KeptShare("whisper_full_with_state: Reduced audio from 24286891 to 464160 samples (98.1% reduction)")!.Value, 6);
        Assert.Null(WhisperTranscriber.KeptShare("whisper_vad: detected 4 speech segments"));
        Assert.True(WhisperTranscriber.KeptShare("Reduced audio from 24286891 to 464160 samples") < WhisperTranscriber.TooLittleVoice);
    }

    [Fact]
    public async Task Tab_FollowsThePlayback_FindsWords_AndWritesSubtitles()
    {
        var path = Video("旅.mp4");
        _library.Transcribe([path], () => false);
        var target = _temp.Combine("旅.srt");
        var dialogs = new FakeSaveDialogs(target);
        var (started, told) = (new List<string>(), "");
        var tab = new TranscriptViewModel(_library, dialogs, started.Add, t => told = t);
        tab.Show(path, working: false);
        await tab.Loading;
        Assert.DoesNotContain("前の起こし方", tab.Note, StringComparison.Ordinal); // 今の起こし方で起こしたもの
        tab.Follow(900);
        Assert.Equal("14:32", tab.Rows.Single(r => r.IsCurrent).Time);
        tab.Follow(0.5);
        Assert.DoesNotContain(tab.Rows, r => r.IsCurrent);
        tab.Search = "夕日";
        Assert.Single(tab.Rows);
        double? at = null;
        tab.SeekRequested += s => at = s;
        tab.SeekCommand.Execute(tab.Rows[0]);
        Assert.Equal(872, at);
        await tab.ExportCommand.ExecuteAsync(null);
        Assert.Equal(Path.ChangeExtension(path, ".srt"), dialogs.Offered);
        Assert.Contains("今日は架空の島", File.ReadAllText(target)); // 探していても、全部を書く
        Assert.Contains("旅.srt", told);
        Assert.Equal("起こし直す", tab.StartText);
        tab.StartCommand.Execute(null);
        Assert.Equal([path], started);
    }

    private sealed class FakeSaveDialogs(string target) : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;

        public string? Offered { get; private set; }

        public string? PickSaveFile(string title, string path, string filter)
        {
            Offered = path;
            return target;
        }
    }

    [Fact]
    public async Task RightClick_PutsEveryTrackOfTheWorkInOneJob()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.SetFeature(Feature.Transcripts, true);
        shell.IsWhisperInstalled = true;
        var voice = shell.Works.First(w => w.Work.Kind == MediaKind.Audio && w.Work.Unit == WorkUnit.Folder);
        await shell.TranscribeWorksCommand.ExecuteAsync(voice);
        var tracks = _library.OpenPlaylist(voice.Work, _library.GetRoots()).Items!;
        Assert.NotEmpty(_fake.Heard);
        Assert.Equal(tracks.Count, _fake.Heard.Count);
        Assert.False(shell.IsTranscribing);
        Assert.All(tracks, t => Assert.NotNull(_library.GetTranscript(t.Path)));
        Assert.Contains("文字に起こしました", shell.StatusText);
    }

    /// <summary>スマホの音声の画面の「字幕」：曲を 1 つ聞き取り、進みを答え、終わったら字幕を渡す（2026-12-24）。</summary>
    [Fact]
    public async Task Phone_AsksForOneTrack_AndFollowsTheProgress()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var voice = shell.Works.First(w => w.Work.Kind == MediaKind.Audio && w.Work.Unit == WorkUnit.Folder);
        var path = _library.OpenPlaylist(voice.Work, _library.GetRoots()).Items![0].Path;
        async Task<MediaShelf.Remote.Desk.DeskReply> Hear(bool start) =>
            (await shell.AnswerPhoneAsync(new("hear", new() { ["path"] = path, ["start"] = start }, false)))!;

        shell.SetFeature(Feature.Transcripts, false);
        Assert.Contains("設定", (string)(await Hear(true)).Json["message"]!);
        shell.SetFeature(Feature.Transcripts, true);
        shell.IsWhisperInstalled = true;
        Assert.False((bool)(await Hear(false)).Json["hearing"]!); // 様子を聞くだけでは、始めない
        Assert.Empty(_fake.Heard);

        using var hold = new ManualResetEventSlim();
        _fake.While = _ => hold.Wait(TimeSpan.FromSeconds(20));
        var first = await Hear(true);
        Assert.Equal(200, first.Status);
        Assert.True((bool)first.Json["hearing"]!);
        Assert.True(shell.IsPhoneBusy); // 窓を出さない本体を、途中で終わらせない
        Assert.True((bool)(await Hear(true)).Json["hearing"]!); // 2 度押しても、1 回だけ
        hold.Set();
        for (var i = 0; i < 2000 && (shell.IsTranscribing || shell.IsPhoneBusy); i++) // ふだんはすぐ終わる（PC が混んでいるときだけ長く待つ）
            await Task.Delay(25);
        Assert.False((bool)(await Hear(false)).Json["hearing"]!);
        Assert.False(shell.IsPhoneBusy);
        Assert.Single(_fake.Heard);
        using var shelf = new MediaShelf.App.Remote.LibraryShelf(_library, new CatalogDatabase(_temp.Combine("data", "library.db")), AppComposition.CreateThumbnails(_temp.Combine("data")), _temp.Combine("cache"));
        Assert.NotEmpty(shelf.Transcript(path));
        Assert.Equal(MediaShelf.Remote.Shelf.ShelfWords.Rough, shelf.WordsOf(path)); // 偽物は言葉の時刻を返さない
    }

    /// <summary>R18 の作品だけ、言葉と書き方の手がかりを渡して、聞き違いを直し ♡ を付ける（2026-12-21）。</summary>
    [Fact]
    public async Task AdultWorks_GetTheAdultWording_OthersDoNot()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.SetFeature(Feature.Transcripts, true);
        shell.IsWhisperInstalled = true;
        var voice = shell.Works.First(w => w.Work.Kind == MediaKind.Audio && w.Work.Unit == WorkUnit.Folder);
        var video = shell.Works.First(w => w.Work.Kind == MediaKind.Video && w.Work.Unit == WorkUnit.File && w.Work.EffectiveAgeRating != AgeRating.R18);
        _library.SetWorkAgeRating(voice.Work, AgeRating.R18);
        shell.Reload();
        voice = shell.Works.First(w => w.Work.Id == voice.Work.Id);
        Assert.Equal(AgeRating.R18, voice.Work.EffectiveAgeRating);

        await shell.TranscribeWorksCommand.ExecuteAsync(voice); // フォルダーの作品の中の曲は、どれも R18
        Assert.NotEmpty(_fake.AdultHeard);
        Assert.All(_fake.AdultHeard, Assert.True);
        _fake.AdultHeard.Clear();
        await shell.TranscribeWorksCommand.ExecuteAsync(shell.Works.First(w => w.Work.Id == video.Work.Id));
        Assert.Equal([false], _fake.AdultHeard);
    }

    /// <summary>メディア別のカードの右クリックで、そのメディアの動画・音声をまとめて起こせる（2026-12-21 ユーザー「一括で全部が対象に出来るといい」）。</summary>
    [Fact]
    public async Task AMediaCard_TranscribesEverythingInIt()
    {
        var media = _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Video);
        _library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, [new MediaFolder(_library.GetRoots().Single().Root.Id, "")], null);
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.Reload();
        shell.SetFeature(Feature.Transcripts, true);
        shell.IsWhisperInstalled = true;
        shell.MediaHubShowsCards = true;
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        var video = shell.Items.OfType<GroupCard>().First(c => c.MediaId == BuiltinMedia.Video);
        shell.PrepareCardMenu(video);
        Assert.False(shell.CardCanDelete); // メディアの作品を全部ごみ箱へ、は出さない（広すぎる）
        Assert.True(shell.CanTranscribeMenu);
        Assert.Matches(@"^文字に起こす（\d+ 件）$", shell.TranscribeMenuText);
        await shell.TranscribeWorksCommand.ExecuteAsync(video);
        Assert.NotEmpty(_fake.Heard);
    }

    [Fact]
    public void AdultWording_FixesMishearings_AndAddsHearts()
    {
        Assert.Equal("アクメきちゃう♡", AdultSpeech.Touch("悪夢きちゃう"));
        Assert.Equal("イクイク♡", AdultSpeech.Touch("行く行く"));
        Assert.Equal("あっ♡あっ♡あっ♡", AdultSpeech.Touch("あっ、あっ、あっ"));
        Assert.Equal("んっ…♡はぁ…♡", AdultSpeech.Touch("んっ… はぁ…"));
        Assert.Equal("あ゛っ♡", AdultSpeech.Touch("あ゛っ"));
        Assert.Equal("気持ちいい♡", AdultSpeech.Touch("気持ちいい。"));
        Assert.Equal("お゛ぉっ♡", AdultSpeech.Touch("お゛ぉっ♡")); // Whisper が付けた ♡ はそのまま
        Assert.Equal("今日はいい天気ですね。", AdultSpeech.Touch("今日はいい天気ですね。")); // ふつうの文は変えない
        Assert.Equal([new SpokenLine(1, 2, "イっちゃう♡")], AdultSpeech.Touch([new SpokenLine(1, 2, "行っちゃう")]));
        // 2026-12-21 に実際の 1 本で見つけた聞き違い・長い叫び
        Assert.Equal("イク!イク!イクぅぅぅぅ…♡", AdultSpeech.Touch("行く!行く!行く" + new string('ぅ', 30)));
        Assert.Equal("いくら何でも早くない?", AdultSpeech.Touch("いくら何でも早くない?")); // いくら は直さない
        Assert.Equal("このチンポ好き♡", AdultSpeech.Touch("このちっぽ好き"));
        Assert.Equal("アクメ登ってきた♡", AdultSpeech.Touch("あくま登ってきた"));
        Assert.Equal("孕まされちゃう♡", AdultSpeech.Touch("腹ばされちゃう"));
        Assert.Equal("許して、イク、イク、イク、イク…♡", AdultSpeech.Touch("許して、" + string.Concat(Enumerable.Repeat("イエス、", 50)) + "イエ"));
        Assert.Equal("イクイクイクイク♡", AdultSpeech.Touch("聞く聞く聞く聞く"));
        Assert.Equal("あ゛あ゛あ゛ぁぁぁっ♡", AdultSpeech.Touch(new string('あ', 600)));
        Assert.Equal("お゛っ♡お゛っ♡お゛っ♡お゛っ♡…♡".Replace("…♡", "…"), AdultSpeech.Touch(string.Concat(Enumerable.Repeat("おー", 100))));
        Assert.Equal("気持ちいい、変になっちゃう♡", AdultSpeech.Touch("気持ちいい、変になっちゃう、"));

        // 長い繰り返しは、どの作品でも縮める（前の起こし方で DB に残ったものも、読むときに）
        Assert.Equal("むりむりむりむり…", SpokenRepeats.Shorten(string.Concat(Enumerable.Repeat("むり", 120))));
        Assert.Equal("んんんん…", SpokenRepeats.Shorten(new string('ん', 300)));
        Assert.Equal("あははは、ちょっと待って", SpokenRepeats.Shorten("あははは、ちょっと待って"));

        // 引数: 手がかりは --max-context より長く（その枠が手がかりで埋まり、前の文は混ぜない）。日本語なので引数のファイルで渡す
        var arguments = WhisperTranscriber.Arguments(true, adult: true);
        Assert.Equal(AdultSpeech.Prompt, arguments[arguments.ToList().IndexOf("--prompt") + 1]);
        Assert.Equal(AdultSpeech.PromptTokens.ToString(System.Globalization.CultureInfo.InvariantCulture), arguments[arguments.ToList().IndexOf("--max-context") + 1]);
        Assert.Contains("--carry-initial-prompt", arguments);
        Assert.True(AdultSpeech.Prompt.Length > AdultSpeech.PromptTokens * 2); // 日本語は 1 字 1 トークン以上
        Assert.DoesNotContain("--prompt", WhisperTranscriber.Arguments(true));
        var file = AdultSpeech.ResponseFile(["--model", "a b", "--prompt", "んっ…♡"]);
        Assert.Equal("--model\na b\n--prompt\nんっ…♡\n", file);
        Assert.DoesNotContain('\r', file);
    }

    /// <summary>起こした作品のカードに「文字」の札が出て、絞り込みで起こしたもの・まだのものに分けられる（2026-12-21）。</summary>
    [Fact]
    public async Task Card_ShowsWhatIsTranscribed_AndTheFilterSplitsThem()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.SetFeature(Feature.Transcripts, true);
        shell.IsWhisperInstalled = true;
        var voice = shell.Works.First(w => w.Work.Kind == MediaKind.Audio && w.Work.Unit == WorkUnit.Folder);
        Assert.Equal(SpeechMark.None, voice.Speech);

        await shell.TranscribeWorksCommand.ExecuteAsync(voice);
        Assert.Equal(SpeechMark.Done, voice.Speech);
        Assert.True(voice.HasSpeechMark);
        Assert.Equal("文字", voice.SpeechLabel);
        var others = shell.Works.Where(w => w.Work.Kind is MediaKind.Video or MediaKind.Audio && w != voice).ToList();
        Assert.NotEmpty(others);
        Assert.All(others, w => Assert.Equal(SpeechMark.None, w.Speech));
        Assert.All(shell.Works.Where(w => w.Work.Kind is not (MediaKind.Video or MediaKind.Audio)), w => Assert.False(w.HasSpeechMark));

        shell.IsSpeechFilterDone = true;
        Assert.Equal([voice.Work.Id], shell.Works.Select(w => w.Work.Id));
        Assert.Equal("文字起こし: 起こしたもの", shell.SpeechFilterLabel);
        Assert.True(shell.HasActiveFilter);

        shell.IsSpeechFilterNotDone = true;
        Assert.Equal(others.Select(w => w.Work.Id).Order(), shell.Works.Select(w => w.Work.Id).Order());

        shell.ClearFiltersCommand.Execute(null);
        Assert.Equal(SpeechFilter.All, shell.SpeechFilter);

        shell.SetFeature(Feature.Transcripts, false); // 機能を切ったら札も出さない
        Assert.False(shell.CanFilterSpeech);
        Assert.All(shell.Works, w => Assert.False(w.HasSpeechMark));
    }
}
