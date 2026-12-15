namespace Koukan.Sip;

/// <summary>
/// 内線の登録を受ける側 (REGISTER)。クライアント証明書とダイジェスト認証を確かめ、続けて失敗した住所は締め出す
/// </summary>
public interface IRegistrar
{
    /// <summary>内線の今の連絡先 (期限の切れたものは除く)。登録が無ければ空</summary>
    IReadOnlyList<SipContact> Lookup(string extension);
}

/// <param name="Extension">内線の番号 (201 など)</param>
/// <param name="Uri">Contact の URI (INVITE の Request-URI にする)</param>
/// <param name="Peer">登録が届いたつながり (INVITE はここへ送る)</param>
public sealed record SipContact(string Extension, string Uri, SipPeer Peer, DateTimeOffset Expires);
