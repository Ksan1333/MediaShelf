using MediaShelf.Collecting;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>Unavailable は「何度やっても取れない」と分かった失敗。完了扱いにして、一覧では別に表示する。</summary>
public enum DownloadState { Waiting, Preparing, Downloading, Completed, Failed, Canceled, Unavailable }

/// <summary>ダウンロード 1 件の表示用の状態。</summary>
public sealed class DownloadJob(string source, string id, string url, string? title) : INotifyPropertyChanged
{
    DownloadState state;
    double progress = -1;
    string? detail, path, error, title = title;
    long received, total;
    DateTimeOffset? completedAt;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Source { get; } = source;
    public string Id { get; } = id;
    public string Url { get; } = url;
    public DateTimeOffset AddedAt { get; } = DateTimeOffset.Now;
    internal CancellationTokenSource Cancellation { get; private set; } = new();
    internal Action? CancelDownload { get; set; }
    /// <summary>一時停止のために止めている最中（止まったら待機中に戻す）。</summary>
    internal bool PauseRequested { get; set; }
    internal long LastProgressTick { get; set; }

    /// <summary>取りやめた（<see cref="DownloadService.Withdraw"/>）。止まったら一覧からも消す。</summary>
    public bool Withdrawn { get; internal set; }

    /// <summary>
    /// 一時的な失敗で、あとで自動でもう一度試す回数（2026-11-13 ユーザー指摘「大多数がエラーとなる」）。
    /// 利用者が「もう一度試す」を押すと新しい作品になるので 0 から。
    /// </summary>
    internal int AutoRetries { get; set; }

    /// <summary>失敗したとき、自動でやり直してよい失敗か（Fail が決める）。</summary>
    internal bool AutoRetryable { get; set; }

    DateTimeOffset? retryAt;
    /// <summary>自動でもう一度試す時刻。それまでは待機中のまま始めない。</summary>
    public DateTimeOffset? RetryAt { get => retryAt; set { if (Set(ref retryAt, value)) Notify(nameof(StateText)); } }

    /// <summary>自動でやり直す前の失敗の理由（表示用）。</summary>
    internal string? RetryReason { get; set; }

    /// <summary>一時停止で止めた作品を、次に再開できるよう待機中に戻す。</summary>
    internal void ResetForResume()
    {
        Cancellation = new();
        PauseRequested = false;
        Error = null;
        Detail = null;
        SetBytes(0, 0);
        State = DownloadState.Waiting;
    }

    bool sitePaused;
    /// <summary>この提供元のダウンロードが一時停止中か（待機中の表示に使う）。</summary>
    public bool SitePaused { get => sitePaused; set { if (Set(ref sitePaused, value)) Notify(nameof(StateText)); } }
    /// <summary>履歴（download_log）の行ID。完了して記録したものだけ。</summary>
    public long? LogId { get; set; }
    /// <summary>保存待ちとしてデータベースに記録済みか。</summary>
    internal bool Persisted { get; set; }
    /// <summary>データベースにエラーとして記録済みか（2026-11-14: 再起動してもエラーの作品を残す）。</summary>
    internal bool PersistedFailed { get; set; }
    /// <summary>保存先のサブフォルダ（YouTube の再生リスト名）。</summary>
    public string? Folder { get; init; }
    /// <summary>保存のしかた（保存済みの再ダウンロード・音声だけ）。</summary>
    public DownloadOptions Options { get; init; }
    public bool AudioOnly => Options.HasFlag(DownloadOptions.AudioOnly);
    public bool Redownload => Options.HasFlag(DownloadOptions.Redownload);

    System.Windows.Media.ImageSource? thumbnail;
    /// <summary>一覧に出すサムネイル（なければ提供元のアイコン）。</summary>
    public System.Windows.Media.ImageSource? Thumbnail
    {
        get
        {
            // 履歴が多くても起動が重くならないよう、画面に出たときに初めて読み込む
            if (thumbnail is null && ThumbnailLoader is { } load) { ThumbnailLoader = null; thumbnail = load(); }
            return thumbnail;
        }
        set { if (Set(ref thumbnail, value)) Notify(nameof(HasThumbnail)); }
    }
    public bool HasThumbnail => Thumbnail != null;
    /// <summary>サムネイルを後から読み込む処理（キャッシュ済みのもの）。</summary>
    internal Func<System.Windows.Media.ImageSource?>? ThumbnailLoader { get; set; }

    /// <summary>提供元ラベルの色。</summary>
    public string SiteColor => ColorOf(Source);

    /// <summary>提供元ごとの色（作品集めの表示でも使う）。</summary>
    public static string ColorOf(string source) => source switch
    {
        Sources.Rule34Video => "#B5412D",
        Sources.Hitomi => "#2E4A62",
        Sources.Pawchive => "#8A6528",
        Sources.X => "#1F1B16",
        Sources.Pixiv => "#3A7CA5",
        Sources.Dlsite => "#2C6E8F",
        Sources.AsmrOne => "#5B6E3A",
        Sources.Web => "#6B5A42",
        Sources.YouTube => "#7A4E8C",
        _ => "#4A4136",
    };
    public DateTimeOffset? CompletedAt { get => completedAt; set { if (Set(ref completedAt, value)) Notify(nameof(StateText)); } }

