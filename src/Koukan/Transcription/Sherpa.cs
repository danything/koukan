using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// sherpa-onnx 2.0.4 の C API (c-api.h) のうち、留守電を文字にするのに使うものだけ。libsherpa-onnx-c-api.so はアプリの隣に置く。
/// 設定の構造体は大きいので、使う欄だけを c-api.h の offsetof の位置に書く (x64 と aarch64 で同じ)。版を上げたら位置を確かめ直す
/// </summary>
internal static unsafe partial class Sherpa
{
    const string Lib = "sherpa-onnx-c-api";

    /// <summary>SherpaOnnxOfflineRecognizerConfig (640 バイト)</summary>
    [StructLayout(LayoutKind.Explicit, Size = 640)]
    public struct RecognizerConfig
    {
        [FieldOffset(0)] public int SampleRate;
        [FieldOffset(4)] public int FeatureDim;
        [FieldOffset(8)] public nint Encoder;
        [FieldOffset(16)] public nint Decoder;
        [FieldOffset(24)] public nint Joiner;
        [FieldOffset(104)] public nint Tokens;
        [FieldOffset(112)] public int NumThreads;
        [FieldOffset(120)] public nint Provider;
        [FieldOffset(544)] public nint DecodingMethod;
    }

    /// <summary>SherpaOnnxVadModelConfig (88 バイト)。silero VAD だけ</summary>
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    public struct VadConfig
    {
        [FieldOffset(0)] public nint Model;
        [FieldOffset(8)] public float Threshold;
        [FieldOffset(12)] public float MinSilenceDuration;
        [FieldOffset(16)] public float MinSpeechDuration;
        [FieldOffset(20)] public int WindowSize;
        [FieldOffset(24)] public float MaxSpeechDuration;
        [FieldOffset(32)] public int SampleRate;
        [FieldOffset(36)] public int NumThreads;
        [FieldOffset(40)] public nint Provider;
    }

    /// <summary>SherpaOnnxSpeechSegment。start は入れた標本の通しの位置</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Segment
    {
        public long Start;
        public float* Samples;
        public int N;
    }

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxCreateOfflineRecognizer")]
    public static partial nint CreateOfflineRecognizer(in RecognizerConfig config);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxDestroyOfflineRecognizer")]
    public static partial void DestroyOfflineRecognizer(nint recognizer);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxCreateOfflineStream")]
    public static partial nint CreateOfflineStream(nint recognizer);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxDestroyOfflineStream")]
    public static partial void DestroyOfflineStream(nint stream);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxAcceptWaveformOffline")]
    public static partial void AcceptWaveformOffline(nint stream, int sampleRate, float* samples, int n);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxDecodeOfflineStream")]
    public static partial void DecodeOfflineStream(nint recognizer, nint stream);

    /// <summary>返すのは SherpaOnnxOfflineRecognizerResult。頭の欄が text (const char*)</summary>
    [LibraryImport(Lib, EntryPoint = "SherpaOnnxGetOfflineStreamResult")]
    public static partial nint* GetOfflineStreamResult(nint stream);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxDestroyOfflineRecognizerResult")]
    public static partial void DestroyOfflineRecognizerResult(nint* result);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxCreateVoiceActivityDetector")]
    public static partial nint CreateVoiceActivityDetector(in VadConfig config, float bufferSizeInSeconds);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxDestroyVoiceActivityDetector")]
    public static partial void DestroyVoiceActivityDetector(nint vad);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxVoiceActivityDetectorAcceptWaveform")]
    public static partial void VadAcceptWaveform(nint vad, float* samples, int n);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxVoiceActivityDetectorEmpty")]
    public static partial int VadEmpty(nint vad);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxVoiceActivityDetectorFront")]
    public static partial Segment* VadFront(nint vad);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxDestroySpeechSegment")]
    public static partial void DestroySpeechSegment(Segment* segment);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxVoiceActivityDetectorPop")]
    public static partial void VadPop(nint vad);

    [LibraryImport(Lib, EntryPoint = "SherpaOnnxVoiceActivityDetectorFlush")]
    public static partial void VadFlush(nint vad);
}
