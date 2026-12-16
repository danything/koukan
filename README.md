# koukan

家のひかり電話の PBX。ホームゲートウェイの内線として登録し、スマホの内線で受けてかけます。留守電と FAX は画面 (PWA) で見られ、届いたら通知します。

くわしくは [設計](docs/architecture.md) を見てください。

## 環境変数

| 名前 | 既定 | 中身 |
|---|---|---|
| `PUBLIC_URL` | (必須) | 外から見た URL (`https://koukan.example`)。OIDC の戻り先は `<PUBLIC_URL>/login/callback` |
| `OIDC_ISSUER` | (必須) | IdP の issuer (Entra ID は `https://login.microsoftonline.com/<テナント>/v2.0`) |
| `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET` | (必須) | IdP に登録したアプリ |
| `OIDC_ROLE` | `user` | 通すアプリのロール (ID トークンの `roles`) |
| `PORT` / `HOST` | `8080` / `0.0.0.0` | 待ち受け |
| `DB_PATH` | `data/koukan.db` | SQLite のファイル。同じフォルダの `keys/` にログインの鍵を置く |
| `ARI_URL` | (無し) | Asterisk の HTTP (`http://127.0.0.1:8088`)。無ければ着信の流れを動かさない |
| `ARI_USER` / `ARI_PASSWORD` | (`ARI_URL` があれば必須) | ARI のユーザー (`ari.conf`) |
| `ARI_APP` | `koukan` | Stasis のアプリの名前 |
| `EXTENSIONS` | `201,202,203,204` | 内線の番号 (着信で全部鳴らす。`extensions.conf` の `from-ext` と揃え、外線を許すなら `OUTBOUND_EXTENSIONS` にも足す) |
| `SIP_ADDRESS` | (`ARI_URL` があれば必須) | LAN の内線に SDP で見せる住所 (ノードの住所) |
| `SIP_EXTERNAL_ADDRESS` | (無し) | 外 (SIPIS・携帯の網) の内線に見せる住所 (HGW の静的 IP マスカレード)。IP の住所だけ |
| `SIP_SECRETS_DIR` | `/run/secrets/koukan-sip` | 内線の TLS の証明書 (`tls.crt`・`tls.key`)、クライアント証明書を出す CA (`client-ca.crt`)、内線ごとの証明書 (`cert-<内線>.crt`。指紋で引き、起動のときに読む)、パスワード (`password-<内線>`) |
| `RTP_PORTS` | `10000-10039` | RTP のポート (内線の側は HGW で開ける。Asterisk の側は同じ範囲を 127.0.0.1 で使う。Asterisk の rtp.conf と重ねない) |
| `RING_SECONDS` | `20` | 留守電に回すまで |
| `GREETING` | `sounds/vm-intro.ulaw` | 留守電の案内。8 kHz の μ-law の生のファイル (イメージに日本語の案内が入っている) |
| `VOICEMAIL_MAX_SECONDS` | `180` | 留守電の長さの上限 |
| `SPOOL_DIR` | `spool` | Asterisk の録音のフォルダ (同じ PVC)。留守電は `voicemail/`、FAX は `fax/` (送るものは `fax/out/`) |

`/healthz` はログインなしで `ok` を返します。

画面は履歴 (`/`)・留守電 (`/voicemail`、その場で聞ける)・FAX (`/fax`、PDF で開く。送った FAX も状態と並べる) と、FAX を送る (`/fax/send`、PDF か画像) です。

設定の「この端末に知らせる」をオンにすると (Web Push)、留守電と FAX が届いたときに知らせます (iPhone はホーム画面に追加すると使えます)。

## 開発

ホストには何も入れず、.NET の SDK のコンテナで組みます (wslc か docker)。

```sh
docker build --target test .   # libopus と spandsp を読むテスト
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot \
  sh -ec 'dotnet build Koukan.slnx && for p in Sip Sdp Media.Rtp; do dotnet run --project tests/Koukan.$p.Tests --no-build; done'
```

- 整形: `dotnet format Koukan.slnx` (CI は `--verify-no-changes` で確かめる)
- テストは MSTest (`tests/Koukan.*.Tests`)
- イメージ: `docker build -t koukan .` (Native AOT。警告もエラー)。main に入ると `ghcr.io/danything/koukan` に `latest` とコミットの sha で置く
- クラスタへは Helm の chart ([charts/koukan](charts/koukan/README.md))。main で chart かイメージが変わると `oci://ghcr.io/danything/charts/koukan` に出る

## ライセンス

[AGPL-3.0-or-later](LICENSE)
