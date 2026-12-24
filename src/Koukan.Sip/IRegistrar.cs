namespace Koukan.Sip;

/// <summary>
/// 内線の登録を受ける側 (REGISTER)。クライアント証明書とダイジェスト認証を確かめ、続けて失敗したクライアント証明書は締め出す
/// </summary>
public interface IRegistrar
{
    /// <summary>内線の今の連絡先 (期限の切れたものは除く)。登録が無ければ空</summary>
    IReadOnlyList<SipContact> Lookup(string extension);
}

/// <param name="Extension">内線の番号 (201 など)</param>
/// <param name="Uri">Contact の URI (INVITE の Request-URI にする)</param>
/// <param name="Peer">登録が届いたつながり (INVITE はここへ送る)</param>
/// <param name="CallId">REGISTER の Call-ID。端末はつなぎ直しても変えないので、同じ証明書の端末と SIPIS を見分けられる (RFC 3261 の 10.2)</param>
public sealed record SipContact(string Extension, string Uri, SipPeer Peer, DateTimeOffset Expires, string CallId);

/// <summary>内線の資格。Koukan (設定と秘密を持つ側) が作り、登録と INVITE の認証に使う</summary>
public interface ISipCredentials
{
    /// <summary>ダイジェスト認証のパスワード。知らない内線なら null</summary>
    string? Password(string extension);

    /// <summary>
    /// 自前の CA で確かめ済みのクライアント証明書が、どの内線のものか。どれでもなければ null。
    /// 指紋 (Thumbprint) で引き、CN では引かない (失効を見ないので、外した端末の古い証明書を止める手段はここだけ)。
    /// 登録の表のロックの中でも呼ぶので、メモリの上で引くだけにする
    /// </summary>
    string? ExtensionOf(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate);
}
