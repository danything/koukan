# koukan

家のひかり電話の PBX。ホームゲートウェイの内線として登録し、スマホの内線で受けてかけます。留守電と FAX は画面 (PWA) で見られ、届いたら通知します。

くわしくは [設計](docs/architecture.md) と [接続の構成図](docs/connection.md) を、HGW とつなぐときは [HGW](docs/hgw.md) を、クラスタに出すときは [出すときの手順](docs/deploy.md) を、要る機械と配布物の署名の確かめ方は [動かす条件](docs/requirements.md) を見てください。[ソフトフォン適合検査に足りないもの](docs/conformity.md) と、[版ごとの利用者数の数え方](docs/usage-report.md) (まだ設計だけ) もあります。

## 環境変数

| 名前 | 既定 | 中身 |
|---|---|---|
| `PUBLIC_URL` | (必須) | 外から見た URL (`https://koukan.example`)。OIDC の戻り先は `<PUBLIC_URL>/login/callback` |
| `OIDC_ISSUER` | (必須) | IdP の issuer (Entra ID は `https://login.microsoftonline.com/<テナント>/v2.0`) |
| `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET` | (必須) | IdP に登録したアプリ |
| `OIDC_ROLE` | `user` | 通すアプリのロール (ID トークンの `roles`) |
| `PORT` / `HOST` | `8080` / `0.0.0.0` | 待ち受け |
| `DB_PATH` | `data/koukan.db` | SQLite のファイル。同じフォルダの `keys/` にログインの鍵を置く |
| `HGW_ADDRESS` | (無し) | HGW の住所 (IP)。無ければ (`LINE=hgw` のとき) 通話を動かさない (画面だけ)。UDP の SIP はこの住所からだけ受ける |
| `HGW_USER` | (`LINE=hgw` で `HGW_ADDRESS` があれば必須) | HGW に登録する内線の番号 (HGW の内線の設定のユーザー)。パスワードは `SIP_SECRETS_DIR` の `hgw-password` |
| `LINE` | `hgw` | 外線の形。`ngn` はひかり電話に直接つなぐ (段階 5。適合検査の前に本物の回線につながない)。そのときは `HGW_ADDRESS`・`HGW_USER` は要らず、下の 4 つが要る |
| `NGN_LEASE_FILE` | (`Koukan dhcp` なら必須) | `LINE=ngn` で、ひかり電話から DHCP で受けた値 (下の 4 つ) を読むファイル。`Koukan dhcp` が書く。できるまで待って起き、変われば止まる |
| `NGN_ADDRESS` / `NGN_PROXY` / `NGN_NUMBER` / `NGN_DOMAIN` | (`LINE=ngn` なら、`NGN_LEASE_FILE` に無ければ必須) | ONU の側の自分の IP・ひかり電話の SIP サーバの IP (DHCP の option 120)・契約の番号・SIP のドメイン。あれば `NGN_LEASE_FILE` の値より勝つ |
| `NGN_INTERFACE` | (`Koukan dhcp` なら必須) | `Koukan dhcp` が DHCP をする ONU の側の NIC のカーネルの名前 (Talos の別名は使えない) |
| `EXTENSIONS` | `201,202,203,204` | 内線の番号 (2〜9 から始まる数字。着信で全部鳴らす) |
| `OUTBOUND_EXTENSIONS` | (`EXTENSIONS` と同じ) | 外へかけられる内線。空にするとどの内線も外へかけられない。緊急通報はどの内線からもかけられる |
| `SIP_ADDRESS` | (`HGW_ADDRESS` があるか `LINE=ngn` なら必須) | ノードの LAN の住所。HGW の SIP を UDP の 5060 で待ち、LAN の内線と HGW に SDP で見せる |
| `SIP_EXTERNAL_ADDRESS` | (無し) | 外 (SIPIS・携帯回線) の内線に見せるアドレス (HGW の静的 IP マスカレード)。IP アドレスだけ |
| `SIP_SECRETS_DIR` | `/run/secrets/koukan-sip` | 証明書・鍵・パスワードのファイルの置き場。中身は [chart の README](charts/koukan/README.md) の Secret の表の `koukan-sip` と `koukan-sip-tls` |
| `RTP_PORTS` | `10000-10039` | RTP のポート (1 つの通話で内線の側と HGW の側の 2 つ。内線の側は HGW で開ける) |
| `RING_SECONDS` | `20` | 留守電に回すまで |
| `GREETING` | `sounds/vm-intro.ulaw` | 留守電の案内。8 kHz の μ-law の生のファイル (イメージに日本語の案内が入っている) |
| `VOICEMAIL_MAX_SECONDS` | `180` | 留守電の長さの上限 (3600 まで) |
| `SPOOL_DIR` | `data/spool` | 留守電 (`voicemail/`) と FAX (`fax/`、送るものは `fax/out/`) のフォルダ |

`/healthz` はログインなしで `ok` を返します。

画面は履歴 (`/`)・留守電 (`/voicemail`、その場で聞ける)・FAX (`/fax`、PDF で開く。送った FAX も状態と並べる) と、FAX を送る (`/fax/send`、PDF か画像) です。

設定の「この端末に知らせる」をオンにすると (Web Push)、留守電と FAX が届いたときに知らせます (iPhone はホーム画面に追加すると使えます)。

## 開発

ホストには何も入れず、.NET の SDK のコンテナで組みます (wslc か docker)。

```sh
docker build --target test .   # libopus と spandsp を読むテスト
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot \
  sh -ec 'dotnet build Koukan.slnx && for p in Sip Sdp Media.Rtp Dhcp; do dotnet run --project tests/Koukan.$p.Tests --no-build; done'
```

- 整形: `dotnet format Koukan.slnx` (CI は `--verify-no-changes` で確かめる)
- テストは MSTest (`tests/Koukan.*.Tests`)
- イメージ: `docker build -t koukan .` (Native AOT。警告もエラー)。main に入ると `ghcr.io/danything/koukan` に `latest` とコミットの sha で置く
- クラスタへは Helm の chart ([charts/koukan](charts/koukan/README.md))。main で chart かイメージが変わると `oci://ghcr.io/danything/charts/koukan` に出る

## ライセンス

[AGPL-3.0-or-later](LICENSE)
