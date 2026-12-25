using System.Data.Common;
using System.Diagnostics;
using System.IO;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Collect;
using MediaShelf.App.SemanticSearch;
using MediaShelf.App.Services;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// ---- はじめの準備 › さらに分ける: 作品を裏で読む（2026-12-25） ----
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 種類をさらに分けるための作業。速く読めるもの → 中の絵や AI を使うものの順に 1 つずつ読み、10 秒ごとに覚える。
    /// 頼まれた分は 1 つの作業にまとめ、動いている間に頼まれた分は、あとに足す。
    /// </summary>
    private sealed class SplitReading : ISplitReader
    {
        private const string JobName = "種類を分けるために作品を見る";

        /// <summary>これより速く読めるものを先に読む（秒）。</summary>
        private const double Quick = 0.1;

        private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);

        private readonly ShellViewModel _shell;
        private readonly Lock _gate = new();
        private readonly Queue<Due> _quick = new(), _slow = new();
        private readonly Dictionary<string, Due> _quickById = new(StringComparer.Ordinal), _slowById = new(StringComparer.Ordinal);
        private readonly WorkTraits _known = new();
        private PictureSense? _sense;
        private bool _readsText = true;
        private BackgroundJob? _job;
        private Task<bool> _running = Task.FromResult(true);
        private int _done, _total;

        /// <summary>残りの見込み・読み終えた分の見込み・実際にかかった時間（秒）。</summary>
        private double _left, _expected, _spent;

        private sealed class Due(WorkSummary work)
        {
            public WorkSummary Work { get; } = work;

            public HashSet<Trait> Traits { get; } = [];
        }

        public SplitReading(ShellViewModel shell)
        {
            _shell = shell;
            shell.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(AiModelStatus) or nameof(SemanticModelStatus))
                    Changed?.Invoke(); // AI のモデルを入れている間と、入れ終わったとき
            };
        }

        public event Action? Changed;

        public string? Trait(WorkSummary work, Trait trait) => _known.Trait(work, trait);

        public SeenState Seen(WorkSummary work) => _known.Seen(work);

        public async Task LoadAsync(IReadOnlyList<WorkSummary> works)
        {
            try
            {
                await Task.Run(() =>
                {
                    _shell._library.LoadTraits(_known, works);
                    _readsText = _shell._library.PictureTextFactory() is not null;
                });
            }
            catch (Exception ex) when (ex is DbException or IOException)
            {
                CrashLog.Write($"作品を読んで分かったことを出せなかった: {ex.Message}"); // 覚えていないものとして、読み直す
            }
        }

        public async Task FillAsync(Trait trait, IReadOnlyList<WorkSummary> works)
        {
            var (library, roots) = (_shell._library, _shell._roots);
            try
            {
                if (trait == Core.Bundles.Trait.Size)
                    await Task.Run(() => library.FillSizes(_known, works, roots));
                else if (trait is Core.Bundles.Trait.Photo or Core.Bundles.Trait.Subject && CanSense && works.Any(w => w.Kind == MediaKind.Image && w.Unit == WorkUnit.File))
                    await Task.Run(() =>
                    {
                        if (_sense is null)
                        {
                            using var model = library.SemanticModelFactory(Threads);
                            if (model is null)
                                return;
                            _sense = new(model);
                        }
                        library.FillSense(_known, _sense, works, roots);
                    });
            }
            catch (Exception ex) when (ex is DbException or IOException or InvalidDataException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
                CrashLog.Write($"前に見た画像の結果を使えなかった: {ex.Message}"); // 1 つずつ読む
            }
        }

        private static int Threads => Math.Max(1, Environment.ProcessorCount / 2);

        private bool CanTag => _shell.IsFeatureOn(Feature.AiTags) && _shell.IsAiModelInstalled;

        private bool CanSense => _shell.IsFeatureOn(Feature.SemanticSearch) && _shell.IsSemanticModelInstalled;

        public bool Offers(SplitBy by) => by is not (SplitBy.Photo or SplitBy.Subject) || _shell.IsFeatureOn(Feature.SemanticSearch);

        public SplitBlock? BlockOf(Trait trait) => trait switch
        {
            Core.Bundles.Trait.Age or Core.Bundles.Trait.Origin when !CanTag =>
                !_shell.IsFeatureOn(Feature.AiTags) ? new(trait == Core.Bundles.Trait.Age ? "自分で決めた区分と DLsite の区分だけで分けます" : "名前とタグだけで分けます")
                : _shell.IsInstallingAiModel ? new($"AI のモデルを{_shell.AiModelStatus}")
                : new("AI のモデルを入れると、残りも見て分けます", $"入れる（{AiModelSizeText}）", _shell.InstallAiModelCommand),
            Core.Bundles.Trait.Photo or Core.Bundles.Trait.Subject when !CanSense =>
                _shell.IsInstallingSemanticModel ? new($"AI のモデルを{_shell.SemanticModelStatus}")
                : new("「意味で探す」のモデルを入れると、見て分けます", _shell.SemanticModelInstallText, _shell.InstallSemanticModelCommand),
            Core.Bundles.Trait.Language when !_readsText => new("Windows に日本語の文字の読み取りが入っていないので、名前と聞き取った文だけで分けます"),
            _ => null,
        };

        public double SecondsOf(Trait trait, MediaKind kind) => TraitReader.SecondsOf(trait, kind);

        public SplitProgress? Progress
        {
            get
            {
                if (_job is not { } job)
                    return null;
                lock (_gate)
                {
                    var pace = _spent > 5 && _expected > 0 ? Math.Clamp(_spent / _expected, 0.1, 10) : 1;
                    return new(_done, _total, _left * pace, job.State == JobState.Running ? null : job.Reason ?? "ほかの作業が終わるのを待っています");
                }
            }
        }

        public async Task<bool> ReadAsync(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
        {
            await Task.Run(() => Add(due));
            if (HasDue && _running.IsCompleted)
                _running = RunAsync();
            return await _running;
        }

        private void Add(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
        {
            // 速いものはディスクの並びの順に、AI が見るものは、少し見ただけでも全体の様子が分かるように、ばらばらの順に読む
            var works = due.GroupBy(d => (d.Work.Id, IsQuick: SecondsOf(d.Trait, d.Work.Kind) < Quick)).Select(g => (g.Key.IsQuick, g.First().Work, Traits: g.Select(d => d.Trait).ToList())).ToList();
            var slow = works.Where(w => !w.IsQuick).ToArray();
            Random.Shared.Shuffle(slow);
            // 進み具合を出す画面を待たせないように、並べてから加える
            var ordered = works.Where(w => w.IsQuick).OrderBy(w => w.Work.RootId, StringComparer.Ordinal).ThenBy(w => w.Work.SourcePath, StringComparer.OrdinalIgnoreCase).Concat(slow).ToList();
            lock (_gate)
            {
                foreach (var (isQuick, work, traits) in ordered)
                {
                    var (queue, byId) = isQuick ? (_quick, _quickById) : (_slow, _slowById);
                    if (!byId.TryGetValue(work.Id, out var one))
                    {
                        queue.Enqueue(byId[work.Id] = one = new(work));
                        _total++;
                    }
                    _left += traits.Where(one.Traits.Add).Sum(t => SecondsOf(t, work.Kind));
                }
            }
        }

        public void Drop(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
        {
            lock (_gate)
                foreach (var (work, trait) in due)
                    foreach (var byId in new[] { _quickById, _slowById })
                        if (byId.TryGetValue(work.Id, out var one) && one.Traits.Remove(trait))
                            _left = Math.Max(0, _left - SecondsOf(trait, work.Kind));
        }

        public void Stop()
        {
            if (_job is { } job)
                _shell.Jobs.Queue.Stop(job);
        }

        private async Task<bool> RunAsync()
        {
            string? error = null;
            BackgroundJob job;
            do
            {
                var roots = _shell._roots;
                var names = _shell._aiTagNames ??= AiTagNames.Create(null);
                var (canTag, canSense, directory) = (CanTag, CanSense, _shell.AiModelDirectory);
                var tools = new TraitTools(() => canTag && directory is not null ? _shell.AiTaggerFactory(directory) : null, () => canSense ? _shell._library.SemanticModelFactory(Threads) : null,
                    _shell._library.PictureTextFactory, names.TagFor, _shell._thumbnails);
                job = _job = _shell.Jobs.Queue.AddOnce(JobName, JobPriority.Started, turns =>
                {
                    JobDisks.Forget(); // 外付けのディスクは、つなぎ直すと番号が変わる
                    try
                    {
                        BackgroundIo.Run(() => ReadAll(turns, roots, tools));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new JobFailedException(error = ex.Message);
                    }
                    return Task.CompletedTask;
                });
                Changed?.Invoke();
                while (await Task.WhenAny(job.Completion, Task.Delay(500)) != job.Completion)
                    Changed?.Invoke();
            }
            while (!Finish(job.State == JobState.Done));
            _job = null;
            if (error is not null)
                CrashLog.Write($"{JobName}: {error}");
            Changed?.Invoke();
            return job.State == JobState.Done;
        }

        private bool HasDue
        {
            get
            {
                lock (_gate)
                    return _quick.Count + _slow.Count > 0;
            }
        }

        /// <returns>終わる間ぎわに頼まれた分が残っていれば false（続けて読む）。</returns>
        private bool Finish(bool isDone)
        {
            lock (_gate)
            {
                if (isDone && _quick.Count + _slow.Count > 0)
                    return false;
                _quick.Clear();
                _slow.Clear();
                _quickById.Clear();
                _slowById.Clear();
                (_done, _total, _left, _expected, _spent) = (0, 0, 0, 0, 0);
                return true;
            }
        }

        private bool ReadAll(JobTurns turns, IReadOnlyList<RootStatus> roots, TraitTools tools)
        {
            var (reads, clock) = (new JobReads(turns), new Stopwatch());
            var (unsaved, saved) = (new List<(WorkSummary, Trait, string)>(), Stopwatch.StartNew());
            using var reader = new TraitReader(_shell._library, roots, _known, tools);
            try
            {
                while (Take() is var (work, traits, isQuick, seconds))
                {
                    turns.Cancel.ThrowIfCancellationRequested();
                    clock.Reset();
                    try
                    {
                        var place = _shell._library.PlaceOf(work, roots) ?? throw new IOException("ドライブが接続されていません");
                        void Read()
                        {
                            clock.Start();
                            foreach (var (trait, value) in reader.Read(work, traits, turns.Cancel))
                            {
                                _known.Set(work, trait, value);
                                unsaved.Add((work, trait, value));
                            }
                            clock.Stop();
                        }
                        if (isQuick)
                            reads.Read(place, Read);
                        else
                            reads.ReadHeavy(place, Read);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        turns.Skip(); // 使用中か外れた: 覚えずに、次の機会に読む
                    }
                    if (saved.Elapsed > SaveEvery)
                    {
                        Save();
                        saved.Restart();
                    }
                    lock (_gate)
                    {
                        (_done, _left, _expected, _spent) = (_done + 1, Math.Max(0, _left - seconds), _expected + seconds, _spent + clock.Elapsed.TotalSeconds);
                        turns.Report(100.0 * _done / _total, $"{_done:N0} / {_total:N0} 件", null, _total > 1);
                    }
                }
            }
            finally
            {
                Save(); // 止めても、そこまでに読んだ分は残す
            }
            return true;

            void Save()
            {
                _shell._library.SaveTraits(unsaved);
                unsaved.Clear();
                reader.SaveVectors();
            }
        }

        private (WorkSummary Work, IReadOnlyCollection<Trait> Traits, bool IsQuick, double Seconds)? Take()
        {
            lock (_gate)
                while (true)
                {
                    var isQuick = _quick.Count > 0;
                    if (!(isQuick ? _quick : _slow).TryDequeue(out var next))
                        return null;
                    (isQuick ? _quickById : _slowById).Remove(next.Work.Id);
                    if (next.Traits.Count > 0)
                        return (next.Work, next.Traits, isQuick, next.Traits.Sum(t => SecondsOf(t, next.Work.Kind)));
                    _total--; // 読むのをやめた分
                }
        }
    }
}
