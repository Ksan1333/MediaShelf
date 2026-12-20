using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.Transcription;
using MediaShelf.Data;

namespace MediaShelf.App.Diagnostics;

/// <summary>文字起こしの見本（文はすべて架空）。</summary>
internal static class DemoTranscript
{
    public static void Prepare(LibraryService library, string path)
    {
        library.TranscriberFactory = () => new Sample();
        library.Transcribe([path], () => false);
    }

    private sealed class Sample : ITranscriber
    {
        public string ModelName => "large-v3";

        public bool UsesGpu => true;

        public bool TakeSound(string path, CancellationToken cancel) => true;

        public IReadOnlyList<SpokenLine> Listen(Action<double> progress, CancellationToken cancel) =>
        [
            new(850_000, 853_000, "今日は架空の島に来ています"), new(858_000, 861_000, "ちょっと風が強いけど、天気はとてもいいです"), new(872_000, 876_000, "見て見て、海に沈む夕日がすごくきれい"),
            new(880_000, 882_000, "写真撮っとこう"), new(891_000, 894_000, "このあと宿に戻ります"), new(902_000, 905_000, "夕飯は近くの食堂で、魚料理を食べる予定です"),
        ];
    }
}
