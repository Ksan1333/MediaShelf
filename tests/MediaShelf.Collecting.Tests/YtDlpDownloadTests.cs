namespace MediaShelf.Collecting.Tests;

public class YtDlpDownloadTests
{
    [Fact]
    public void 用意したテンプレートはすべて使える()
    {
        foreach (var (t, _) in YtDlpDownload.Templates) Assert.True(YtDlpDownload.IsValidTemplate(t, out var e), t + " " + e);
    }

    [Theory]
    [InlineData("")]
    [InlineData("title.mp4")]
    [InlineData("%(title)s")]
    [InlineData("../%(title)s.%(ext)s")]
    [InlineData("sub/%(title)s.%(ext)s")]
    [InlineData("%(title)s?.%(ext)s")]
    public void 使えないテンプレートは拒否する(string t) => Assert.False(YtDlpDownload.IsValidTemplate(t, out _));

    [Fact]
    public void 再生リスト名のフォルダに_指定のテンプレートで保存する引数()
    {
        var folder = YtDlpDownload.PlaylistFolder(P.Of("save"), "作業用: BGM?");
        Assert.Equal(P.Of("save", "作業用_ BGM_"), folder);
        var args = YtDlpDownload.BuildArguments("aaaaaaaaaaa", folder, "%(title)s.%(ext)s", @"C:\t\ffmpeg.exe", @"C:\d\a.txt");
        Assert.Equal(folder, args[args.IndexOf("-P") + 1]);
        Assert.Equal("%(title)s.%(ext)s", args[args.IndexOf("-o") + 1]);
        Assert.Equal(@"C:\t\ffmpeg.exe", args[args.IndexOf("--ffmpeg-location") + 1]);
        Assert.Equal("https://www.youtube.com/watch?v=aaaaaaaaaaa", args[^1]);
        Assert.DoesNotContain("--ffmpeg-location", YtDlpDownload.BuildArguments("aaaaaaaaaaa", folder, "%(id)s.%(ext)s", null, "a.txt"));
    }

    [Fact]
    public void NodeJsを暗号の解読に使い_通信の間をあける()
    {
        var args = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt");
        Assert.Equal("node", args[args.IndexOf("--js-runtimes") + 1]);
        Assert.Equal("1", args[args.IndexOf("--sleep-requests") + 1]);
    }

