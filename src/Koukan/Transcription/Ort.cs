using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// sherpa-onnx に入っている ONNX Runtime (1.28) の C API。OrtApi は関数の表なので、使う関数を表の番号で引き、
/// <c>delegate* unmanaged</c> で呼ぶ (番号は onnxruntime_c_api.h の struct OrtApi の並び。足すだけで変わらない)。
/// FAX の OCR と留守電の音声認識で使う。失敗は <see cref="InvalidOperationException"/>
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
            // 大きさの違う絵や音を続けて入れるので、使い終えたメモリを持ち続けない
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

    /// <summary>開いたモデル。<see cref="IOcrModel"/> としては、入力 1 つ・出力 1 つの float のモデル</summary>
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
            var output = Run([new(input, data, shape)], [this.output])[0];
            return ((float[])output.Data, output.Shape);
        }

        /// <summary>名前を付けた入力で動かし、<paramref name="outputs"/> の順に出力を返す</summary>
        public OrtTensor[] Run(OrtTensor[] inputs, string[] outputs)
        {
            var api = ort.api;
            var names = new nint[inputs.Length + outputs.Length];
            var values = new nint[inputs.Length + outputs.Length];
            var pins = new GCHandle[inputs.Length];
            try
            {
                for (var i = 0; i < inputs.Length; i++)
                {
                    names[i] = Utf8(inputs[i].Name);
                    pins[i] = GCHandle.Alloc(inputs[i].Data, GCHandleType.Pinned);
                    var shape = inputs[i].Shape;
                    // float も int32 も 4 バイト
                    var type = (inputs[i].Data is float[]) ? Float : Int32;
                    var bytes = (nuint)inputs[i].Data.Length * 4;
                    // CreateTensorWithDataAsOrtValue
                    fixed (long* s = shape)
                    fixed (nint* v = &values[i])
                        ort.Check(((delegate* unmanaged<nint, void*, nuint, long*, nuint, int, nint*, nint>)api[49])(ort.memoryInfo, (void*)pins[i].AddrOfPinnedObject(), bytes, s, (nuint)shape.Length, type, v));
                }
                for (var i = 0; i < outputs.Length; i++) names[inputs.Length + i] = Utf8(outputs[i]);
                // Run(session, run_options, input_names, inputs, n, output_names, n, outputs)
                fixed (nint* n = names)
                fixed (nint* v = values)
                    ort.Check(((delegate* unmanaged<nint, nint, nint*, nint*, nuint, nint*, nuint, nint*, nint>)api[9])(handle, 0, n, v, (nuint)inputs.Length, n + inputs.Length, (nuint)outputs.Length, v + inputs.Length));
                return [.. outputs.Select((name, i) => ort.Read(name, values[inputs.Length + i]))];
            }
            finally
            {
                foreach (var v in values)
                    if (v != 0) ((delegate* unmanaged<nint, void>)api[96])(v); // ReleaseValue
                foreach (var n in names) Marshal.FreeCoTaskMem(n);
                foreach (var p in pins)
                    if (p.IsAllocated) p.Free();
            }
        }

        public void Dispose() => ((delegate* unmanaged<nint, void>)ort.api[95])(handle); // ReleaseSession
    }

    // ONNXTensorElementDataType
    const int Float = 1;
    const int Int32 = 6;

    /// <summary>出力の値と形を写し取る。float と int32 だけ</summary>
    OrtTensor Read(string name, nint value)
    {
        nint info;
        nuint rank;
        int type;
        long[] dims;
        Check(((delegate* unmanaged<nint, nint*, nint>)api[65])(value, &info)); // GetTensorTypeAndShape
        try
        {
            Check(((delegate* unmanaged<nint, int*, nint>)api[60])(info, &type)); // GetTensorElementType
            Check(((delegate* unmanaged<nint, nuint*, nint>)api[61])(info, &rank)); // GetDimensionsCount
            dims = new long[(int)rank];
            fixed (long* p = dims) Check(((delegate* unmanaged<nint, long*, nuint, nint>)api[62])(info, p, rank)); // GetDimensions
        }
        finally
        {
            ((delegate* unmanaged<nint, void>)api[99])(info); // ReleaseTensorTypeAndShapeInfo
        }
        void* data;
        Check(((delegate* unmanaged<nint, void**, nint>)api[51])(value, &data)); // GetTensorMutableData
        var count = 1L;
        foreach (var dim in dims) count *= dim;
        var n = checked((int)count);
        return new(name, type switch
        {
            Float => new ReadOnlySpan<float>(data, n).ToArray(),
            Int32 => new ReadOnlySpan<int>(data, n).ToArray(),
            _ => throw new InvalidOperationException($"ONNX Runtime: 出力 {name} の型 {type} は読めません"),
        }, dims);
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

/// <summary>ONNX のモデルの入力か出力の 1 つ。Data は float[] か int[]</summary>
internal readonly record struct OrtTensor(string Name, Array Data, long[] Shape);
