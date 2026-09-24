namespace Rimling.Core
{
    public sealed class TtsAudio { public float[] Samples; public int SampleRate; public int Channels = 1; public double CostUsd; }
    public sealed class SttResult { public bool Ok; public string Text; public string Error; public double CostUsd; }

    public interface ITtsEngine
    {
        string Id { get; }
        bool IsReady(out string whyNot);
        TtsAudio Synthesize(string text, string voice, string languageCode);   // WORKER THREAD
    }

    public interface ISttEngine
    {
        string Id { get; }
        bool IsReady(out string whyNot);
        SttResult Transcribe(byte[] wav16kMono, string languageCode);          // WORKER THREAD
    }
}
