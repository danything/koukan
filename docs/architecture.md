# 設計

家の 1 回線 (光コラボの光電話。中身は NTT のひかり電話) を受ける PBX。

## 目的

- ひかり電話の着信を、スマホの内線 (Groundwire) で受けて、かける
- 留守電と FAX は koukan の画面 (PWA) で聞いて読む。届いたら Web Push で知らせる。届いたものは文字にして画面に出す ([文字起こし](#文字起こし))
- 設定は全部 Git に置く (gitops)。画面は見るためだけにし、ログインは OIDC
- 1 回線・内線 3〜4 台の規模。業務用の機能 (キュー・会議・課金) は作らない

## ひかり電話のホームゲートウェイとの接続

外線は NTT のホームゲートウェイ (HGW) だけ。NTT の網に直接はつながない。動かし始めるのは、回線が開通して HGW が来てから。

- PBX は HGW の **内線の IP 電話** として登録する。HGW が SIP の登録先で、PBX は HGW から見ると電話機の 1 台
- HGW は LAN の中からしか登録を受けない。**PBX は HGW と同じ LAN に置く**
- LAN 側は UDP の SIP と G.711 μ-law。TLS と SRTP は使えない
- FAX も G.711 のまま音声として届く前提にする (HGW の LAN 側の T.38 は当てにしない)
- HGW 側の内線番号とパスワードは HGW の画面で作り、Git には暗号化して置く (sops)

## 構成

```
HGW ──SIP/UDP・G.711──▶ Asterisk
                          │  ▲
       ARI・SIP トランク   │  │  (127.0.0.1、μ-law)
                          ▼  │
                    koukan (.NET) ◀──SIP/TLS・SRTP── Groundwire (iOS・Android)
                     │                                (プッシュは Acrobits の SIPIS)
                     ├ 内線の登録と通話 (Opus と μ-law の変換)
                     ├ 着信の流れを決める。留守電の案内と録音 (外部メディアの WebSocket)
                     ├ 留守電・FAX を受けて PWA に通知 (Web Push)
                     └ 画面 (履歴・留守電・FAX の一覧、OIDC。PWA)
```

- Asterisk と koukan は別の Pod にし、どちらも `hostNetwork` にする (SIP と RTP を NAT させない)
- 録音と FAX のファイルは同じ PVC に置く

### 着信の流れ

HGW との SIP・RTP と FAX は Asterisk が扱い、koukan は ARI で指図する。内線は koukan が持ち、Asterisk からは SIP トランクの先に見える。留守電の音 (案内と録音) は koukan が ARI の外部メディアの WebSocket で持つ。

1. HGW からの着信は dialplan の Stasis で koukan に来る。koukan は鳴らし (ring)、内線 (`EXTENSIONS`、既定 201〜204) を全部同時に呼ぶ (`PJSIP/<内線>@koukan` を originate。koukan は内線の登録先を全部呼ぶ。出たら `dial,<着信の id>` を付けて Stasis に入る)
2. 最初に出た内線と bridge でつなぎ、ほかの内線は切る
3. `RING_SECONDS` (既定 20 秒。FAX の送り手が諦める前に留守電に出る) で誰も出ないか、全部の内線が断ったら (緊急通報の後を除く。[番号](#番号))、出て留守電にする ([下](#留守電))
4. FAX は Asterisk が聞き分ける (HGW の endpoint の `fax_detect`。内線と話している間も留守電の間も効く)。聞き分けると channel は dialplan の `fax` へ移って Stasis を出るので、そこで `ReceiveFax(<録音のフォルダ>/fax/${UNIQUEID}.tif)` する。koukan は内線を切る
5. 着信の channel が無くなったら、残ったファイルで結果を決めて履歴 (SQLite) に書く。FAX の TIFF があれば FAX、1 秒以上の WAV があれば留守電、内線とつながっていれば応答、どれでもなければ不在 (内線が出てもつなぐ ARI が失敗したら、両方を切って不在にする。緊急通報の後はその内線だけ切って呼び直す)。koukan が止まっていた間に終わらなかった着信は、次の起動で不在 (FAX は失敗) にし、Stasis に残った鳴っている channel は切る

Asterisk との決まり (アプリの名前・ファイルの置き場所・FAX を送る道) は [asterisk.md](asterisk.md#koukan-とつなぐ)。

`fax/`・`fax/out/`・`voicemail/` のフォルダは koukan が起動のときに作る (空の PVC には無く、無いと FAX を受けられない)。`fax/` には Asterisk (別の uid) が書くので、作るときにグループも書けるようにする (2775。Pod の fsGroup をそろえる)。

### 留守電

1. 着信に出て、ARI の外部メディア (`POST /channels/externalMedia`) で WebSocket の channel を作る (`transport=websocket`・`encapsulation=none`・`connection_type=server`・`format=ulaw`・`transport_data=f(json)`、`data=media,<着信の id>` が Stasis の引数になる)。koukan は返事の `MEDIA_WEBSOCKET_CONNECTION_ID` で Asterisk の `/media/<id>` (ARI と同じ HTTP の口) につなぐ。その channel が Stasis に入ったら、着信と同じ bridge に入れる
2. bridge に入れ終えたら (その前に送った音は流れない)、案内 (`GREETING`) と「ピー」(1 kHz・0.5 秒。コードで作る) を送り、`{"command":"MARK_MEDIA"}` を送る。`MEDIA_MARK_PROCESSED` (流し終えた) から届く音を録る。μ-law を 16 bit の PCM に直し、`voicemail/<id>.wav` (8 kHz・mono) に書く
3. 録り終えるのは、`VOICEMAIL_MAX_SECONDS`・無音 10 秒 (μ-law を直した値の平均の大きさが 256 未満)・`#` (WebSocket の `DTMF_END`)。終えたら着信を切る。着信が Stasis を出たら (相手が切った・FAX) WebSocket の channel を切る。着信の channel が無くなったら、WAV を閉じ終える (書くのを止めて頭に大きさを書く) のを待ってから、ファイルで結果を決める
4. 外部メディアが作れない・つながらない (5 秒)・bridge に入れられないときは、両方を切る (不在)

`GREETING` は 8 kHz の μ-law の生のファイル (Asterisk の `.ulaw`)。既定はイメージに入れた `vm-intro.ulaw` (core-sounds-ja。CC BY-SA 3.0 の表示もイメージに入れる)。

Asterisk の `chan_websocket` (と、それが要る `res_websocket_client`) を使う。音の間合い (20 ms ごと) は `chan_websocket` が持つ。koukan は 160 バイト (20 ms) の倍数を 1 秒ずつのメッセージで送る (端は捨てられるので無音で埋める)。待ち行列は 20 秒ほどで、満杯で届いた音は捨てられるので、`MEDIA_XOFF` から `MEDIA_XON` までは送らない。着信と WebSocket の 2 つだけの bridge は相手の音をそのまま渡すので、相手の RTP が止まると何も届かず、長さも無音も数えられない。なので koukan は時計でも切る (案内の長さ + 2 秒 + `VOICEMAIL_MAX_SECONDS`)。

RTP と音の扱い:

| 方法 | 決め手 |
|---|---|
| 外部メディアの WebSocket (`chan_websocket`) と自前 (μ-law の表と WAV の頭、50 行ほど) | 決めたもの。`ClientWebSocket` は ARI で使っている。間合いと揺らぎは Asterisk がする。koukan はポートを開けない |
| 外部メディアの RTP (`chan_rtp`) と自前 | RTP の頭・20 ms ごとに送る時計・届く順の入れ替わりを自前で持つ。UDP のポートを決めて開ける |
| AudioSocket (`chan_audiosocket`) | Asterisk から koukan へつなぐので koukan が TCP で待つ。PCM だけで、送る間合いは koukan が持つ |
| SIPSorcery (★2.0k) | 追加の利用制限があり AGPL と両立しない (依存の SIP の行と同じ) |
| NAudio.Core (MIT、★6.3k、3.3.0 は 2026 年 10 月) | G.711 と WAV を書く部品はあるが、使うのは表 1 つと頭 44 バイトだけ |
| GroovyG711 (LGPL-3.0、2018 年から止まっている)・Asterisk.Sdk.VoiceAi.AudioSocket (MIT、2026 年 5 月が最後、ソースの置き場が見えない) | 止まっている・中が確かめられない |

### FAX を送る

1. 画面で PDF か画像を選び (1 ファイル 20 MB・50 ページまで)、宛先の番号を入れる。画像はブラウザの canvas で JPEG にして送る (サーバーは画像を読まない)
2. koukan は JPEG を 1 枚の PDF に包み (DCTDecode。描き直さない)、PDF を PDFium で 1 ページずつ絵にする (204×196 dpi、幅 1728 点、灰色。横長のページは 90° 回して縦にする)。イメージにフォントは入れないので、フォントを埋め込んでいない PDF は字が出ない。PDFium は koukan 自身を別のプロセスとして起こして動かし、壊れた PDF で落ちても、時間 (1 ページ 10 秒) を超えても、koukan は落ちない
3. しきい値 (128、固定) で白黒にし (文字がにじまない。送るのは文書が主なので、写真のためのディザは入れない)、圧縮しない TIFF を書く (幅 1728、XResolution 204、YResolution 196、ResolutionUnit inch)。符号は spandsp が相手と決めた方式で付け直す
4. ARI で `Local/<番号>@from-ext` へ発信し、内線と同じ決まり (010 などを断る) を通して、つながったら `SendFAX` する ([asterisk.md](asterisk.md#koukan-とつなぐ))。結果 (送れた・話し中・失敗、ページ数) は履歴に残し、Web Push で知らせる
5. 宛先は 0 で始まる 10 桁か 11 桁の番号だけ受け付ける (緊急通報・内線には送らない)
6. 回線は 1 つなので、1 通ずつ送る。ファイルの失敗 (PDF でない・ページが多い・時間切れ) はその場で画面に返し、履歴には残さない。送った PDF は `fax/out/<id>.pdf` に残して画面から開け (消す決まりは容量が気になったら作る)、TIFF は送り終えたら消す。送っている途中で koukan が止まったものは、次の起動で失敗にする

### 文字起こし

留守電は音声認識、受けた FAX は OCR で文字にする。中身は私的なので、文字にするのに外のサービスは使わず、ノードの CPU だけで動かす。

1. 留守電か FAX を受け終えたら順番待ちに入れ、新しいものから 1 件ずつ文字にする。PDFium と同じく koukan 自身を子のプロセスとして起こし、落ちても時間 (5 分。FAX は 1 ページ 1 分) を超えても koukan は落ちない。結果は履歴の `transcript` に書いて画面に出す。まだのものは NULL、できなかったものは空の文字列にし (落ちるものを起動のたびにやり直さない)、次の起動では、留守電と受けた FAX のうち NULL のものだけ入れ直す
2. 留守電: WAV を sherpa-onnx の silero VAD で声の区間 (前後を 0.4 秒延ばす) に分け、ReazonSpeech の k2 (zipformer) で区間ごとに読み、1 区間を 1 行にする。区間の前後には 0.9 秒の無音を足す (足さないと k2 が頭の数秒をまとめて落とすことがある)。スレッドは 1 つ (4 つにしても速くならなかった)。番号らしい漢数字の並び (「の」などで区切って 6 桁以上) は数字にし、落ちた頭の 0 を足す (9 桁か 10 桁で 0 から始まらないもの)
3. FAX: TIFF を libtiff で開き、normal (98 dpi) は縦に 2 倍にしてから、PP-OCRv6 small の検出と認識を ONNX Runtime (4 スレッド) で動かす。前後の処理 (縮め・枠を拾う・CTC の復号・縦長の枠を回す・読む順に並べる) は自前で、400 行ほど。1 ページ目の上の端の帯 (相手の機械が刷る日時と番号) は除く
4. 留守電と受けた FAX の Web Push は、文字起こしを 30 秒まで待ち、間に合えば 1 行目 (60 字まで) を本文に付けて送る (暗号化して送るが、ロック画面には出る)。間に合わなければ文字なしで送り、2 度目は送らない

モデルは koukan のイメージに入れず、取ってくるコードも持たない。`ghcr.io/danything/koukan-models` (`models/Dockerfile`、このリポジトリの CI で組む。中身はモデルとライセンスのファイルだけで 200 MB ほど。版と sha256 は Dockerfile で固定) を、chart が Pod に image volume (読むだけ。Kubernetes 1.35 から既定で使える) で `/models` に付ける。digest は koukan と同じく chart.yml が出すときに書く。values で外せる。`/models` が無いときは文字起こしをせず、順番待ちにも入れず、Push も待たない (NULL のまま残り、付けた後の起動で入れ直す)。

合成の音と紙で測った (VOICEVOX の声を 300〜3400 Hz・μ-law にしたもの。手書き風のフォントで書いた紙と縦書きの枠のある紙もある。Ryzen 5 5600X。CER は句読点と空白を除き、数字の書き方の違いを揃えた値。OCR は RapidOCR (Python) で、下の依存の表の ONNX を動かして測った):

| | 留守電 63 秒 (雑音あり) | 留守電 146 秒 (男声) | かかった時間 (146 秒) | メモリ |
|---|---|---|---|---|
| ReazonSpeech k2 int8 + VAD (決めたもの) | 6% | 7% | 5 秒 (1 スレッド) | 0.4 GB |
| whisper.cpp large-v3-turbo q5_0 + VAD | 18% | 38% | 96 秒 (4 スレッド) | 0.85 GB |

| | 活字 fine | 活字 normal | 縦書きの枠 | 手書き風 fine | 1 ページ (4 スレッド) | メモリ |
|---|---|---|---|---|---|---|
| PP-OCRv6 small (決めたもの) | 0.3% | 3% | 6% | 1〜9% | 1.5 秒 | 0.7 GB (Python ごと) |
| Tesseract 5.5 jpn (best) | 2% | 13% | 読めない | 3〜18% | 2 秒 | 0.2 GB |

- whisper は 30 秒の窓ごと抜けたり、同じ文を繰り返したりした (VAD を付けても残る)。k2 は区間ごとに読むので、まとめて抜けることはない。ただし k2 は高い作り声 (ずんだもん) の 17 秒で 36% と、whisper (8%) より悪い。電話番号は桁をまとめて書き (「四十六」など)、頭の 0 が落ちる (上の 2. で直す)
- 本番のノード (Broadwell) は 1 コアが 5600X の半分ほどとみて、3 分の留守電は 15 秒ほど、FAX は 1 ページ 3〜4 秒ほど
- 実装 (sherpa-onnx の ONNX Runtime) で別の合成の音と紙を測り直した。留守電は 35 秒と 82 秒で 5%、4〜6 秒・0.7 GB。FAX は 1 ページ 1.5 秒・0.55 GB で、RapidOCR とほぼ同じ文字になった
- 本物の手書きと、相手の機械が粗く送った FAX は試していない

## 外からの接続

スマホは外からも使う。SIPIS は Acrobits のサーバー (米国) が端末の代わりに koukan に登録し、着信をプッシュで端末に知らせる ([Acrobits の説明](https://doc.acrobits.cz/sipis/overview.html))。なので HGW でポートを開ける。

- 開けるのは SIP の TLS (5061/TCP) と内線の RTP (`RTP_PORTS`、既定 10000〜10039/UDP) だけ
- IPv4 は PPPoE (HGW の静的 IP マスカレード) か固定 IP が要る。DS-Lite では開けられず、MAP-E では割り当てのポートだけ (5061 はまず入らない)
- PBX の内線のパスワードは長いランダムにし、外線への発信は内線ごとに許す (家の電話なので、ひな形では 4 台とも許す。守りは、回線の側で国際電話を止めること (国際電話の利用休止の申し込み。光コラボは契約先へ)、長いパスワード、010・0570・0990 を 184・186 付きも断ること)。締め出し: ダイジェスト認証に 10 分で 5 回失敗したクライアント証明書は、1 時間受け付けない (`SipBans`。緊急通報は内線の証明書だけで通す)。住所では数えない (SIPIS や CGNAT の共有の住所を他人が締め出せないように)
- SIP の TLS の証明書はクラスタの cert-manager (Let's Encrypt) で取る。RTP は SRTP だけ受ける
- 内線の TLS はクライアント証明書 (自前の CA で内線ごとに出す) も求め、無いものはパスワードを試す前に切る。digest は残す。Groundwire へはアカウントの XML の `clientCertificates` (PEM の証明書と鍵) で入れ、SIPIS も同じ証明書でつなぐので鍵は Acrobits にも渡る ([Acrobits の説明](https://doc.acrobits.net/cloudsoftphone/account/))。.NET は `SslStream` の `ClientCertificateRequired` と、自前の CA だけを信じる `X509Chain` で足りる。Groundwire で通るかは実機で確かめる
- 画面 (PWA と Web Push) は Gateway API の HTTPRoute (HTTPS) で外に出す。iPhone はホーム画面に入れた PWA にだけ通知が届く (iOS 16.4 から)

## 番号

| 番号 | 使い道 |
|---|---|
| 201〜204 | PBX の内線 (スマホなど) |
| 0 か 1 から始まる番号 | HGW から外へ |

内線は 2 から始める。1 から始めると、110・119 などの特番とぶつかる。

緊急通報 (110・118・119。184・186 付きも) は必ず外へ通し、自動で掛け直す動きは入れない (端末設備等規則。[法律と認証](legal.md))。かけた後 30 分 (切れたときから数える) は、緊急機関からの呼び返しに出るため、着信を留守電に回さず、相手が切るまで内線を鳴らし続ける。時刻は dialplan が AstDB の `koukan/emergency` に残し、`Stasis(koukan,incoming,emergency=1)` で koukan に伝える (Asterisk を起動し直すと消える)。

## 音声のコーデック

スマホと PBX の間は Opus、だめなら G.711 μ-law。HGW との間は G.711 μ-law なので、外線は PBX で変換する。

| コーデック | 標本化 | Groundwire | 決め手 |
|---|---|---|---|
| Opus | 8〜48 kHz | ○ | 新しい。携帯の網でも欠けに強い (FEC・PLC)。ビットレートを下げられる |
| G.722 | 16 kHz | ○ | 入れない。koukan は音を 8 kHz で回す (段階 3〜4 の作り) ので広帯域にならず、μ-law より良いところが無い |
| G.711 μ-law | 8 kHz | ○ | HGW と同じ。変換が要らない。帯域を食う |
| AMR-WB・EVS | 16〜32 kHz | × | 携帯の VoLTE の方式。Groundwire と koukan が持たない |
| G.729・iLBC・GSM・Codec 2 | 8 kHz | ○ (G.729 は有料) | 狭帯域で、Opus より劣る |

## 置き換えの段階

| 段階 | Asterisk | koukan (.NET) |
|---|---|---|
| 0 | 全部。dialplan も留守電も FAX も設定ファイルで書く | なし |
| 1 | SIP・RTP・FAX | ARI で着信の流れを決める。画面、OIDC、Web Push |
| 2 | SIP・RTP・FAX | 留守電の音 (ARI の外部メディアの WebSocket で受けて送る)。案内、録音 ([上](#留守電)) |
| 3 (今) | HGW との接続と FAX | 内線 (TLS・SRTP、登録の受け付け) |
| 4 | なし | HGW との接続。FAX は spandsp を P/Invoke で呼ぶ |
| 5 | なし | HGW を通さず、ひかり電話に直接つなぐ (ONU の先で NTT の技術的条件に合わせる)。NTT の適合検査を受ける ([下](#段階-5-ひかり電話に直接つなぐ)) |

段階は順に進め、それぞれ手元で通して確かめてから出す。前の段階のための設定やコードは残さない (戻すときは git revert)。

### 段階 3〜4 の作り

部品をプロジェクトに分け、依存は下へだけ向ける。部品の間の約束 (interface と record) はコードのコメントに書く。

| プロジェクト | 持つもの | 依る先 |
|---|---|---|
| Koukan.Codecs | 音の 1 枚 (`AudioFrame`。8 kHz・16 bit・mono・20 ms = 160 標本)、`IAudioCodec`、μ-law・Opus | なし |
| Koukan.Sdp | SDP の読み書きと申し出・答え | なし |
| Koukan.Sip | `ISipTransport` (UDP・TLS)、`SipMessage`、`IRegistrar`、`ISipUserAgent` と `ISipDialog`。SDP は文字列で渡す | なし |
| Koukan.Media.Rtp | `IRtpSession` (RTP・SRTP・揺らぎ・DTMF) | Codecs |
| Koukan.Fax | `IFaxSession`・`IFaxToneDetector` (spandsp の T.30) | Codecs |
| Koukan | 通話の制御 (上をつなぐ)、ARI、画面 | 全部 |

- テストは部品ごと (`tests/Koukan.*.Tests`)。libopus と spandsp を読むテスト (Codecs・Fax と、通話の音を回す Koukan) は Dockerfile の `test` の段で流す (CI は check.yml の `build`)

段階 3 の Asterisk とのつなぎ: localhost の SIP トランク ([asterisk.md](asterisk.md#koukan-とつなぐ))。Asterisk の着信の流れと留守電を変えずに済み、トランクの SIP は段階 4 で HGW に向けるものと同じコードになる (ARI の外部メディアで渡すと、内線ごとに WebSocket と間合いの扱いが要る)。

### 段階 4 の作り

Asterisk が今していることを koukan に移し、Asterisk に関わるもの (設定・イメージ・CI・chart・ARI のコード・asterisk.md と、README とこの設計の記述) を全部消す。asterisk.md の「開通してから確かめること」は koukan の言葉 (ログ・SQLite・環境変数) に直して docs/hgw.md に移す。

- HGW へ登録する (UDP。`SIP_ADDRESS` の 5060 で待ち、HGW の住所は `HGW_ADDRESS`、内線番号は `HGW_USER`、パスワードは秘密の `hgw-password`)。401・407 にダイジェストで 1 回だけ答え、期限の半分で登録し直す。答えてもまた 401・407 が来るなど失敗したら Retry-After か、30 秒から倍にして 10 分までの待ち時間の後に登録し直す (32 条の 4)。HGW への INVITE も 401・407 に答え、From は `HGW_USER` にする
- UDP は `HGW_ADDRESS` からだけ受け、INVITE は Request-URI のユーザーを見ずに着信にする。相手の番号は P-Asserted-Identity から (無ければ From)
- HGW との RTP は μ-law と telephone-event の RTP/AVP。ポートは内線と同じ `RTP_PORTS` から取り、HGW から来たものだけ受ける
- dialplan の決まり (内線どうし・外線を許す内線 (`OUTBOUND_EXTENSIONS`、既定は全部)・緊急通報・断る番号) は koukan の表 1 つにし、FAX を送るときも外線を許した内線として通す。緊急通報をかけたときと切れたときの時刻は SQLite に残す
- 留守電は HGW の側の RTP で案内と「ピー」を送り、届いた音を WAV に録る
- FAX は HGW の側の届いた音を、出た後はずっと `IFaxToneDetector` に渡し、CNG を聞いたら内線を切って (留守電なら止めて) `IFaxSession` (ECM あり) で受ける。送るときは HGW へ INVITE し (60 秒で CANCEL)、出たら `IFaxSession` で送る
- 着信の id は koukan が作る (Guid。ファイル名に使うので、外から来る Call-ID は使わない)
- 確かめは偽の HGW (ダイジェストを求める登録先、着信をかけ・発信を受け、spandsp で FAX を送り受けする) をテストの中に立て、本物のソケットで内線 (TLS・SRTP) までつなぐ

### 段階 5: ひかり電話に直接つなぐ

段階 4 で koukan が持つ SIP の UA を、HGW ではなく NTT の網に登録する。網との約束は NTT 東の技術参考資料 ([ひかり電話のインタフェース 9.2 版](https://flets.com/pdf/hikari_tel_2_1_1_9.2.pdf)、[NGN の UNI 1.0 版](https://www.ntt-east.co.jp/info-st/mutial/ngn/ip_uni_1.0.pdf)) にある。

- ONU の Ethernet に直接つなぐ。SIP は IPv4。住所・経路・SIP サーバは DHCPv4 で受ける (SIP サーバは option 120)
- 1 つの番号に登録できる住所は 1 つ。HGW と並べては使えない
- 音声は G.711 μ-law (20 ms) を必ず入れる。緊急通報は G.711 だけでかける。184・186 の後の 110・118・119 も緊急通報として扱う。切った後の緊急機関からの呼び返しに出られるようにする
- 対応しない SDP の着信には、Warning を付けた 488 を返す。保留は保留音を流す。ひかり電話の通信は優先して送り、優先度の印 (DSCP。値は UNI の表 6-1) を付ける

資料に細かく書いていない作法 (SIP は UDP、DHCP のベンダーのオプションで番号とドメインを受ける、REGISTER に認証が無い、Via に rport を付けない、発信の Route は REGISTER の応答の Path と Service-Route から作る) は、公開の実装 ([asterisk-ntt](https://github.com/morimoto-kenji/asterisk-ntt)・[ftth-sip](https://github.com/menhera-org/ftth-sip) など) で知った。どれも使う人が少なく保守も続くか分からないので、動きを知るのに使うだけで、コードは写さない。

端末設備等規則の固定電話端末の決まり ([32 条の 2〜8](https://laws.e-gov.go.jp/law/360M50001000031)) と koukan:

| 条 | 求めること | koukan |
|---|---|---|
| 32 条の 2 | 呼の設定と切断のメッセージを送る | SIP の INVITE・BYE・CANCEL |
| 32 条の 3 | 相手の応答を自動で確かめる発信は、応答が無ければ 2 分以内に切る。自動の掛け直しは、15 回を超えるなら 3 分に 2 回まで | FAX は 60 秒呼んで切る。掛け直しは作らない |
| 32 条の 4 | 登録できなかったら、網が指す待ち時間 (Retry-After) か、決めた待ち時間の後に登録し直す | 段階 4 の SIP で作る |
| 32 条の 5 | ふくそうの信号を受けたら、使う人に知らせる | 内線に断りの応答を返して知らせる |
| 32 条の 6 | 緊急通報をかけられる | 外線を許していない内線からも出す |
| 32 条の 7・8 | 電気的条件と、通話でない音 (FAX の信号など) の送出電力 | 市販の NIC を使う。送出電力は測る |

進め方:

1. 段階 3・4 を HGW の内線のまま動かす
2. NTT に事前相談し、適合検査を申し込む ([法律と認証](legal.md#ひかり電話に直接つなぐとき))。合格してから HGW を外す。インターネットの側も、HGW の代わりのルーターが要る
3. 回線でしか確かめられないこと: HGW 以外の機械にも DHCP が番号を返すか、REGISTER と INVITE の実物、ふくそうの信号 (記入要領の例では Warning 399) と緊急の呼び返しの見分け方

## Asterisk のイメージ

`asterisk/Dockerfile` で Asterisk をソースから組み、`ghcr.io/danything/koukan-asterisk` に置く。設定は `asterisk/config/` で、家ごとの値とパスワードは Git の外 (`/run/secrets/koukan/`) から `#include` で読む。使い方は [asterisk.md](asterisk.md)。

- 入れるモジュールは要るものだけ (pjsip・μ-law・FAX・ARI と外部メディアの WebSocket)。留守電 (app_voicemail) と音のファイルは入れない (留守電は koukan)。chan_sip は無い
- spandsp もソースから組む (Debian のものは古い)
- `/licenses` にライセンスの表示と、GPL・LGPL のもの (Asterisk・pjproject・spandsp・Debian の jbigkit と libxcrypt) のソースを入れる
- 実行の土台は `gcr.io/distroless/cc-debian13` (nonroot)。組む側の Debian 13 と glibc が同じなので、ldd で拾った共有ライブラリをそのまま写せる。Ubuntu の chiseled は .NET 用の版 (runtime-deps) はあるが、C の汎用の土台は自分で切り出すことになる

## .NET の決まり

- aizuchi・noren と同じ形: `Directory.Build.props`、Native AOT (警告 0)、distroless (chiseled)、テストは MSTest (MSTest.Sdk、Microsoft.Testing.Platform)
- 画面は noren と同じく RazorSlices と最小 API (Blazor は Native AOT に対応しない)。PWA にする
- ログインは Microsoft の OpenIdConnect で Entra ID
- iPhone のホーム画面のアイコン (`apple-touch-icon.png`、180×180) は `icon.svg` の角を丸めない形を resvg (コンテナの中) で絵にしたもの。角は iOS が丸める
- 画面は全部ログインの後ろ (`/healthz` と静的ファイルを除く)。通すのは ID トークンの `roles` に `OIDC_ROLE` (既定 `user`) がある人だけ (Entra ID のアプリのロール)。通した人はクッキー (30 日、使うたびに延びる) に持ち、鍵は DB と同じボリュームに置く。ロールを外してもクッキーが切れるまでは入れる (すぐ締め出すときは `keys/` を消す)
- 状態を変える要求 (POST など) は `PUBLIC_URL` の origin からだけ受ける
- Web Push: VAPID の鍵は初めて使うときに作って DB に置く (環境変数にしない。DB を失えば購読も消えるので、鍵だけ残しても意味が無い)。知らせるのは留守電と FAX だけ。iPhone はホーム画面に入れた PWA で購読する。購読の送り先はブラウザが決めるので、Push のサービスの一覧で絞らない (https だけ・リダイレクトは追わない)。ログインした人はサーバーから好きな https の URL へ送らせられるが、使うのは家の者だけなので受け入れる
- 画面のスクリプト (service worker の `sw.js` と、購読と FAX を送るフォームの `app.js`) は素の JS にする。2 つで 120 行ほどで、TypeScript にすると tsc を取ってきて確かめる仕組み (noren で csproj に 80 行ほど) のほうが大きい
- 画面は履歴・留守電 (その場で聞ける)・FAX (PDF で開く。送ったものも状態と並べる)・FAX を送るフォーム・設定 (この端末への通知のスイッチとログアウト)。見た目は denpa の [docs/design.md](https://github.com/danything/denpa/blob/main/docs/design.md) に合わせ、狭い画面はナビを下のタブにする。WAV と TIFF は `SPOOL_DIR` から、履歴にある着信のものだけ出す。FAX の PDF は開くたびに作る (符号を包み直すだけで軽いので、取っておかない)

## 依存

標準のライブラリと短い自前のコードで足りるものは、ライブラリを入れない。入れるときは、自前で書く場合と、同じ種類のライブラリ 4〜5 個を比べる。

| 用途 | 決めたもの | 比べたもの |
|---|---|---|
| ARI (Asterisk の REST と WebSocket) | 自前 (`HttpClient`・`ClientWebSocket`・System.Text.Json のソース生成) | AsterNET.ARI (MIT、NuGet の最後は 2018 年、Native AOT に対応しない)・AsterNET (MIT、AMI だけ、2023 年から止まっている)・Sufficit.Asterisk.* (AMI と FastAGI だけ)。使う API は 10 個ほど |
| Web Push | 自前 (VAPID の ES256 署名と aes128gcm の暗号化。どちらも .NET の暗号の API にある) | Lib.Net.Http.WebPush (MIT、2026 年 1 月が最後)・WebPush (MPL-2.0、BouncyCastle に依る)。.NET の暗号の API で同じことが書ける |
| FAX の PDF (受けた FAX を見る) | 自前 (TIFF の G3/G4 を圧縮したまま PDF の CCITTFaxDecode に入れる (ビットの順は直す)。絵を描き直さない) | libtiff の tiff2pdf (イメージにコマンドを足すことになる)・PdfSharp・QuestPDF・ImageSharp (どれも絵を描き直す作りで大きい) |
| PDF を絵にする (FAX を送る) | PDFium (bblanchon/pdfium-binaries の Linux 用、9 MB ほど。同梱のライセンスもイメージに入れる) を自前の P/Invoke (`LibraryImport`。使う関数は 10 個ほど) | Docnet.Core (MIT、PDFium の包み、2023 年から止まっている)・PDFtoImage (MIT、PDFium に SkiaSharp を足すので大きい)・MuPDF.NET (Artifex 公式、AGPL。SkiaSharp や ONNX Runtime まで引き込み大きい)・Ghostscript (AGPL、コマンドをイメージに足す、大きい)・pdf.js (ブラウザで描く、画面に 1.7 MB の JS が要る)。自前で PDF を描くのは重すぎる |
| 画面のテンプレート | RazorSlices | 自前 (エスケープする文字列補間)・Scriban・Fluid・HtmlTags。比べた表は 5ym/noren#199。値は既定でエスケープされ (着信の表示名は外から来る)、書き方は Blazor の Razor と同じなので、Blazor が Native AOT に対応したら (dotnet/aspnetcore#51598、.NET 12 で検討中) ほぼそのまま移せる |
| ログイン | Microsoft.AspNetCore.Authentication.OpenIdConnect | プロトコルは公式に任せる |
| 履歴・購読の保存 | Microsoft.Data.Sqlite | SQLite は .NET に入っていない。読み書きは自前 (Dapper・EF Core は使わない) |
| 留守電の音 | 自前 (外部メディアの WebSocket、μ-law と WAV) | 外部メディアの RTP・AudioSocket・SIPSorcery・NAudio・GroovyG711。比べた表は[留守電](#留守電) |
| テスト | MSTest (MSTest.Sdk) | TUnit。Microsoft が保守し、4.4 から Native AOT に対応し、同じ Microsoft.Testing.Platform で動く。配るイメージには入らない |
| SIP (段階 3〜4) | 自前。UDP と TLS (`SslStream`)、メッセージの読み書き、トランザクション、ダイアログ、登録 (受ける側と HGW へする側)、ダイジェスト認証 (MD5 は .NET にある)、SDP の申し出と答え。RFC 3261 の一部だけで、3,000〜5,000 行ほど。SIPIS も普通の SIP (TLS) で登録してくる | pjproject (GPL-2.0-or-later と商用、★2.7k、2.18 は 2026 年 11 月。C で大きく、包みの pjsua2 は電話機の側で登録を受け付けない)・sofia-sip (LGPL-2.1、★360、1.13.20 は 2026 年 12 月。C でコールバックが多い)・reSIProcate (BSD 系、★800、1.15.0 は 2026 年 12 月。C++ で P/Invoke できない)・re (baresip の土台、BSD-3、★199、4.14.0 は 2026 年 12 月。C で、包む量が自前と変わらない)・drachtio-server (MIT、★340、0.9.14 は 2026 年 12 月。sofia-sip の上の別プロセスで、指図の口を自前で書く)・SIPSorcery (★2.0k、10.0.22 は 2026 年 12 月。追加の利用制限があり AGPL と両立しない)。.NET で保守されているものはほかに無い |
| RTP・SRTP (段階 3) | 自前。RTP の頭と、SDES (RFC 4568) の AES_CM_128_HMAC_SHA1_80 (RFC 3711。32 は扱わない)。鍵の列は `Aes.EncryptEcb`、認証は `HMACSHA1`。ROC と再送の窓も持ち、RFC 3711 の付録の値で試す。300 行ほど | libsrtp を P/Invoke (BSD-3、★1.4k、2.8.3 は 2026 年 12 月。koukan のイメージにも組んで足す)・SharpSRTP (MIT、★6、0.7.0 は 2026 年 12 月。BouncyCastle に依る)・pjmedia (pjproject の中。上と同じ)・SIPSorcery (上と同じ)。DTLS-SRTP は WebRTC 向けで、Groundwire とは SDES で足りるので作らない |
| Opus (段階 3) | libopus 1.6.1 (BSD-3、★3.4k、2026 年 1 月) をソースから組み、自前の P/Invoke (関数は 6 個ほど)。8 kHz で入れて出せば、G.711 との間で標本化を変えずに済む | Concentus (BSD 系、★369、2.2.3 は 2026 年 11 月。C# の移植で、元は libopus 1.1.2、速さは 4〜5 割)・OpusSharp.Core (MIT、★39、1.6.1.4 は 2026 年 6 月。組んだ .so を同梱し、版は相手任せ)・OpusDotNet (MIT、2019 年から止まっている)・FFmpeg の libavcodec (LGPL、大きい)。符号化の自前は無理 |
| G.711・DTMF (段階 3) | 自前 (μ-law の表はある。DTMF は RFC 4733 の telephone-event で、ひかり電話も求める ([資料](https://flets.com/pdf/hikari_tel_2_1_1_9.2.pdf) 4.2.1)) | NAudio (G.711 のためだけに足す)・spandsp の DTMF の聞き分け (音の中の DTMF 用。telephone-event で足りる) |
| 揺らぎの吸収 (段階 3) | 自前 (seq で並べ直し、60 ms ほど待って 20 ms ごとに出す。欠けは Opus の PLC と FEC、G.711 は無音で埋める。150 行ほど) | spandsp の playout (フレームを C の側に預けるので、.NET の配列を固定し続ける)・speexdsp の jitter buffer (BSD-3、★753、1.2.1 は 2022 年)・pjmedia の jbuf (上と同じ) |
| FAX の信号処理 (段階 4。T.30、V.21・V.27ter・V.29・V.17、ECM、着信の CNG を聞き分ける) | spandsp 3.1.2 (LGPL-2.1、★221、2026 年 12 月、FreeSWITCH が保守) を自前の P/Invoke で呼ぶ (`fax_*`・`t30_*`・`modem_connect_tones_*` の 20 個ほど)。今の Asterisk の FAX もこれ | 自前 (spandsp の FAX の部分は C で 3 万行ほど。年単位)・t38modem (MPL-1.0 で GPL と両立しない。HylaFAX と OPAL が要る)・iaxmodem (GPL-2.0-or-later、1.3.5 は 2026 年 1 月。IAX で Asterisk が要り、中は spandsp)・HylaFAX+ (SGI の BSD 風、7.0.12 は 2026 年 11 月。FAX のサーバーで、モデムは別に要る)・商用 (Dialogic の SR140 など。AGPL のものと一緒に配れない)。.NET のものは NuGet に無い |
| 留守電の文字起こし | sherpa-onnx 2.0.4 (Apache-2.0、★16.6k、2026 年 12 月。k2-fsa が保守) の C API を自前の P/Invoke で呼ぶ (認識と VAD の 15 個ほど)。配布物の linux-x64 の shared-no-tts-lib と linux-aarch64 の shared-cpu-lib (C API の `.so` と ONNX Runtime 1.28、圧縮で 10〜14 MB) を koukan のイメージに入れる。モデルは ReazonSpeech の reazonspeech-k2-v2 の int8 (Apache-2.0、170 MB) と silero VAD (MIT、0.6 MB) | whisper.cpp 1.9.6 (MIT、★56.1k、2026 年 11 月。large-v3-turbo (MIT、574 MB) は区間が抜け、遅い。上の表)・kotoba-whisper v2 (Apache-2.0、★105。whisper の作りのままで、2024 年 10 月から止まっている)・faster-whisper (MIT、★27.5k、1.2.1 は 2025 年 10 月。Python で CTranslate2 が要る)・Vosk (Apache-2.0、★15.3k、2024 年 4 月から出ていない)・SenseVoice (独自の許諾。改訂がそのまま効く)・Moonshine の日本語 (非商用)・Azure と Google の音声認識 (留守電の声が外に出る)。自前は ONNX Runtime の上に特徴量と復号を書くことになり、sherpa-onnx の C API と同じものを持つだけ |
| FAX の文字起こし (OCR) | PP-OCRv6 small (PaddleOCR 3.7 (2026 年 6 月) から、Apache-2.0、★94.5k。RapidOCR が配る ONNX (PaddleOCR の重みを変換したもの、検出と認識で 31 MB)。日本語を含む) を、上の ONNX Runtime の C API (関数表を `delegate* unmanaged` で呼ぶ。12 個ほど) と自前の前後の処理で動かす | Tesseract 5.5.5 (Apache-2.0、★77.9k、2026 年 11 月。表は上。縦書きの枠を読めない)・RapidOCR 3.10.1 (Apache-2.0、★8.8k、2026 年 12 月。Python と OpenCV)・RapidOcrNet (Apache-2.0、★109、4.2.0 は 2026 年 9 月。SkiaSharp を引き込む)・Microsoft.ML.OnnxRuntime (MIT、1.32.0 は 2026 年 11 月。`GetDelegateForFunctionPointer` を使い Native AOT で警告が出る)・NDLOCR-Lite (CC-BY-4.0、★1.5k、2.0.0 は 2026 年 11 月。Python で、試せていない)・YomiToku (非商用)・EasyOCR (Apache-2.0、★30.2k、2024 年 9 月から出ていない)・Azure と Google の OCR (FAX の中身が外に出る)。認識のモデルを自前で作るのは無理 |

T.38 (段階 5): ひかり電話の網は m=image (JT-T38) を通す ([資料](https://flets.com/pdf/hikari_tel_2_1_1_9.2.pdf) 4.2.1)。spandsp は T.38 の端末も持つので、要るときに足す。

spandsp (段階 4 の FAX 用で、今は読まない)・libopus と、spandsp と OCR が使う libtiff は koukan の Dockerfile の `native` の段 (sdk の resolute) でソースから組み、`.so` と、ldd で拾った libjpeg を実行のイメージの multiarch の場所に写す (Asterisk の `collect.sh` と同じやり方。build と実行が同じ Ubuntu なので glibc がそろう)。libtiff は FAX の CCITT だけを使うので、ほかの圧縮 (GPL の jbigkit などを引く) は外して組む。`LibraryImport` は soname (`libopus.so.0`・`libspandsp.so.4`・`libtiff.so.6`) で読み、無ければ落ちる (ほかの実装に切り替える道は持たない)。spandsp は LGPL-2.1 なので、`.so` のまま動的に読み (差し替えられる)、COPYING とソースの tar (5 MB) を `licenses/spandsp/` に入れる (LGPL-2.1 の 6 条)。libopus・libtiff・libjpeg は著作権の表示を `licenses/` に入れる。sherpa-onnx は組まずに配布物を版と sha256 で固定して取り、PDFium と同じくアプリの隣に置く。中の ONNX Runtime とあわせて著作権の表示を `licenses/` に入れる。

## 使わないもの

- FreePBX: 設定がデータベースにあり、Git に置けない
- MikoPBX: OIDC が無い。FAX は標準に無く、dialplan を手で足す
- rustpbx: 留守電が有料版 (Commerce) だけ

## 出すときにすること

クラスタには Helm の chart ([charts/koukan](../charts/koukan/README.md)、`oci://ghcr.io/danything/charts/koukan`) で出す。

- Entra ID のアプリの登録と、アプリのロール `user` (koukan の `OIDC_ROLE`) は、クラスタに出すときに gitops の Pulumi で作り、使う人に割り当てる
- ソースや配布物から取るもの (ライブラリ・モデル・音) の版とハッシュは Renovate が上げないので、手で上げる
