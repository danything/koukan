using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// sherpa-onnx に入っている ONNX Runtime (1.28) の C API。OrtApi は関数の表なので、使う関数を表の番号で引き、
/// <c>delegate* unmanaged</c> で呼ぶ (番号は onnxruntime_c_api.h の struct OrtApi の並び。足すだけで変わらない)。
/// FAX の OCR で使う。失敗は <see cref="InvalidOperationException"/>
/// </summary>
internal sealed unsafe partial class Ort : IDisposable
{
    const uint ApiVersion = 28;

    [LibraryImport("onnxruntime", EntryPoint = "OrtGetApiBase")]
    private static partial nint* GetApiBase();

    readonly nint* api;
    readonly nint env;
    readonly nint memoryInfo;
    readonly int threads;

    public Ort(int threads)
    {
        // OrtApiBase は { GetApi, GetVersionString }
        var getApi = (delegate* unmanaged<uint, nint*>)GetApiBase()[0];
        api = getApi(ApiVersion);
        if (api == null) throw new InvalidOperationException($"ONNX Runtime が API の版 {ApiVersion} を持っていません");
        this.threads = threads;
        nint e, m;
        fixed (byte* id = "koukan"u8) Check(((delegate* unmanaged<int, byte*, nint*, nint>)api[3])(3, id, &e)); // CreateEnv (ログは ERROR だけ)
        env = e;
        Check(((delegate* unmanaged<int, int, nint*, nint>)api[69])(0, 0, &m)); // CreateCpuMemoryInfo (OrtDeviceAllocator, OrtMemTypeDefault)
        memoryInfo = m;
    }