    /// <summary>以前の起動で完了したダウンロードを、完了済みとして表示する。</summary>
    public static DownloadJob FromLog(DownloadLogEntry e) => new(e.Source, e.ExternalId ?? "", e.Url ?? "", e.Title)
    {
        state = DownloadState.Completed, progress = 100, path = e.Path, completedAt = e.CompletedAt, LogId = e.Id,
    };

    /// <summary>以前の起動で「取得できない」と分かった作品を、失敗として表示する。</summary>
    public static DownloadJob FromUnavailable(UnavailableEntry e) => new(e.Source, e.ExternalId, e.Url ?? "", e.Title)
    {
        state = DownloadState.Unavailable, error = e.Error, completedAt = e.FailedAt, Folder = e.Folder,
    };

    /// <summary>提供元ラベル。音声だけ・再ダウンロードなら、そう分かるように付け足す。</summary>
    public string SourceName => Sources.DisplayName(Source) + (AudioOnly ? "・音声" : "") + (Redownload ? "・再DL" : "");
    public string Title { get => title ?? $"ID {Id}"; set => Set(ref title, value, nameof(Title)); }
    public DownloadState State
    {
        get => state;
        set
        {
            if (!Set(ref state, value)) return;
            // 2026-11-20 フリーズ対策の見張り: ダウンロードの段階が変わったら印を付ける（完了のあとはファイルの移動・collect.db への書き込みが続く）
            MediaShelf.App.Services.UiActivity.Mark(StageMarks[(int)value]);
            Notify(nameof(StateText), nameof(IsActive), nameof(CanRetry), nameof(IsIndeterminate), nameof(ShowProgress), nameof(IsUnavailable), nameof(StateColor));
        }
    }

    static readonly string[] StageMarks = [.. Enum.GetValues<DownloadState>().Select(s => "Download." + s)];
    /// <summary>0〜100。不明なら -1。</summary>
    public double Progress { get => progress; set { if (Set(ref progress, value)) Notify(nameof(IsIndeterminate), nameof(StateText)); } }
    public string? Detail { get => detail; set { if (Set(ref detail, value)) Notify(nameof(StateText)); } }
    public string? Path { get => path; set => Set(ref path, value); }
    /// <summary>
    /// 何枚かに分かれる作品（pixiv・Pawchive）で選んだファイル名の元と、そのフォルダ。再試行のとき、途中まで保存したファイルの続きにする。
    /// </summary>
    public (string Folder, string Base)? FileBase { get; set; }
    public string? Error { get => error; set { if (Set(ref error, value)) Notify(nameof(StateText)); } }

    public void SetBytes(long received, long total)
    {
        this.received = received;
        this.total = total;
        Progress = total > 0 ? Math.Round(received * 100.0 / total, 1) : -1;
        Notify(nameof(StateText));
    }

    public bool IsActive => State is DownloadState.Waiting or DownloadState.Preparing or DownloadState.Downloading;
    public bool CanRetry => State is DownloadState.Failed or DownloadState.Canceled or DownloadState.Unavailable;
    /// <summary>「失敗」ラベルを付ける（取得できないと分かったもの）。</summary>
    public bool IsUnavailable => State == DownloadState.Unavailable;
    public bool ShowProgress => State is DownloadState.Preparing or DownloadState.Downloading;
    public bool IsIndeterminate => State == DownloadState.Preparing || Progress < 0;

    /// <summary>一覧の状態ラベル（完了・失敗など）。</summary>
    public string StateLabel => State switch
    {
        DownloadState.Waiting => SitePaused ? "一時停止" : "待機中",
        DownloadState.Preparing => "準備中",
        DownloadState.Downloading => "ダウンロード中",
        DownloadState.Completed => "✓ 完了",
        DownloadState.Failed => "! エラー",
        DownloadState.Unavailable => "✕ 失敗",
        DownloadState.Canceled => "キャンセル",
        _ => "",
    };

    /// <summary>一覧の状態ラベル（暗い背景の上に枠と文字だけで描く）の色。</summary>
    public string StateColor => StateColors.TextFor(State);

    /// <summary>一覧の行に出す詳しい説明（ラベルと同じ言葉は繰り返さない）。</summary>
    public string DetailText => State switch
    {
        DownloadState.Waiting => "",
        DownloadState.Completed => (CompletedAt is { } t ? $"{t.ToLocalTime():yyyy/MM/dd HH:mm}" : "")
            + (Detail is null ? "" : $"　{Detail}") + (Path is null ? "" : $"　{System.IO.Path.GetFileName(Path)}"),
        DownloadState.Failed => Error ?? "",
        DownloadState.Canceled => "",
        _ => StateText,
    };

