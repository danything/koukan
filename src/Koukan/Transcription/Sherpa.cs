using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// sherpa-onnx 2.0.4 の C API (c-api.h) のうち、声の区間を探す (silero VAD) のに使うものだけ。libsherpa-onnx-c-api.so はアプリの隣に置く。
/// 設定の構造体は、使う欄だけを c-api.h の offsetof の位置に書く (x64 と aarch64 で同じ)。版を上げたら位置を確かめ直す
/// </summary>
internal static unsafe partial class Sherpa
{
    const string Lib = "sherpa-onnx-c-api";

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
