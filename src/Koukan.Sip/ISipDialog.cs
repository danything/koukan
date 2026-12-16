using System.Threading.Channels;

namespace Koukan.Sip;

/// <summary>
/// SIP の UA (トランザクションとダイアログを持つ)。通話の制御はここと <see cref="IRegistrar"/> だけを使う。
/// SDP は文字列のまま渡す (読むのは Koukan.Sdp)。HGW への登録は <see cref="SipUserAgent.Register"/>
/// </summary>
public interface ISipUserAgent
{
    /// <summary>届いた INVITE (新しい通話)。内線からのものは認証を済ませてある</summary>
    ChannelReader<ISipDialog> Incoming { get; }

    /// <summary>INVITE を送る。答えは <see cref="ISipDialog.Events"/> に来る。1xx の後は時間切れが無いので、鳴らす長さは呼ぶ側が持つ (<see cref="ISipDialog.HangUpAsync"/> で CANCEL)</summary>
    ValueTask<ISipDialog> InviteAsync(SipInvite invite, CancellationToken ct);
}

/// <param name="RequestUri">相手 (内線なら <see cref="SipContact.Uri"/>、HGW なら sip:番号@住所)</param>
/// <param name="To">送り先</param>
/// <param name="FromUser">From のユーザー (かけた人の番号)</param>
/// <param name="FromDisplayName">From の表示名。無ければ null</param>
/// <param name="Sdp">申し出</param>
/// <param name="Account">401・407 に答える資格 (HGW へ)。無ければ 401・407 は断られたものとして終える</param>
/// <param name="Route">前もって入れる Route (登録の Service-Route)。無ければ null</param>
/// <param name="Privacy">Privacy ヘッダーの値 (RFC 3323。ひかり電話の網へ 184 は id、186 は none)。無ければ付けない</param>
public sealed record SipInvite(string RequestUri, SipPeer To, string FromUser, string? FromDisplayName, string Sdp, SipAccount? Account = null, IReadOnlyList<string>? Route = null, string? Privacy = null);

/// <summary>1 つの通話の SIP の側。終わったら <see cref="Events"/> に <see cref="SipEnded"/> を出して閉じる</summary>
public interface ISipDialog : IAsyncDisposable
{
    string CallId { get; }

    /// <summary>相手。着信なら P-Asserted-Identity か From のユーザー (内線からなら認証した内線番号。非通知なら空)、発信なら <see cref="SipInvite.RequestUri"/> のユーザー</summary>
    string RemoteUser { get; }

    /// <summary>相手の表示名。非通知なら null</summary>
    string? RemoteDisplayName { get; }

    /// <summary>こちら。着信なら Request-URI のユーザー (かけた先の番号)、発信なら <see cref="SipInvite.FromUser"/></summary>
    string LocalUser { get; }

    SipPeer Peer { get; }

    /// <summary>着信: INVITE の申し出 (SDP の無い INVITE は UA が 488 で断るので、着信では null にならない)。発信: null (答えは <see cref="SipAnswered"/>)</summary>
    string? RemoteSdp { get; }

    ChannelReader<SipDialogEvent> Events { get; }

    /// <summary>着信: 180 を返す。<paramref name="sdp"/> があれば 183 と答えの SDP (早期のメディア。200 にも同じ SDP を付ける)</summary>
    ValueTask RingAsync(string? sdp, CancellationToken ct);

    /// <summary>着信: 200 と答えの SDP を返し、ACK を待つ</summary>
    ValueTask AcceptAsync(string sdp, CancellationToken ct);

    /// <summary>着信: 断る (486・603 など)</summary>
    ValueTask RejectAsync(int statusCode, CancellationToken ct) => RejectAsync(statusCode, null, ct);

    /// <summary>着信: 断る。<paramref name="warning"/> があれば Warning (RFC 3261 の 20.43。488 なら 300・302・304・305) を付ける</summary>
    ValueTask RejectAsync(int statusCode, int? warning, CancellationToken ct);

    /// <summary>re-INVITE (<see cref="SipReoffered"/>) に 200 と答えの SDP を返す</summary>
    ValueTask AnswerReofferAsync(string sdp, CancellationToken ct);

    /// <summary>re-INVITE (<see cref="SipReoffered"/>) を断る (488 など)。通話は前の SDP のまま続く</summary>
    ValueTask RejectReofferAsync(int statusCode, CancellationToken ct) => RejectReofferAsync(statusCode, null, ct);

    /// <summary>re-INVITE を断る。<paramref name="warning"/> は <see cref="RejectAsync(int, int?, CancellationToken)"/> と同じ</summary>
    ValueTask RejectReofferAsync(int statusCode, int? warning, CancellationToken ct);

    /// <summary>切る。つながる前なら CANCEL (発信) か 487 (着信)、つながった後は BYE。<see cref="SipEnded"/> はすぐ出し、相手の応答は待たない</summary>
    ValueTask HangUpAsync(CancellationToken ct);
}

public abstract record SipDialogEvent;

/// <summary>発信: 1xx (180・183)。183 なら早期のメディアの SDP (信頼できる 1xx で答えが済んだ後の 1xx では null)</summary>
public sealed record SipProvisional(int StatusCode, string? Sdp) : SipDialogEvent;

/// <summary>発信: 200 (ACK は送ってある)</summary>
/// <param name="Early">答えは信頼できる 1xx (<see cref="SipProvisional"/>) の SDP で済んでいる。<paramref name="Sdp"/> は見ない (早期の UPDATE で変わっていることがある)</param>
public sealed record SipAnswered(string Sdp, bool Early = false) : SipDialogEvent;

/// <summary>相手の re-INVITE と SDP つきの UPDATE (保留・住所の変わり。発信では、鳴らしている間の網のトーキも)。<see cref="ISipDialog.AnswerReofferAsync"/> か <see cref="ISipDialog.RejectReofferAsync"/> で答える</summary>
public sealed record SipReoffered(string Sdp) : SipDialogEvent;

/// <param name="StatusCode">断られたときの応答 (486 など)。BYE・CANCEL なら null</param>
public sealed record SipEnded(SipEndReason Reason, int? StatusCode = null) : SipDialogEvent;

public enum SipEndReason
{
    /// <summary>相手が BYE か CANCEL を送った</summary>
    RemoteHangUp,

    /// <summary>こちらが <see cref="ISipDialog.HangUpAsync"/> か <see cref="ISipDialog.RejectAsync"/> をした</summary>
    LocalHangUp,

    /// <summary>発信を相手が断った (4xx〜6xx)</summary>
    Rejected,

    /// <summary>応答が来なかった (タイマー B)、2xx への ACK が 64*T1 来なかった、つながりが切れた</summary>
    Failed,
}