    /// <summary>一覧の行の右上に出す短い情報（完了・失敗の日時、ダウンロード中の進み具合）。</summary>
    public string MetaText => State switch
    {
        DownloadState.Completed or DownloadState.Unavailable => CompletedAt is { } t ? $"{t.ToLocalTime():MM/dd HH:mm}" : "",
        DownloadState.Downloading => total > 0 ? $"{Progress:0}%　{Size(received)} / {Size(total)}"
            : Progress >= 0 ? $"{Progress:0}%" : received > 0 ? Size(received) : "",
        _ => "",
    };

    /// <summary>一覧の行の下に出す説明（エラーの内容・保存したファイル名・いまの作業）。長ければ2行まで折り返す。</summary>
    public string NoteText => State switch
    {
        DownloadState.Waiting => SitePaused ? "一時停止中（ダウンロード画面のカードで再開できます）" : RetryAt is { } r ? RetryText(r) : "",
        DownloadState.Preparing => Detail ?? "準備中…",
        DownloadState.Downloading => Detail ?? "",
        DownloadState.Completed => string.Join("　", new[] { Detail, Path is null ? null : System.IO.Path.GetFileName(Path) }.Where(s => !string.IsNullOrEmpty(s))),
        DownloadState.Failed or DownloadState.Unavailable => Error ?? "",
        _ => "",
    };

    /// <summary>エラー・失敗（説明を状態の色で目立たせる）。</summary>
    public bool IsProblem => State is DownloadState.Failed or DownloadState.Unavailable;

    public string StateText => State switch
    {
        DownloadState.Waiting => SitePaused ? "一時停止中" : RetryAt is { } r ? RetryText(r) : "待機中",
        DownloadState.Preparing => Detail ?? "準備中…",
        DownloadState.Downloading => total > 0
            ? $"{Progress:0}%　{Size(received)} / {Size(total)}" + (Detail is null ? "" : $"　{Detail}")
            : Progress >= 0 ? $"{Progress:0}%" + (Detail is null ? "" : $"　{Detail}")
            : received > 0 || Detail is null ? $"ダウンロード中　{Size(received)}" + (Detail is null ? "" : $"　{Detail}")
            : Detail, // yt-dlp の後処理中（結合など）
        DownloadState.Completed => (CompletedAt is { } t ? $"完了　{t.ToLocalTime():yyyy/MM/dd HH:mm}" : "完了")
            + (Detail is null ? "" : $"　{Detail}") + (Path is null ? "" : $"　{System.IO.Path.GetFileName(Path)}"),
        DownloadState.Failed => "エラー：" + Error,
        DownloadState.Unavailable => (CompletedAt is { } f ? $"{f.ToLocalTime():yyyy/MM/dd HH:mm}　" : "") + Error,
        DownloadState.Canceled => "キャンセルしました",
        _ => "",
    };

    string RetryText(DateTimeOffset at) =>
        $"{at.ToLocalTime():HH:mm} に自動でもう一度試します（{AutoRetries}回目）" + (RetryReason is { Length: > 0 } why ? $"　前回：{why}" : "");

    static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name!);
        return true;
    }

    void Notify(params string[] names)
    {
        foreach (var n in names)
        {
            PropertyChanged?.Invoke(this, new(n));
            // 状態の文言が変わればラベルと説明も変わる
            if (n == nameof(StateText))
                foreach (var dep in new[] { nameof(StateLabel), nameof(DetailText), nameof(MetaText), nameof(NoteText), nameof(IsProblem) })
                    PropertyChanged?.Invoke(this, new(dep));
        }
    }
}

/// <summary>状態の色（ダウンロード一覧と YouTube の動画一覧で共通）。</summary>
public static class StateColors
{
    /// <summary>札の地の色（上に白い文字を載せる。YouTube の動画一覧）。どれも白とのコントラスト 4.5:1 以上。</summary>
    public const string Done = "#2E7D32", Failed = "#D32F2F", Error = "#C24A00", Active = "#0A6ED8", Neutral = "#6B7280";

    public static string For(DownloadState state) => state switch
    {
        DownloadState.Completed => Done,
        DownloadState.Unavailable => Failed,
        DownloadState.Failed => Error,
        DownloadState.Preparing or DownloadState.Downloading => Active,
        _ => Neutral,
    };

    /// <summary>
    /// 暗い地（ダウンロード一覧の行 #343438・欄 #2A2A2D）の上に文字や枠として描くときの色。どれもコントラスト 4.5:1 以上。
    /// 2026-12-15: 前の明るい背景（生成り）用の濃い色が残っていて、暗い行の上で読みにくかった（1.6〜2.0:1）。
    /// </summary>
    public const string DoneText = "#30D158", FailedText = "#FF8A80", ErrorText = "#FFB340", ActiveText = "#64B5FF", NeutralText = "#AEAEB2";

    public static string TextFor(DownloadState state) => state switch
    {
        DownloadState.Completed => DoneText,
        DownloadState.Unavailable => FailedText,
        DownloadState.Failed => ErrorText,
        DownloadState.Preparing or DownloadState.Downloading => ActiveText,
        _ => NeutralText,
    };
}
