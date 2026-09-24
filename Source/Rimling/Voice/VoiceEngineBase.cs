using System.Threading;
using Rimling.Core;

namespace Rimling.Voice
{
    // Common state for our TTS engines. Engines are created per utterance on the MAIN THREAD (they snapshot the
    // settings they need, incl. translated display names) and then used from ONE worker thread, so the
    // LastError fields need no locking.
    public abstract class TtsEngineBase : ITtsEngine
    {
        public abstract string Id { get; }
        public string DisplayName { get; protected set; } = "";
        public virtual bool IsPaid => false;               // subject to the USD spending caps
        public virtual string LogName => Id;               // English, for the log (engine, model, voice; never a key)
        public CancellationToken Cancel;
        public VoiceErrorKind LastErrorKind;
        public string LastErrorDetail;

        public abstract bool IsReady(out string whyNot);
        public abstract TtsAudio Synthesize(string text, string voice, string languageCode);   // WORKER

        protected TtsAudio Fail(VoiceErrorKind kind, string detail)
        {
            LastErrorKind = kind;
            LastErrorDetail = VoiceErrors.Clean(detail);
            return null;
        }

        protected void ClearError() { LastErrorKind = VoiceErrorKind.None; LastErrorDetail = null; }
    }

    public abstract class SttEngineBase : ISttEngine
    {
        public abstract string Id { get; }
        public string DisplayName { get; protected set; } = "";
        public virtual bool IsPaid => false;               // subject to the USD spending caps
        public virtual string LogName => Id;               // English, for the log (engine, model; never a key)
        public CancellationToken Cancel;
        public VoiceErrorKind LastErrorKind;
        public string LastErrorDetail;

        public abstract bool IsReady(out string whyNot);
        public abstract SttResult Transcribe(byte[] wav16kMono, string languageCode);          // WORKER

        protected SttResult Fail(VoiceErrorKind kind, string detail)
        {
            LastErrorKind = kind;
            LastErrorDetail = VoiceErrors.Clean(detail);
            return new SttResult { Ok = false, Error = kind + ": " + LastErrorDetail };
        }
    }
}
