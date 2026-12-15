# 設計

家の 1 回線 (光コラボの光電話。中身は NTT のひかり電話) を受ける PBX。最初は Asterisk に全部任せ、.NET の自前の実装に少しずつ置き換える。

## 目的

- ひかり電話の着信を、スマホの内線 (Groundwire) で受けて、かける
- 留守電と FAX は koukan の画面 (PWA) で聞いて読む。届いたら Web Push で知らせる
- 設定は全部 Git に置く (gitops)。画面は見るためだけにし、ログインは OIDC
- 1 回線・内線 3〜4 台の規模。業務用の機能 (キュー・会議・課金) は作らない

## ひかり電話のホームゲートウェイとの接続

外線は NTT のホームゲートウェイ (HGW) だけ。NTT の網に直接はつながない。動かし始めるのは、回線が開通して HGW が来てから。

- PBX は HGW の **内線の IP 電話** として登録する。HGW が SIP の登録先で、PBX は HGW から見ると電話機の 1 台
- HGW は LAN の中からしか登録を受けない。**PBX は HGW と同じ LAN に置く**
- LAN 側は UDP の SIP と G.711 μ-law。TLS と SRTP は使えない
- FAX も G.711 のまま音声として届く前提にする (HGW の LAN 側の T.38 は当てにしない)
- 内線番号とパスワードは HGW の画面で作り、Git には暗号化して置く (sops)

## 構成 (段階 1〜2)

```
HGW ──SIP/UDP・G.711──▶ Asterisk ◀──SIP/TLS・SRTP── Groundwire (iOS・Android)
                          │  ▲                        (プッシュは Acrobits の SIPIS)
                     ARI  │  │
                          ▼  │
                    koukan (.NET)
                     ├ 着信の流れを決める
                     ├ 留守電・FAX を受けて PWA に通知 (Web Push)
                     └ 画面 (履歴・留守電・FAX の一覧、OIDC。PWA)
```

- Asterisk と koukan は別の Pod にし、どちらも `hostNetwork` にする (SIP と RTP を NAT させない)
- 録音と FAX のファイルは同じ PVC に置く
- 置くのは、クラスタのノードを HGW と同じ LAN に移してから

## 外からの接続

スマホは外からも使い、SIPIS は Acrobits のサーバーから PBX に登録する。なので HGW でポートを開ける。

- 開けるのは SIP の TLS (5061/TCP) と RTP (UDP、内線の台数に見合う狭い範囲) だけ。UDP の 5060 は開けない
- ポートを開けるには、回線の IPv4 がポートを開けられる形 (PPPoE など) であること。IPv4 over IPv6 の方式では、使えるポートが限られる
- 内線のパスワードは長いランダムにし、外線への発信は内線ごとに許す

## 番号

| 番号 | 使い道 |
|---|---|
| 201〜204 | スマホなどの内線 |
| 700 | 留守電を聞く |
| 0 から始まる番号・110・118・119 など | HGW から外へ |

内線は 2 から始める。1 から始めると、110・119 などの特番とぶつかる。

## 置き換えの段階

| 段階 | Asterisk | koukan (.NET) |
|---|---|---|
| 0 | 全部。dialplan も留守電も FAX も設定ファイルで書く | なし |
| 1 | SIP・RTP・FAX | ARI で着信の流れを決める。画面、OIDC、Web Push |
| 2 | SIP・RTP・FAX | 音声 (ARI の外部メディアで RTP を受ける)。案内、録音 |
| 3 | HGW との接続と FAX | 内線 (TLS・SRTP、登録の受け付け) |
| 4 | なし | HGW との接続。FAX は spandsp を P/Invoke で呼ぶ |

各段階は、前の段階で毎日使えてから始める。戻せるように、段階ごとに Asterisk の設定を残す。

## .NET の決まり

- aizuchi と同じ形: `Directory.Build.props`、Native AOT、distroless (chiseled)、テストは TUnit
- 画面は noren と同じ Blazor の静的 SSR。ログインは Microsoft の OpenIdConnect で Entra ID
- 画面は PWA にし、通知は Web Push (VAPID) で自前で送る。メールは使わない
- ARI のクライアントは自前で書く (`HttpClient` と `ClientWebSocket`)。既存の .NET の ARI クライアント (AsterNET.ARI) は 2020 年から更新が無い
- SIP と RTP のライブラリは段階 3 で決める。SIPSorcery は追加の利用制限があり AGPL と両立しないので使わない
- 依存を足すときは、候補を 4〜5 個比べてから

## 使わないもの

- FreePBX: 設定がデータベースにあり、Git に置けない
- MikoPBX: OIDC が無い。FAX は標準に無く、dialplan を手で足す
- rustpbx: 留守電が有料版 (Commerce) だけ
