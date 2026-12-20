using System.IO;
using System.Net.Http;
using MediaShelf.App.AiTagging;

namespace MediaShelf.App.SemanticSearch;

/// <summary>「意味で探す」のモデルを入れる・開く。重みは押したときだけ配布元から取り、アプリに入っている計算の設計図と同じフォルダーに置く。</summary>
public static class SemanticModels
{
    public const string Repository = "line-corporation/clip-japanese-base-v2";

    /// <summary>確かめた版（2026-12-20。docs/design/features/search.md）。</summary>
    public const string Revision = "20189a7374da156cb0fdaff7066f7c670558cc60";

    private static readonly string[] Blueprints = [ClipModel.ImageFile, ClipModel.TextFile];

    public static IReadOnlyList<AiModelFile> Files { get; } =
    [
        new(ClipModel.WordsFile, 805_634, "b5cbdfa8aa7c54c8c5af85b78c309c54a5f2749a20468bf6f60eee007fe6fec1"),
        new(ClipModel.WeightsFile, 785_215_844, "6fef68a2bc2fa702207603e4ee61373dbbb916bb28ff3970f9b779d292aaf67e"),
    ];

    public static string DirectoryIn(string dataDirectory) => Path.Combine(dataDirectory, "models", "clip-japanese-base-v2");

    public static bool IsInstalled(string directory, IReadOnlyList<AiModelFile>? files = null) => AiTagModel.IsInstalled(directory, files ?? Files);

    public static Task InstallAsync(HttpClient http, string directory, IProgress<long>? progress, CancellationToken cancellation, IReadOnlyList<AiModelFile>? files = null) =>
        AiTagModel.InstallAsync(http, directory, progress, cancellation, files ?? Files, file => new($"https://huggingface.co/{Repository}/resolve/{Revision}/{file.Name}"));

    /// <summary>索引を作る側と探す側が、同時に開くことがある。</summary>
    private static readonly Lock Copying = new();

    /// <summary>モデルを開く。入っていなければ null。設計図は、アプリを更新したら新しいものに替える。</summary>
    public static ISemanticModel? Open(string dataDirectory, int threads)
    {
        var directory = DirectoryIn(dataDirectory);
        if (!IsInstalled(directory))
            return null;
        lock (Copying)
            foreach (var name in Blueprints)
            {
                var (from, to) = (new FileInfo(Path.Combine(AppContext.BaseDirectory, "models", name)), new FileInfo(Path.Combine(directory, name)));
                if (from.Exists && (!to.Exists || to.Length != from.Length || to.LastWriteTimeUtc != from.LastWriteTimeUtc))
                    from.CopyTo(to.FullName, overwrite: true);
            }
        return new ClipModel(directory, threads);
    }
}

/// <summary>探すときのモデル。開くのに時間がかかるので、使い終わっても少しの間は開いておき、使わなくなったら閉じてメモリを返す。</summary>
public sealed class SharedSemanticModel(Func<ISemanticModel?> open) : IDisposable
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(3);

    private readonly Lock _gate = new();
    private ISemanticModel? _model;
    private Timer? _timer;
    private long _used;

    /// <summary>モデルで調べる（入っていなければ null）。1 つずつ順に動く。</summary>
    public T? Use<T>(Func<ISemanticModel, T> run) where T : class
    {
        lock (_gate)
        {
            if ((_model ??= open()) is not { } model)
                return null;
            try
            {
                return run(model);
            }
            finally
            {
                _used = Environment.TickCount64;
                _timer ??= new Timer(_ => CloseUnused(), null, KeepFor, KeepFor);
            }
        }
    }

    private void CloseUnused()
    {
        lock (_gate)
            if (Environment.TickCount64 - _used >= KeepFor.TotalMilliseconds - 1000)
                Close();
    }

    private void Close()
    {
        _model?.Dispose();
        _timer?.Dispose();
        (_model, _timer) = (null, null);
    }

    public void Dispose()
    {
        lock (_gate)
            Close();
    }
}
