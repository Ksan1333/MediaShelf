namespace MediaShelf.Playback;

public enum TrackKind
{
    Video,
    Audio,
    Subtitle,
}

/// <summary>映像・音声・字幕のトラック。Id は種類ごとの番号（mpv の aid / sid）。</summary>
public sealed record MediaTrack(long Id, TrackKind Kind, string? Title, string? Language, string? Codec, bool IsExternal, bool IsSelected)
{
    /// <summary>メニューに出す名前（例「#2 日本語 ja.ass（外部）」）。</summary>
    public string Label
    {
        get
        {
            var parts = new List<string> { $"#{Id}" };
            if (!string.IsNullOrWhiteSpace(Title))
                parts.Add(Title);
            if (!string.IsNullOrWhiteSpace(Language) && !string.Equals(Language, Title, StringComparison.OrdinalIgnoreCase))
                parts.Add($"[{Language}]");
            if (!string.IsNullOrWhiteSpace(Codec))
                parts.Add(Codec);
            return string.Join(" ", parts) + (IsExternal ? "（外部）" : "");
        }
    }
}

public sealed record MediaChapter(int Index, string? Title, double Time);

/// <summary>メモリに読み込めている所（秒）。</summary>
public sealed record LoadedRange(double Start, double End);

/// <summary>
/// 開き始めてから最初のコマ（音声は最初の音）が出るまでにかかった時間（秒）。File はファイルを開き終えるまで。
/// Slow は、その間でいちばん長く待った所（再生部品の記録で間のあいた所。ファイルの名前は含めない）。長く待っていなければ null。
/// </summary>
public sealed record OpeningTimes(double File, double Total, string? Slow);

public enum PlaybackEndReason
{
    /// <summary>最後まで再生した（最後のコマで止まっている）。</summary>
    Finished,
    /// <summary>開けなかった・途中で読めなくなった。</summary>
    Failed,
}

public sealed record PlaybackEnd(PlaybackEndReason Reason, string? Error = null);

/// <summary>映像の上でのマウス操作（v0.28.0。映像のウィンドウは mpv が持つので、mpv から知らせてもらう）。</summary>
public enum PlayerInput
{
    DoubleClick,
    MouseMove,

    /// <summary>右クリック（v0.72.0。作品の操作のメニューを出す）。</summary>
    RightClick,

    /// <summary>マウスの戻るボタン（プレイヤーを閉じる）。</summary>
    Back,

    /// <summary>ホイールを上へ（2026-11-08。戻す）。</summary>
    WheelUp,

    /// <summary>ホイールを下へ（2026-11-08。進める）。</summary>
    WheelDown,
}

/// <summary>再生部品を使えない・開けないときの理由（利用者に見せる文）。</summary>
public sealed class PlaybackException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// 再生の設定。VideoWindow は映像を描くウィンドウ（HWND）。0 なら映像は出さない（ウィンドウを勝手に開かない）。
/// AudioOutput が false なら音を出さない（テスト用）。ReadAheadMb はメモリに先読みしておく量
/// （ディスクが詰まっても、ためた分を流して止まらない）。0 なら mpv の既定の約 1 秒分だけ。
/// Screen を渡すと、ウィンドウの代わりにそこへ描く（字幕は出さない）。
/// Reuse なら、閉じたあとも映像を出す用意（ウィンドウと GPU）をしばらく残し、同じウィンドウで次に開く動画で使い回す。
/// </summary>
public sealed record PlayerOptions(nint VideoWindow = 0, bool VideoEnabled = true, bool AudioOutput = true, double Volume = 100, double Speed = 1,
    int ReadAheadMb = PlayerOptions.ShortReadAhead, VideoScreen? Screen = null, bool Reuse = false)
{
    /// <summary>ちらっと見るとき（小さいビューア・見比べ）の先読み。</summary>
    public const int ShortReadAhead = 64;

    /// <summary>じっくり見る・聴くときの先読み: メモリの 1/32（256 MB〜1 GB）。</summary>
    public static int LongReadAhead { get; } = (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 32 / (1024 * 1024), 256, 1024);
}

