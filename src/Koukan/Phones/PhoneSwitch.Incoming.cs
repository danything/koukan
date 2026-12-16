using System.Net;
using System.Threading.Channels;
using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>
/// HGW からの着信 (docs/architecture.md の「着信の流れ」)。
/// <list type="number">
/// <item>内線の登録先を全部同時に鳴らし、最初に出たものとつなぐ</item>
/// <item><c>RING_SECONDS</c> で誰も出ないか全部が断ったら、出て留守電にする。緊急通報の後 30 分は留守電にせず、相手が切るまで呼び直す</item>
/// <item>出た後は HGW の側の音で FAX の CNG を聞き、聞いたら内線を切って (留守電なら止めて) FAX を受ける</item>
/// <item>終わったら、残ったファイルで結果を決めて履歴に書き、<see cref="Completed"/> で知らせる</item>
/// </list>
/// </summary>
public sealed partial class PhoneSwitch
{
    /// <summary>留守電を残したとみなす WAV の大きさ (8 kHz・16 bit で 1 秒と頭)</summary>
    const long MinVoicemailBytes = 16_044;

    /// <summary>緊急通報の後に、呼べる内線が無くなってから呼び直すまで</summary>
    static readonly TimeSpan RedialDelay = TimeSpan.FromSeconds(2);

    /// <summary>録音を止める無音の長さ</summary>
    static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(10);

    /// <summary>結果が決まった着信 (留守電・FAX の知らせに使う)</summary>
    public event Func<Call, Task>? Completed;

    public static string VoicemailFile(string id) => $"voicemail/{id}.wav";

    public static string FaxFile(string id) => $"fax/{id}.tif";

    /// <summary>着信の中の知らせ (From は null で流す)</summary>
    sealed record Redial : SipDialogEvent;

    /// <summary>留守電か音の受け渡しが終わった (Fax なら CNG を聞いた)</summary>
    sealed record MediaEnded(bool Fax) : SipDialogEvent;

    enum Phase { Ringing, Talking, Voicemail, Fax }

    async Task FromHgwAsync(ISipDialog hgw, CancellationToken ct)
    {
        // UDP は HGW の住所からだけ受ける
        if (!hgw.Peer.EndPoint.Address.Equals(config.HgwAddress))
        {
            await RejectAsync(hgw, 403);
            return;
        }
        if (config.Ngn)
        {
            // 網は登録した番号へだけ送ってくる。違えば断る (UNI 別表 1 の付表 ii-6 の 1)
            if (hgw.LocalUser != config.HgwUser)
            {
                await RejectAsync(hgw, 404);
                return;
            }
            // キャッチホンは作らないので、外線で話している間は話し中 (緊急通報の後は呼び返しかもしれないので鳴らす)
            if (Line.Busy && !emergencies.Recent())
            {
                await RejectAsync(hgw, 486);
                return;
            }
        }
        var id = Guid.NewGuid().ToString("N");
        // 表示名と番号は外 (HGW) から来るので、区切りになる文字と制御文字を落とす
        var name = new string((hgw.RemoteDisplayName ?? "").Where(c => !char.IsControl(c) && c is not ('"' or '<' or '>')).ToArray());
        var number = new string(hgw.RemoteUser.Where(c => char.IsAsciiDigit(c) || c is '+' or '*' or '#').ToArray());
        Record(id, () => callLog.Start(id, number, name, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var call = new Incoming(id, emergencies.Recent());
        using var busy = Line.Use();
        try
        {
            await using var hgwMedia = new MediaLeg(await rtp.OpenAsync(config.LineBind, ct), [UlawCodec.Codec], secure: false) { Address = config.LineAddress.ToString() };
            await using var phoneMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Any, ct), AudioCodecs.Preferred, secure: true);
            // SDP の無い INVITE (遅い申し出) は受けない
            if (hgw.RemoteSdp is not { } offer || hgwMedia.Answer(offer) is not { } answer)
            {
                await RejectAsync(hgw, 488);
                return;
            }
            await hgw.RingAsync(null, ct);
            await RunIncomingAsync(call, hgw, hgwMedia, answer, phoneMedia, number, name.Length > 0 ? name : null, ct);
        }
        finally
        {
            Finish(call);
        }
    }

    sealed class Incoming(string id, bool emergency)
    {
        public string Id { get; } = id;
        /// <summary>緊急通報の後の着信。留守電に回さない</summary>
        public bool Emergency { get; } = emergency;
        public bool Voicemail { get; set; }
        public bool Fax { get; set; }
    }