    /// <summary>関数を引いて呼ぶ。返すのは OrtStatus* (NULL なら成功)</summary>
    void Check(nint status)
    {
        if (status == 0) return;
        var message = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)api[2])(status)); // GetErrorMessage
        ((delegate* unmanaged<nint, void>)api[93])(status); // ReleaseStatus
        throw new InvalidOperationException($"ONNX Runtime: {message}");
    }

    static nint Utf8(string s) => Marshal.StringToCoTaskMemUTF8(s);

    public Session Open(string path)
    {
        nint options, session;
        Check(((delegate* unmanaged<nint*, nint>)api[10])(&options)); // CreateSessionOptions
        try
        {
            Check(((delegate* unmanaged<nint, int, nint>)api[24])(options, threads)); // SetIntraOpNumThreads
            Check(((delegate* unmanaged<nint, int, nint>)api[25])(options, 1)); // SetInterOpNumThreads
            // 大きさの違う絵を続けて入れるので、使い終えたメモリを持ち続けない
            Check(((delegate* unmanaged<nint, nint>)api[19])(options)); // DisableCpuMemArena
            var p = Utf8(path);
            try
            {
                Check(((delegate* unmanaged<nint, byte*, nint, nint*, nint>)api[7])(env, (byte*)p, options, &session)); // CreateSession
            }
            finally
            {
                Marshal.FreeCoTaskMem(p);
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, void>)api[100])(options); // ReleaseSessionOptions
        }
        return new Session(this, session);
    }

    public void Dispose()
    {
        ((delegate* unmanaged<nint, void>)api[94])(memoryInfo); // ReleaseMemoryInfo
        ((delegate* unmanaged<nint, void>)api[92])(env); // ReleaseEnv
    }

    /// <summary>入力 1 つ・出力 1 つの float のモデル</summary>
    public sealed class Session(Ort ort, nint handle) : IOcrModel
    {
        readonly string input = ort.Name(handle, 36); // SessionGetInputName
        readonly string output = ort.Name(handle, 37); // SessionGetOutputName

        /// <summary>モデルの中の付け足しの値 (認識の文字の一覧など)。無ければ null</summary>
        public string? Metadata(string key)
        {
            var api = ort.api;
            nint meta, allocator, value;
            ort.Check(((delegate* unmanaged<nint, nint*, nint>)api[111])(handle, &meta)); // SessionGetModelMetadata
            try
            {
                ort.Check(((delegate* unmanaged<nint*, nint>)api[78])(&allocator)); // GetAllocatorWithDefaultOptions
                var k = Utf8(key);
                try
                {
                    ort.Check(((delegate* unmanaged<nint, nint, byte*, nint*, nint>)api[116])(meta, allocator, (byte*)k, &value)); // ModelMetadataLookupCustomMetadataMap
                }
                finally
                {
                    Marshal.FreeCoTaskMem(k);
                }
                if (value == 0) return null;
                var s = Marshal.PtrToStringUTF8(value);
                ort.Check(((delegate* unmanaged<nint, nint, nint>)api[76])(allocator, value)); // AllocatorFree
                return s;
            }
            finally
            {
                ((delegate* unmanaged<nint, void>)api[118])(meta); // ReleaseModelMetadata
            }
        }

        /// <summary>形 <paramref name="shape"/> の入力で動かし、出力の値と形を返す</summary>
        public (float[] Data, long[] Shape) Run(float[] data, long[] shape)
        {
            var api = ort.api;
            nint tensor, result = 0;
            fixed (float* d = data)
            fixed (long* s = shape)
            {
                // CreateTensorWithDataAsOrtValue (ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT = 1)
                ort.Check(((delegate* unmanaged<nint, void*, nuint, long*, nuint, int, nint*, nint>)api[49])(ort.memoryInfo, d, (nuint)(data.Length * sizeof(float)), s, (nuint)shape.Length, 1, &tensor));
                try
                {
                    var i = Utf8(input);
                    var o = Utf8(output);
                    try
                    {
                        // Run(session, run_options, input_names, inputs, n, output_names, n, outputs)
                        ort.Check(((delegate* unmanaged<nint, nint, nint*, nint*, nuint, nint*, nuint, nint*, nint>)api[9])(handle, 0, &i, &tensor, 1, &o, 1, &result));
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(i);
                        Marshal.FreeCoTaskMem(o);
                    }
                }
                finally
                {
                    ((delegate* unmanaged<nint, void>)api[96])(tensor); // ReleaseValue
                }
            }
            try
            {
                nint info;
                nuint rank;
                ort.Check(((delegate* unmanaged<nint, nint*, nint>)api[65])(result, &info)); // GetTensorTypeAndShape
                long[] dims;
                try
                {
                    ort.Check(((delegate* unmanaged<nint, nuint*, nint>)api[61])(info, &rank)); // GetDimensionsCount
                    dims = new long[(int)rank];
                    fixed (long* p = dims) ort.Check(((delegate* unmanaged<nint, long*, nuint, nint>)api[62])(info, p, rank)); // GetDimensions
                }
                finally
                {
                    ((delegate* unmanaged<nint, void>)api[99])(info); // ReleaseTensorTypeAndShapeInfo
                }
                float* values;
                ort.Check(((delegate* unmanaged<nint, void**, nint>)api[51])(result, (void**)&values)); // GetTensorMutableData
                var count = 1L;
                foreach (var dim in dims) count *= dim;
                return (new ReadOnlySpan<float>(values, checked((int)count)).ToArray(), dims);
            }
            finally
            {
                ((delegate* unmanaged<nint, void>)api[96])(result); // ReleaseValue
            }
        }

        public void Dispose() => ((delegate* unmanaged<nint, void>)ort.api[95])(handle); // ReleaseSession
    }

    /// <summary>入力か出力の 0 番目の名前</summary>
    string Name(nint session, int function)
    {
        nint allocator, name;
        Check(((delegate* unmanaged<nint*, nint>)api[78])(&allocator)); // GetAllocatorWithDefaultOptions
        Check(((delegate* unmanaged<nint, nuint, nint, nint*, nint>)api[function])(session, 0, allocator, &name));
        var s = Marshal.PtrToStringUTF8(name) ?? "";
        Check(((delegate* unmanaged<nint, nint, nint>)api[76])(allocator, name)); // AllocatorFree
        return s;
    }
}