/// <summary>
/// 1 つのファイルを再生するプレイヤー（§5.4 / §5.6）。イベントは再生のスレッドから届くので、UI へは呼び出し側で移す。
/// 状態のプロパティは最後に届いた値で、どのスレッドから読んでもよい。
/// </summary>
public interface IMediaPlayer : IDisposable
{
    double Position { get; }
    double? Duration { get; }
    bool IsPaused { get; }
    double Volume { get; }
    bool IsMuted { get; }
    double Speed { get; }
    int? Chapter { get; }
    IReadOnlyList<MediaTrack> Tracks { get; }
    IReadOnlyList<MediaChapter> Chapters { get; }

    /// <summary>メモリに読み込めている所（始まりの順）。ここへの移動は、ディスクを待たない。</summary>
    IReadOnlyList<LoadedRange> Loaded => [];

    /// <summary>再生の途中で、読み込みを待って止まっている。</summary>
    bool IsBuffering => false;

    /// <summary>位置・一時停止・音量などが変わった。</summary>
    event Action? StateChanged;

    /// <summary>ファイルを開き終えた（長さ・トラックが分かる）。</summary>
    event Action? FileLoaded;

    /// <summary>最初のコマが出た（かかった時間）。</summary>
    event Action<OpeningTimes>? Opened
    {
        add { }
        remove { }
    }

    /// <summary>最後まで再生した、または開けなかった。</summary>
    event Action<PlaybackEnd>? Ended;

    /// <summary>映像の上でダブルクリックした・マウスを動かした（マウスの移動は間引いて届く）。</summary>
    event Action<PlayerInput>? Input;

    /// <summary>ファイルを開く（今のファイルは止める）。start 秒から、paused なら止めた状態で。</summary>
    void Load(string path, double start = 0, bool paused = false);

    /// <summary>続きから開く。start の近くの、すぐ出せるコマ（start より少し前のキーフレーム）から始めるので、正確な位置から始めるより早く映る。</summary>
    void LoadNear(string path, double start) => Load(path, start);

    /// <summary>次の Load で開くファイルに足す字幕のファイル（文字に起こした文。ほかの字幕と同じく、再生のしくみの決め方で選ばれる）。null なら足さない。</summary>
    void AddSubtitleOnLoad(string? path) { }

    void SetPaused(bool paused);

    /// <summary>先頭からの秒の位置へ正確に移る（キーフレームに丸めない）。</summary>
    void Seek(double seconds);

    /// <summary>近くのキーフレームへすぐ移る（シークバーをドラッグしている間。読む量が少ない）。</summary>
    void SeekNear(double seconds) => Seek(seconds);

    /// <summary>1 コマだけ進む・戻る（一時停止になる）。</summary>
    void Step(bool back) { }

    /// <summary>この間（秒）を繰り返す。null なら、繰り返さない。</summary>
    void SetLoop((double Start, double End)? part) { }

    /// <summary>今の位置から seconds 秒先まで、または決めた量・終わりまで読んであるか。</summary>
    bool HasReadAhead(double seconds) => true;

    /// <summary>音量（0〜<see cref="Sound.MaxVolume"/>。100 より上は、元の音より大きくする）。</summary>
    void SetVolume(double volume);

    /// <summary>片側からしか出ない音を、両方から出す。</summary>
    void SetBothSides(bool on) { }

    void SetMuted(bool muted);

    void SetSpeed(double speed);

    /// <summary>トラックを選ぶ。id が null なら、その種類を出さない（字幕なしなど）。</summary>
    void SelectTrack(TrackKind kind, long? id);

    void SetChapter(int index);

    /// <summary>今のコマを画像ファイルに書き出す（§7.3 の確認用）。書けたら true。</summary>
    bool SaveFrame(string path);
}

public interface IMediaPlayerFactory
{
    /// <summary>プレイヤーを作る。再生部品が使えないときは PlaybackException。</summary>
    IMediaPlayer Create(PlayerOptions options);

    /// <summary>まもなく開く動画のために、映像を出す用意（Reuse）を先にしておく。もう残してあれば何もしない。どのスレッドで呼んでもよい。</summary>
    void Prepare(PlayerOptions options) { }

    /// <summary>残してある用意（Reuse）をすぐ手放す（ウィンドウを壊すとき・アプリを終えるとき）。window が 0 なら全部。</summary>
    void Forget(nint window = 0) { }

    /// <summary>ずっと片側からしか音の出ていない曲なら、その側（<see cref="Sound.FindOnlySide"/>）。画面のスレッドでは呼ばない。</summary>
    SoundSide? FindOnlySide(string path, CancellationToken cancel) => null;
}