    async Task RunIncomingAsync(Incoming call, ISipDialog hgw, MediaLeg hgwMedia, string answer, MediaLeg phoneMedia, string number, string? name, CancellationToken ct)
    {
        using var watch = new CancellationTokenSource();
        var events = Channel.CreateUnbounded<(ISipDialog? From, SipDialogEvent Event)>();
        _ = WatchAsync(hgw, events.Writer, watch.Token);
        // 呼んだ登録先 → 見せた住所と内線の番号
        var forks = new Dictionary<ISipDialog, (string Address, string Extension)>();
        ISipDialog? callee = null;
        var phase = Phase.Ringing;
        // 今の音の仕事 (内線との受け渡し・留守電・FAX)。替えるときは止め終えてから
        CancellationTokenSource? media = null;
        var work = new List<Task>();
        using var tone = faxes.CreateToneDetector();

        async Task StopMediaAsync()
        {
            if (media is not null) await media.CancelAsync();
            await Task.WhenAll(work);
            work.Clear();
            media?.Dispose();
            media = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        async Task DialAsync()
        {
            foreach (var contact in config.Extensions.SelectMany(registrar.Lookup))
            {
                phoneMedia.Address = config.AddressFor(contact.Peer);
                try
                {
                    // 番号が無い (非通知) ときは、内線に anonymous と見せる (かけ直せる番号を見せない)
                    var fork = await ua.InviteAsync(new SipInvite(contact.Uri, contact.Peer, number.Length > 0 ? number : "anonymous", name, phoneMedia.Offer()), ct);
                    forks[fork] = (phoneMedia.Address, contact.Extension);
                    _ = WatchAsync(fork, events.Writer, watch.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogInformation("{Contact} へ INVITE を出せませんでした: {Message}", LogText.Safe(contact.Uri), LogText.Safe(ex.Message));
                }
            }
            if (forks.Count == 0) await NobodyAsync();
        }

        // 誰も出ない。ふだんは留守電へ、緊急通報の後は少し待って呼び直す
        async Task NobodyAsync()
        {
            if (call.Emergency) _ = SignalAfterAsync(RedialDelay, new Redial(), events.Writer, watch.Token);
            else await VoicemailAsync();
        }

        async Task VoicemailAsync()
        {
            phase = Phase.Voicemail;
            call.Voicemail = true;
            foreach (var d in forks.Keys) await HangUpAsync(d, ct);
            byte[] greeting;
            try
            {
                greeting = await File.ReadAllBytesAsync(calling.Greeting, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("留守電の案内を読めません。切ります: {Message}", LogText.Safe(ex.Message));
                // 断ると HGW の側の SipEnded が届き、ループを抜ける
                await RejectAsync(hgw, 480);
                return;
            }
            Respond(() => hgw.AcceptAsync(answer, ct).AsTask(), null, events.Writer, ct);
            await StopMediaAsync();
            var path = Path.Combine(calling.SpoolDir, VoicemailFile(call.Id));
            var token = media!.Token;
            work.Add(Task.Run(async () =>
            {
                var end = VoicemailEnd.Done;
                try
                {
                    end = await Voicemail.RunAsync(hgwMedia.Rtp, greeting, path, calling.VoicemailMaxSeconds, SilenceTimeout, tone, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    log.LogWarning(ex, "着信 {Id} の留守電を録れませんでした", call.Id);
                }
                if (!token.IsCancellationRequested) events.Writer.TryWrite((null, new MediaEnded(end == VoicemailEnd.Fax)));
            }, CancellationToken.None));
        }

        async Task FaxAsync()
        {
            phase = Phase.Fax;
            call.Fax = true;
            Record(call.Id, () => callLog.SetOutcome(call.Id, Outcomes.FaxReceiving));
            // 内線を切る。この後に来る内線の SipEnded では HGW を切らない
            if (callee is not null) await HangUpAsync(callee, ct);
            callee = null;
            await StopMediaAsync();
            var token = media!.Token;
            var options = new FaxOptions(Path.Combine(calling.SpoolDir, FaxFile(call.Id)), Sending: false);
            work.Add(Task.Run(async () =>
            {
                try
                {
                    var result = await FaxCall.RunAsync(hgwMedia.Rtp, faxes.Create(options), token);
                    log.LogInformation("着信 {Id} の FAX: {Pages} 枚、{Result}", call.Id, result.Pages, T30.Describe(result.Code));
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    log.LogWarning(ex, "着信 {Id} の FAX を受けられませんでした", call.Id);
                }
                if (!token.IsCancellationRequested) events.Writer.TryWrite((null, new MediaEnded(false)));
            }, CancellationToken.None));
        }

        try
        {
            media = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await DialAsync();
            if (!call.Emergency && phase == Phase.Ringing) _ = SignalAfterAsync(calling.RingTimeout, new RingTimedOut(), events.Writer, watch.Token);
            await foreach (var (from, e) in events.Reader.ReadAllAsync(ct))
            {
                switch (e)
                {
                    case RingTimedOut when phase == Phase.Ringing:
                        await VoicemailAsync();
                        break;
                    case Redial when phase == Phase.Ringing && forks.Count == 0:
                        await DialAsync();
                        break;
                    case MediaEnded { Fax: true } when phase is Phase.Talking or Phase.Voicemail:
                        await FaxAsync();
                        break;
                    case MediaEnded:
                        // 録り終えた・FAX を受け終えた・音を渡せなくなった
                        await HangUpAsync(hgw, ct);
                        if (callee is not null) await HangUpAsync(callee, ct);
                        return;
                    case SipEnded when from == hgw:
                        foreach (var d in forks.Keys) await HangUpAsync(d, ct);
                        return;
                    case SipReoffered r when from == hgw:
                        Reanswer(hgw, hgwMedia, r.Sdp, events.Writer, ct);
                        break;
                    case SipReoffered r when from is not null && from == callee:
                        Reanswer(callee, phoneMedia, r.Sdp, events.Writer, ct);
                        break;
                    case SipAnswered a when phase == Phase.Ringing && from is not null && phoneMedia.ApplyAnswer(a.Sdp):
                        phase = Phase.Talking;
                        callee = from;
                        var (address, extension) = forks[from];
                        phoneMedia.Address = address;
                        foreach (var d in forks.Keys.Where(d => d != from)) await HangUpAsync(d, ct);
                        forks.Clear();
                        forks[from] = (address, extension);
                        Record(call.Id, () => callLog.Answer(call.Id, extension));
                        Respond(() => hgw.AcceptAsync(answer, ct).AsTask(), null, events.Writer, ct);
                        var token = media!.Token;
                        work.Add(Task.Run(async () =>
                        {
                            // HGW から内線へは CNG を聞きながら渡す。保留にした側の相手へは保留音。どちらかが止まったら知らせる
                            var toPhone = MediaPump.RunAsync(hgwMedia.Rtp, phoneMedia.Rtp, log, token, tone, () => hgwMedia.Held);
                            var toHgw = MediaPump.RunAsync(phoneMedia.Rtp, hgwMedia.Rtp, log, token, held: () => phoneMedia.Held);
                            var first = await Task.WhenAny(toPhone, toHgw);
                            if (!token.IsCancellationRequested) events.Writer.TryWrite((null, new MediaEnded(await first == PumpEnd.Fax)));
                            // 替えるときに古い音を送らないよう、もう片方も止まるまで (media を止めるまで) 待つ
                            await Task.WhenAll(toPhone, toHgw);
                        }, CancellationToken.None));
                        break;
                    case SipAnswered when from is not null:
                        // 遅れて出た・使えない答え
                        await HangUpAsync(from, ct);
                        break;
                    case SipEnded when from is not null && from == callee:
                        // 内線が切った (FAX に替えた後は内線は居ない)
                        await HangUpAsync(hgw, ct);
                        return;
                    case SipEnded when from is not null && phase == Phase.Ringing:
                        // 終わった相手はすぐ閉じる (緊急通報の後の呼び直しで溜めない)
                        forks.Remove(from);
                        await from.DisposeAsync();
                        if (forks.Count == 0) await NobodyAsync();
                        break;
                    case SipEnded when from is null:
                        // 応答を送れなかった (ACK が来ない)
                        await HangUpAsync(hgw, ct);
                        if (callee is not null) await HangUpAsync(callee, ct);
                        return;
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) log.LogWarning(ex, "着信 {Id} が途中で失敗しました", call.Id);
            if (phase == Phase.Ringing) await RejectAsync(hgw, 503);
            else await HangUpAsync(hgw, CancellationToken.None);
            foreach (var d in forks.Keys) await HangUpAsync(d, CancellationToken.None);
        }
        finally
        {
            // 音を止め終えてから (WAV と TIFF を閉じてから) 結果を決める
            if (media is not null) await media.CancelAsync();
            await Task.WhenAll(work);
            media?.Dispose();
            await watch.CancelAsync();
            foreach (var d in forks.Keys) await d.DisposeAsync();
        }
    }

    /// <summary>通話の途中で履歴に書く。DB に書けなくても通話は続ける</summary>
    void Record(string id, Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "着信 {Id} の履歴を書けませんでした", id);
        }
    }

    /// <summary>着信が終わった。残ったファイルで結果を決めて履歴に書き、知らせる</summary>
    void Finish(Incoming call)
    {
        try
        {
            var fax = new FileInfo(Path.Combine(calling.SpoolDir, FaxFile(call.Id)));
            var voicemail = new FileInfo(Path.Combine(calling.SpoolDir, VoicemailFile(call.Id)));
            var faxed = call.Fax && fax.Exists && fax.Length > 0;
            string? outcome = null, file = null;
            if (faxed) (outcome, file) = (Outcomes.Fax, FaxFile(call.Id));
            // FAX を受けられなくても、録れた声は留守電として残す
            else if (call.Voicemail && voicemail.Exists && voicemail.Length >= MinVoicemailBytes) (outcome, file) = (Outcomes.Voicemail, VoicemailFile(call.Id));
            else if (call.Fax) outcome = Outcomes.FaxFailed;
            else if (call.Voicemail) outcome = Outcomes.Missed;
            callLog.End(call.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), outcome, file);
            if (faxed)
            {
                // 留守電の途中で FAX になったなら、録った分は CNG の音なので消す
                try
                {
                    voicemail.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            if (callLog.Get(call.Id) is { } row && Completed is { } handler) _ = NotifyAsync(handler, row);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "着信 {Id} の履歴を書けませんでした", call.Id);
        }
    }

    async Task NotifyAsync(Func<Call, Task> handler, Call row)
    {
        try
        {
            await handler(row);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "着信 {Id} の知らせに失敗しました", row.Id);
        }
    }
}