    [Fact]
    public void ffmpegがあればサムネイルをjpgにして埋め込む()
    {
        var args = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", @"C:\t\ffmpeg.exe", "a.txt");
        Assert.Contains("--embed-thumbnail", args);
        Assert.Equal("jpg", args[args.IndexOf("--convert-thumbnails") + 1]);
        Assert.DoesNotContain("--embed-thumbnail", YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt"));
    }

    [Fact]
    public void 結合時のfaststartを外す()
    {
        var args = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", @"C:\t\ffmpeg.exe", "a.txt");
        Assert.Equal("Merger+ffmpeg_o:-movflags -faststart", args[args.IndexOf("--postprocessor-args") + 1]);
    }

    [Theory]
    [InlineData("[Merger] Merging formats into \"C:\\a.mp4\"", "映像と音声を結合しています…")]
    [InlineData("[EmbedThumbnail] mutagen: Adding thumbnail to \"C:\\a.mp4\"", "サムネイルを埋め込んでいます…")]
    [InlineData("[FixupM3u8] Fixing MPEG-TS in MP4 container of \"a.mp4\"", "ファイルを修正しています…")]
    [InlineData("[ThumbnailsConvertor] Converting thumbnail \"a.webp\" to jpg", null)]
    [InlineData("[download] Destination: a.mp4", null)]
    [InlineData("MDPROG  45.3%|1MiB|1MiB/s|00:01", null)]
    public void 後処理の行を説明に変える(string line, string? expected) =>
        Assert.Equal(expected, YtDlpDownload.ParsePostProcess(line));

    [Fact]
    public void 日本語版も保存するときは吹き替えと元の音声の両方を選び_ファイル名に言語を付ける()
    {
        var both = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(title)s [%(id)s].%(ext)s", null, "a.txt", alsoJapanese: true);
        Assert.Equal("bv*+ba[language^=ja][format_note!*=original],bv*+ba/b", both[both.IndexOf("-f") + 1]);
        Assert.Equal("%(title)s [%(id)s]%(md_lang&_{}|)s.%(ext)s", both[both.IndexOf("-o") + 1]);
        Assert.Contains("video:%(language|)s:(?P<md_lang>.+)", both);

        var plain = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(title)s [%(id)s].%(ext)s", null, "a.txt");
        Assert.Equal("bv*+ba/b", plain[plain.IndexOf("-f") + 1]);
        Assert.Equal("%(title)s [%(id)s].%(ext)s", plain[plain.IndexOf("-o") + 1]);
        Assert.DoesNotContain("--parse-metadata", plain);
    }

    [Fact]
    public void 音声だけのときは一番よい音声を選び_変換せずに取り出す()
    {
        var args = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", @"C:\t\ffmpeg.exe", "a.txt", audioOnly: true);
        Assert.Equal("ba/b", args[args.IndexOf("-f") + 1]);
        Assert.Contains("-x", args);
        Assert.Equal("best", args[args.IndexOf("--audio-format") + 1]);
        Assert.DoesNotContain("--merge-output-format", args);
        Assert.DoesNotContain("--audio-quality", args);
        Assert.Contains("--embed-thumbnail", args);

        var both = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", @"C:\t\ffmpeg.exe", "a.txt", alsoJapanese: true, audioOnly: true);
        Assert.Equal("ba[language^=ja][format_note!*=original],ba/b", both[both.IndexOf("-f") + 1]);

        // ffmpeg がなければ取り出しはできないので、YouTube の音声ファイルのまま保存する
        Assert.DoesNotContain("-x", YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt", audioOnly: true));
    }

    [Fact]
    public void 再ダウンロードのときは保存履歴を渡さない()
    {
        Assert.Equal("a.txt", YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt") is var a
            ? a[a.IndexOf("--download-archive") + 1] : null);
        Assert.DoesNotContain("--download-archive", YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, null));
    }

    [Fact]
    public void cookieはファイルを優先し_知らないブラウザ名は渡さない()
    {
        var file = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt", @"C:\d\c.txt", "firefox");
        Assert.Equal(@"C:\d\c.txt", file[file.IndexOf("--cookies") + 1]);
        Assert.DoesNotContain("--cookies-from-browser", file);
        var browser = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt", null, "firefox");
        Assert.Equal("firefox", browser[browser.IndexOf("--cookies-from-browser") + 1]);
        var bad = YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, "a.txt", null, "--exec=calc");
        Assert.DoesNotContain("--cookies-from-browser", bad);
        Assert.DoesNotContain("--cookies", bad);
    }

    [Fact]
    public void 進捗行を読む()
    {
        var p = YtDlpDownload.ParseProgress("MDPROG  45.3%|120.50MiB|3.20MiB/s|00:30")!.Value;
        Assert.Equal(45.3, p.Percent, 1);
        Assert.Equal("120.50MiB　3.20MiB/s　残り 00:30", p.Detail);
        Assert.Null(YtDlpDownload.ParseProgress("[download] Destination: x"));
        Assert.Equal("", YtDlpDownload.ParseProgress("MDPROG 100.0%|NA|NA|NA")!.Value.Detail);
    }

    [Fact]
    public void 保存待ちはサブフォルダも残る()
    {
        using var db = new TestDb();
        db.Store.AddQueued(Sources.YouTube, "aaaaaaaaaaa", "https://www.youtube.com/watch?v=aaaaaaaaaaa", "A", "作業用");
        Assert.Equal("作業用", db.Store.GetQueued()[0].Folder);
    }

    [Fact]
    public void YouTube_のログインは_youtube_com_の_SAPISID_で判定する()
    {
        NetscapeCookie C(string domain, string name, string value = "x") => new(domain, "/", true, false, 0, name, value);
        Assert.True(YtDlpDownload.IsLoggedIn([C(".youtube.com", "PREF"), C(".youtube.com", "SAPISID")]));
        Assert.True(YtDlpDownload.IsLoggedIn([C(".youtube.com", "__Secure-3PAPISID")]));
        Assert.False(YtDlpDownload.IsLoggedIn([C(".youtube.com", "PREF"), C(".youtube.com", "VISITOR_INFO1_LIVE")]));
        Assert.False(YtDlpDownload.IsLoggedIn([C(".google.com", "SAPISID")]));
        Assert.False(YtDlpDownload.IsLoggedIn([C(".youtube.com", "SAPISID", "")]));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("app", true)]
    [InlineData("file", true)]
    [InlineData("firefox", true)]
    [InlineData("netscape", false)]
    public void cookie_を使う設定か(string? mode, bool expected) => Assert.Equal(expected, YtDlpDownload.UsesCookies(mode));
}

