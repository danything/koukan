using System.Collections.Concurrent;
using Koukan.Fax;

namespace Koukan.Tests;

/// <summary>偽の FAX。作ったものは <see cref="Created"/> に並ぶ。<see cref="Complete"/> で手順を終える</summary>
sealed class FakeFaxFactory : IFaxSessionFactory
{
    public ConcurrentQueue<(FaxOptions Options, FakeFaxSession Session)> Created { get; } = new();

    /// <summary>CNG を聞いたことにする (次の 1 枚で true)</summary>
    public volatile bool Cng;

    public IFaxSession Create(FaxOptions options)
    {
        var session = new FakeFaxSession(options);
        Created.Enqueue((options, session));
        return session;
    }

    public IFaxToneDetector CreateToneDetector() => new Tone(this);

    sealed class Tone(FakeFaxFactory factory) : IFaxToneDetector
    {
        public bool Process(ReadOnlySpan<short> frame)
        {
            if (!factory.Cng) return false;
            factory.Cng = false;
            return true;
        }

        public void Dispose()
        {
        }
    }

    public async Task<(FaxOptions Options, FakeFaxSession Session)> NextAsync(CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (Created.TryDequeue(out var s)) return s;
            await Task.Delay(25, ct);
        }
        throw new AssertFailedException("FAX が作られませんでした");
    }
}

/// <summary>受けるなら、終えたときに TIFF の代わりのファイルを書く</summary>
sealed class FakeFaxSession(FaxOptions options) : IFaxSession
{
    readonly TaskCompletionSource<FaxResult> done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Frames;

    public Task<FaxResult> Completed => done.Task;

    public void Process(ReadOnlySpan<short> received, Span<short> transmit)
    {
        Interlocked.Increment(ref Frames);
        transmit.Clear();
    }

    public void Complete(FaxResult result)
    {
        if (!options.Sending && result.Pages > 0) File.WriteAllText(options.TiffPath, "tiff");
        done.TrySetResult(result);
    }

    /// <summary>途中で閉じた (相手が切った)</summary>
    public void Dispose() => done.TrySetResult(new FaxResult(false, 0, 49, null));
}
