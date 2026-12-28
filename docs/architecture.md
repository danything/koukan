# 設計

家の 1 回線 (光コラボの光電話。中身は NTT のひかり電話) を受ける PBX。

## 目的

- ひかり電話の着信を、スマホの内線 (Groundwire) で受けて、かける
- 留守電と FAX は koukan の画面 (PWA) で聞いて読む。届いたら Web Push で知らせる。届いたものは文字にして画面に出す ([文字起こし](#文字起こし))
- 設定は全部 Git に置く (gitops)。画面は見るためだけにし、ログインは OIDC
- 1 回線・内線 3〜4 台の規模。業務用の機能 (キュー・会議・課金) は作らない

## ひかり電話のホームゲートウェイとの接続

段階 4 まで、外線は NTT のホームゲートウェイ (HGW) だけ。動かし始めるのは、回線が開通して HGW が来てから。

- PBX は HGW の **内線の IP 電話** として登録する。HGW が SIP の登録先で、PBX は HGW から見ると電話機の 1 台
- HGW は LAN の中からしか登録を受けない。**PBX は HGW と同じ LAN に置く**
- LAN 側は UDP の SIP と G.711 μ-law。TLS と SRTP は使えない
- FAX も G.711 のまま音声として届く前提にする (HGW の LAN 側の T.38 は当てにしない)
- HGW 側の内線番号とパスワードは HGW の画面で作り、Git には暗号化して置く (sops)

## 構成

```
HGW ──SIP/UDP・μ-law──▶ koukan (.NET) ◀──SIP/TLS・SRTP── Groundwire (iOS・Android)
                         │                                (プッシュは Acrobits の SIPIS)
                         ├ HGW の内線として登録し、着信と発信をつなぐ (Opus と μ-law の変換)
                         ├ 着信の流れ・留守電の案内と録音・FAX (spandsp)
                         ├ 留守電・FAX を受けて PWA に通知 (Web Push)
                         └ 画面 (履歴・留守電・FAX の一覧、OIDC。PWA)
```

回線から端末までは[接続の構成図](connection.md)にある。

- koukan は 1 つの Pod で `hostNetwork` にする (SIP と RTP を NAT させない)
- 録音と FAX のファイルは PVC (`SPOOL_DIR`) に置く

### 着信の流れ

1. HGW からの INVITE (送り主が `HGW_ADDRESS` のもの) を着信にする。koukan は鳴らし (180)、内線 (`EXTENSIONS`、既定 201〜204) の登録先を全部同時に呼ぶ
2. 最初に出た内線と HGW の側をつなぎ (200)、ほかの内線は取り消す
3. `RING_SECONDS` (既定 20 秒。FAX の送り手が諦める前に留守電に出る) で誰も出ないか、全部の内線が断ったら (緊急通報の後を除く。[番号](#番号))、出て留守電にする ([下](#留守電))
4. 出た後は HGW の側の届いた音をずっと FAX の CNG の聞き分けに渡す。聞き分けたら内線を切って (留守電なら止めて) spandsp で `fax/<id>.tif` に受ける
5. 着信が終わったら結果を決めて履歴 (SQLite) に書く。FAX を受けられたら FAX (留守電の途中なら録った WAV は消す)、1 秒以上の WAV があれば留守電 (FAX を受けられなかったときも)、FAX を受けられず WAV も無ければ FAX の失敗、内線とつながっていれば応答、どれでもなければ不在。koukan が止まっていた間に終わらなかった着信は、次の起動で不在 (FAX は失敗) にする

`fax/`・`fax/out/`・`voicemail/` のフォルダは koukan が起動のときに作る (空の PVC には無い)。

### 留守電

1. 着信に出て、HGW の側の RTP で案内 (`GREETING`) と「ピー」(1 kHz・0.5 秒。コードで作る) を送る
2. 送り終えてから届く音を録る。μ-law を 16 bit の PCM に直し、`voicemail/<id>.wav` (8 kHz・mono) に書く
3. 録り終えるのは、`VOICEMAIL_MAX_SECONDS`・無音 10 秒 (16 bit の値の絶対値の平均が 256 未満。その 10 秒は残さない)・`#` (telephone-event)・相手が切ったとき。終えたら着信を切り、WAV の頭に大きさを書いて閉じる

`GREETING` は 8 kHz の μ-law の生のファイル。既定はイメージに入れた `vm-intro.ulaw` (asterisk-core-sounds-ja。CC BY-SA 3.0 の表示もイメージに入れる)。

RTP は 20 ms ごとに必ず 1 枚を返す (届かなければ無音) ので、相手の RTP が止まっても長さと無音を数えられる。

### FAX を送る

1. 画面で PDF か画像を選び (1 ファイル 20 MB・50 ページまで)、宛先の番号を入れる。画像はブラウザの canvas で JPEG にして送る (サーバーは画像を読まない)
2. koukan は JPEG を 1 枚の PDF に包み (DCTDecode。描き直さない)、PDF を PDFium で 1 ページずつ絵にする (204×196 dpi、幅 1728 点、灰色。横長のページは 90° 回して縦にする)。イメージにフォントは入れないので、フォントを埋め込んでいない PDF は字が出ない。PDFium は koukan 自身を別のプロセスとして起こして動かし、壊れた PDF で落ちても、時間 (1 ページ 10 秒) を超えても、koukan は落ちない
3. しきい値 (128、固定) で白黒にし (文字がにじまない。送るのは文書が主なので、写真のためのディザは入れない)、圧縮しない TIFF を書く (幅 1728、XResolution 204、YResolution 196、ResolutionUnit inch)。符号は spandsp が相手と決めた方式で付け直す
4. 内線と同じ決まり (010 などを断る) を通して HGW へ INVITE し (60 秒で取り消す)、出たら spandsp で送る。結果 (送れた・話し中・失敗、ページ数) は履歴に残し、Web Push で知らせる
5. 宛先は 0 で始まる 10 桁か 11 桁の番号だけ受け付ける (緊急通報・内線には送らない)
6. 回線は 1 つなので、1 通ずつ送る。外線を使っている (話している・鳴らしている) 間はかけずに失敗にする。ファイルの失敗 (PDF でない・ページが多い・時間切れ) はその場で画面に返し、履歴には残さない。送った PDF は `fax/out/<id>.pdf` に残して画面から開け (消す決まりは容量が気になったら作る)、TIFF は送り終えたら消す。送っている途中で koukan が止まったものは、次の起動で失敗にする

### 文字起こし

留守電は音声認識、受けた FAX は OCR で文字にする。中身は私的なので、文字にするのに外のサービスは使わず、ノードの CPU だけで動かす。

1. 留守電か FAX を受け終えたら順番待ちに入れ、新しいものから 1 件ずつ文字にする。PDFium と同じく koukan 自身を子のプロセスとして起こし、落ちても時間 (留守電は 1 行 5 分、FAX は 1 ページ 1 分) を超えても koukan は落ちない。結果は履歴の `transcript` に書いて画面に出す。まだのものは NULL、できなかったものは空の文字列にし (落ちるものを起動のたびにやり直さない)、次の起動では、留守電と受けた FAX のうち NULL のものだけ入れ直す
2. 留守電: WAV を 16 kHz にし、sherpa-onnx の silero VAD で声の区間 (前後を 0.4 秒延ばす) に分け、Haas-ja-v1.5 の int8 で区間ごとに読み、1 区間を 1 行にする。Haas は公式の ONNX を sherpa-onnx の ONNX Runtime (4 スレッド) で直に動かし、前後の処理 (log-mel・TDT の復号・字をつなぐ・30 秒を超える区間を静かなところで切る) は [Haas-ASR](https://github.com/third-intelligence/Haas-ASR) の Python と同じ計算を自前で持つ (400 行ほど)。書き方は聞こえたとおり (verbatim)。番号らしい数の並び (「の」などで区切って 6 桁以上) は漢数字も数字にし、落ちた頭の 0 を足す (9 桁か 10 桁で 0 から始まらないもの)
3. FAX: TIFF を libtiff で開き、normal (98 dpi) は縦に 2 倍にしてから、PP-OCRv6 small の検出と認識を ONNX Runtime (4 スレッド) で動かす。前後の処理 (縮め・枠を拾う・CTC の復号・縦長の枠を回す・読む順に並べる) は自前で、400 行ほど。1 ページ目の上の端の帯 (相手の機械が刷る日時と番号) は除く
4. 留守電と受けた FAX の Web Push は、文字起こしを 30 秒まで待ち、間に合えば 1 行目 (60 字まで) を本文に付けて送る (暗号化して送るが、ロック画面には出る)。間に合わなければ文字なしで送り、2 度目は送らない

モデルはイメージの `/models` にライセンスと一緒に入れる (この層だけで 720 MB ほど。int8 の重みなので、圧縮してもあまり縮まない。版と sha256 は Dockerfile で固定)。コードだけの更新では層が変わらないので、落とし直さない。

留守電は、公開データ (ReazonSpeech の試験用 12 本と FLEURS 4 本。朗読と放送が中心) を 8 kHz・μ-law の電話の音にして測った (2026 年 12 月。12 スレッド):

| | 誤り (CER) | 固有名詞の的中 | かかる時間 (音の長さ比) | メモリ |
|---|---|---|---|---|
| Haas-ja-v1.5 int8 (決めたもの。VAD なし) | 21.0% | 70/93 | 0.037 | 1.07 GB (Python ごと) |
| ReazonSpeech k2 int8 + VAD (前のもの) | 25.6% | 72/93 | 0.044 | 0.73 GB (Python ごと) |

- 誤りは ReazonSpeech の音で 25.7% と 27.9%、FLEURS で 6.1% と 18.4%。固有名詞は k2 のほうが 2 つ多く当たった
- 電話の音で VAD を付けた Haas は測っていない。電話にしない音では、VAD の有無で差がほとんど無かった (19.3% と 19.2%)
- 前の k2 は、合成の留守電 (VOICEVOX の声を電話の音にしたもの) で 5〜7% だった。同じ音で Haas は測っていない
- 実装に本物のモデルを入れ、合成の留守電 8 本 (Windows の読み上げの声 3 つを 8 kHz・μ-law にしたもの) を読ませた。電話番号は 8 本とも合い、頭の 0 も残った。「03-1234.5678」と「.」で区切ったものが 1 つあり、後ろが 4 桁の「.」は番号の区切りとみなすようにした。聞き違いは「さくら歯科」が「桜千佳」になった 1 か所だけ。11〜21 秒の留守電が、モデルを読む時間も入れて 6〜7 秒、メモリは 0.8 GB (Ryzen 5 5600X)
- 本物の留守電は試していない
- 実装は、Haas-ASR の Python と同じ途中の値 (log-mel・復号した字の列) になることを確かめた。エンコーダの重みを仮の値にした同じ大きさのモデルで、Ryzen 5 5600X の 4 スレッドで 30 秒の区間が 1.1 秒 (1 スレッドで 2.8 秒)、159 秒の留守電が 4 秒、ほかにモデルを読むのに 5 秒、メモリは 0.9 GB
- whisper.cpp large-v3-turbo q5_0 は、30 秒の窓ごと抜けたり、同じ文を繰り返したりした (VAD を付けても残る)。合成の声の 146 秒で CER 38%・96 秒 (4 スレッド)

FAX は、合成の紙を Ryzen 5 5600X で測った (誤りは CER。PP-OCRv6 は RapidOCR で動かした):

| | 活字 fine | 活字 normal | 縦書きの枠 | 手書き風 fine | 1 ページ (4 スレッド) | メモリ |
|---|---|---|---|---|---|---|
| PP-OCRv6 small (決めたもの) | 0.3% | 3% | 6% | 1〜9% | 1.5 秒 | 0.7 GB (Python ごと) |
| Tesseract 5.5 jpn (best) | 2% | 13% | 読めない | 3〜18% | 2 秒 | 0.2 GB |

- 本番のノード (Broadwell) は 1 コアが 5600X の半分ほどとみて、3 分の留守電は 20 秒ほど (Haas の実物では測っていない)、FAX は 1 ページ 3〜4 秒ほど
- 実装 (sherpa-onnx の ONNX Runtime) で別の合成の紙を測り直した。1 ページ 1.5 秒・0.55 GB で、RapidOCR とほぼ同じ文字になった
- 本物の手書きと、相手の機械が粗く送った FAX は試していない

## 外からの接続

スマホは外からも使う。SIPIS は Acrobits のサーバー (米国) が端末の代わりに koukan に登録し、着信をプッシュで端末に知らせる ([Acrobits の説明](https://doc.acrobits.cz/sipis/overview.html))。なので HGW でポートを開ける。

- 開けるのは SIP の TLS (5061/TCP) と内線の RTP (`RTP_PORTS`、既定 10000〜10039/UDP) だけ
- IPv4 は PPPoE (HGW の静的 IP マスカレード) か固定 IP が要る。DS-Lite では開けられず、MAP-E では割り当てのポートだけ (5061 はまず入らない)
- 内線のパスワードは長いランダムにする。外線への発信は内線ごとに許す (ひな形では 4 台とも許す)
- 00・010・0570・0990 へは 184・186 付きでもかけさせない。回線の側でも国際電話を止める (国際電話の利用休止。光コラボは契約先に申し込む)
- 締め出し: ダイジェスト認証に 10 分で 5 回失敗したクライアント証明書は、1 時間受け付けない (`SipBans`。緊急通報は内線の証明書だけで通す)。住所では数えない (SIPIS や CGNAT の共有の住所を他人が締め出せないように)
- SIP の TLS の証明書はクラスタの cert-manager (Let's Encrypt) で取る。RTP は SRTP だけ受ける
- 内線の TLS はクライアント証明書 (自前の CA で内線ごとに出す) も求め、無いものはパスワードを試す前に切る。digest は残す。Groundwire へはアカウントの XML の `clientCertificates` (PEM の証明書と鍵) で入れ、SIPIS も同じ証明書でつなぐので鍵は Acrobits にも渡る ([Acrobits の説明](https://doc.acrobits.net/cloudsoftphone/account/))。.NET は `SslStream` の `ClientCertificateRequired` と、自前の CA だけを信じる `X509Chain` で足りる。Groundwire で通るかは実機で確かめる
- 画面 (PWA と Web Push) は Gateway API の HTTPRoute (HTTPS) で外に出す。iPhone はホーム画面に入れた PWA にだけ通知が届く (iOS 16.4 から)

## 番号

| 番号 | 使い道 |
|---|---|
| 201〜204 | PBX の内線 (スマホなど) |
| 0 か 1 から始まる番号 | HGW から外へ |

内線は 2 から始める。1 から始めると、110・119 などの特番とぶつかる。

緊急通報 (110・118・119。184・186 付きも) は必ず外へ通し、自動で掛け直す動きは入れない (端末設備等規則。[法律と認証](legal.md))。かけた後 30 分 (切れたときから数える) は、緊急機関からの呼び返しに出るため、着信を留守電に回さず、相手が切るまで内線を鳴らし続ける。時刻は koukan の DB (SQLite の `setting` の `emergency`) に残す (起動し直しても消えない)。

## 音声のコーデック

スマホと PBX の間は Opus、だめなら G.711 μ-law。HGW との間は G.711 μ-law なので、外線は PBX で変換する。

| コーデック | 標本化 | Groundwire | 決め手 |
|---|---|---|---|
| Opus | 8〜48 kHz | ○ | 新しい。携帯回線でも欠けに強い (FEC・PLC)。ビットレートを下げられる |
| G.722 | 16 kHz | ○ | 入れない。koukan は音を 8 kHz で回す ([作り](#作り)) ので広帯域にならず、μ-law より良いところが無い |
| G.711 μ-law | 8 kHz | ○ | HGW と同じ。変換が要らない。帯域を食う |
| AMR-WB・EVS | 16〜32 kHz | × | 携帯の VoLTE の方式。Groundwire と koukan が持たない |
| G.729・iLBC・GSM・Codec 2 | 8 kHz | ○ (G.729 は有料) | 狭帯域で、Opus より劣る |

## 置き換えの段階

- 段階 4 (今): Asterisk を外し、koukan だけで HGW と話す (段階 0〜3 で少しずつ移した)
- 段階 5: HGW を通さず、ひかり電話に直接つなぐ (ONU の先で NTT の技術的条件に合わせる)。NTT の適合検査を受ける ([下](#段階-5-ひかり電話に直接つなぐ))

段階は順に進め、それぞれ手元で通して確かめてから出す。前の段階のための設定やコードは残さない (戻すときは git revert)。段階 5 の `LINE` だけは、HGW を外すまでの例外。

### 作り

部品をプロジェクトに分け、依存は下へだけ向ける。部品の間の約束 (interface と record) はコードのコメントに書く。

| プロジェクト | 持つもの | 依る先 |
|---|---|---|
| Koukan.Codecs | 音の 1 枚 (`AudioFrame`。8 kHz・16 bit・mono・20 ms = 160 標本)、`IAudioCodec`、μ-law・Opus | なし |
| Koukan.Sdp | SDP の読み書きと申し出・答え | なし |
| Koukan.Sip | `ISipTransport` (UDP・TLS)、`SipMessage`、`IRegistrar`、`ISipUserAgent` と `ISipDialog`。SDP は文字列で渡す | なし |
| Koukan.Media.Rtp | `IRtpSession` (RTP・SRTP・揺らぎ・DTMF) | Codecs |
| Koukan.Fax | `IFaxSession`・`IFaxToneDetector` (spandsp の T.30) | Codecs |
| Koukan.Dhcp | `DhcpClient` (DHCPv4 の端末)、Linux の AF_PACKET と netlink (libc を直に呼ぶ) | なし |
| Koukan | 通話の制御 (上をつなぐ)、画面 | 全部 |

- テストは部品ごと (`tests/Koukan.*.Tests`)。libopus と spandsp を読むテスト (Codecs・Fax と、通話の音を回す Koukan) は Dockerfile の `test` の段で流す (CI は check.yml の `test`。イメージを組む `build` と並べて走らせる)

### HGW との話し方

回線が来てから確かめることは [hgw.md](hgw.md)。

- HGW へ登録する (UDP。`SIP_ADDRESS` の 5060 で待ち、HGW の住所は `HGW_ADDRESS`、内線番号は `HGW_USER`、パスワードは秘密の `hgw-password`)。401・407 にダイジェストで 1 回だけ答え、期限 (300 秒。HGW が再起動して忘れてもすぐ戻す) の半分で登録し直す。答えてもまた 401・407 が来るなど失敗したら、Retry-After があればそれ (短くても 30 秒)、無ければ 30 秒から倍にして 10 分まで待って登録し直す (32 条の 4)。HGW への INVITE と BYE も 401・407 に答え、From は `HGW_USER` にする
- UDP は `HGW_ADDRESS` からだけ受け、INVITE は Request-URI のユーザーを見ずに着信にする。相手の番号は P-Asserted-Identity から (無ければ From)。`Privacy` に id・user・header があるか From が anonymous (か anonymous.invalid) なら非通知とし、番号と名前を使わない (履歴・通知・画面・ログに残さず、内線には anonymous と見せる)
- HGW との RTP は μ-law と telephone-event の RTP/AVP。ポートは内線と同じ `RTP_PORTS` から取り、HGW から来たものだけ受ける
- 番号の決まり (内線どうし・外線を許す内線 (`OUTBOUND_EXTENSIONS`、既定は全部)・緊急通報・断る番号) は koukan の表 1 つにし、FAX を送るときも外線を許した内線として通す
- FAX は `IFaxToneDetector` で CNG を聞き、`IFaxSession` (ECM あり) で送り受けする
- HGW は TLS を持たないので、同じ LAN の機械は送り元を HGW の住所に騙れば着信や音を差し込める。LAN に知らない機械を置かないことで守る
- 着信の id は koukan が作る (Guid。ファイル名に使うので、外から来る Call-ID は使わない)
- 確かめは偽の HGW (ダイジェストを求める登録先、着信をかけ・発信を受け、spandsp で FAX を送り受けする) をテストの中に立て、本物のソケットで内線 (TLS・SRTP) までつなぐ

### 段階 5: ひかり電話に直接つなぐ

段階 4 の SIP の UA を、HGW ではなく NTT のひかり電話に登録する。適合検査に通って HGW を外すまでは `LINE` (`hgw` か `ngn`) で切り替え、外したら hgw の道を消す。ひかり電話との約束は NTT 東の技術参考資料の 2 つで、下では [資料] と [UNI] と書く。

- [資料]: [ひかり電話のインタフェース 9.2 版](https://flets.com/pdf/hikari_tel_2_1_1_9.2.pdf)
- [UNI]: [NGN の UNI 1.0 版](https://www.ntt-east.co.jp/info-st/mutial/ngn/ip_uni_1.0.pdf) の本編と別表 1。別表 1 の付属資料 A は、TTC TR-9024 の選べる作法のうち本仕様が選んだもの (網掛け)。下の「付表 ii-6 の 3」はその表と項番

段階 4 から変えること:

| 項目 | koukan | 根拠 |
|---|---|---|
| アドレス | koukan と同じイメージの `Koukan dhcp` (Pod の sidecar、root と NET_ADMIN・NET_RAW) が ONU の側の NIC で DHCPv4 をし、アドレス (寿命は期限) と option 121 の経路を netlink で付け (既定経路にしない。経路は koukan の表に入れ、受けたアドレスから出るものと、この NIC に縛ったものだけが引く。[chart](../charts/koukan/README.md#動かす前に))、値をファイル (`NGN_LEASE_FILE`) で koukan に渡す。値が変われば koukan は止まり、起こし直される。止めるときは RELEASE を送って外す。Talos はその NIC を DHCP 無しで上げるだけ (Talos の DHCP は option 55 が固定で 120・125 を求められず、57・124 も書けない)。送るもの: 55 に 1・3・120・121・125、57 に 1200、61 に 01 と MAC、124 に企業番号 210 と `07 06 MAC`。受けるもの: 120 (IPv4 の形だけ) を SIP サーバ、125 (企業番号 210) の 202 を番号・204 をドメイン。DHCPINFORM は使わない (NTT 側が捨てる)。ONU の側で DHCP をする機械は koukan だけにする (アドレスは回線に 1 つ。[UNI] 本編 B.1.3)。`NGN_ADDRESS`・`NGN_PROXY`・`NGN_NUMBER`・`NGN_DOMAIN` があれば受けた値より勝つ。`SIP_ADDRESS` は LAN の側のまま。ひかり電話へは SIP も RTP もこのアドレスから送り、SIP は SIP サーバからだけ受ける | [UNI] 本編の付属資料 B (表 B-1・B-2、B.1.2・B.1.3)、[資料] 3.3.1、Talos 1.14 の DHCPv4、公開の実装 (124・125・55 は 3 つが同じ。57 を書くのは 1 つだけ) |
| SIP の下 | UDP/IPv4 の 5060。TR-9024 に無いヘッダーとパラメータは使わない (Via に rport を付けない) | [UNI] 別表 1 の 5.1.1.2、[資料] 4.1.1 の (2)、付表 ii-2 の 14、ii-3 の 4 |
| 優先度 | SIP と、音声の RTP に DSCP 46 (最優先クラス) を付ける。m=audio は sendrecv でしか張らない (保留も音を送る) | [資料] 7.5.2〜7.5.4、[UNI] 本編 6.2 と表 6-1、別表 1 の表 5-2 |
| 登録 | Request-URI は `sip:ドメイン`、From と To は同じ `sip:番号@ドメイン`、Contact に q と transport を付けない。Supported に path、Allow を書く。期限は最初に 300 を求め、200 と 423 で NTT 側が指した値を次から求める (公開の実装では 3600)。Retry-After と 32 条の 4 は段階 4 のまま。200 の Service-Route を発信の Route にし、P-Associated-URI で番号を確かめる | 付表 ii-5 の 2〜7、ii-2 の 5、ii-3 の 2・3、[資料] 4.1.1 |
| 認証 | 資料に無く、公開の実装でも問われていない。問われたら段階 4 と同じく 1 回答える | [資料] 4.1.1、公開の実装 |
| 着信 | Request-URI が登録の Contact と違えば断る。番号と非通知は段階 4 のまま (P-Asserted-Identity と Privacy) | 付表 ii-6 の 1、[資料] 7.3.4 |
| 発信 | Request-URI と To は `sip:相手@ドメイン`、From は `sip:番号@ドメイン`、P-Preferred-Identity も `sip:番号@ドメイン` (無いと 403。公開の実装 3 つで同じ)。184 は外して `Privacy: id`、186 は外して `Privacy: none` (RFC 3323・3325 の値)、どちらも無ければ Privacy を付けない (契約に任せる) | 付表 ii-2 の 1、ii-6 の 6、[資料] 7.1.4、公開の実装 |
| 100rel・UPDATE | Supported に 100rel を書き、Allow (1xx と 2xx にも書く) に PRACK と UPDATE を足して OPTIONS を書かない。NTT 側の信頼できる 1xx には PRACK を返し、UPDATE の SDP (NTT 側のトーキ) に答える。こちらの 1xx は信頼できるものにしない | 付表 ii-6 の 3〜5・10、ii-10、[UNI] 別表 1 の 6.2 |
| セッションタイマ | 発信の INVITE に Supported: timer と Session-Expires を書く。2xx にはいつも Supported: timer を書く。届いた INVITE・re-INVITE・UPDATE に timer があれば、2xx に Session-Expires と Require: timer も付ける。refresher は受けた要求か 2xx に従う。要求に無ければ 2xx に refresher=uac (NTT 側) を書く。こちらが refresher なら半分で UPDATE を送り、相手が refresher で更新が来なければ BYE で切る | 付表 ii-6 の 8・9、ii-10 の 5・7・8、ii-8、ii-11 の 2〜4、ii-12、RFC 4028 |
| SDP | 発信は m=audio 1 本に μ-law と telephone-event、a=ptime:20。答えのペイロード型と a= 行は申し出のまま (a=ptime は申し出にあるときだけ 20 を書く。静的な型の a=rtpmap は申し出にあるときだけ書く)。受けられない申し出には Warning (300・302・304・305) を付けた 488 | 付表 ii-4 の 2・6・7、[資料] 4.2.1・7.1.1・7.1.2、[UNI] 別表 1 の 5.2.3 |
| RTP | ポートは偶数 (段階 4 の `RTP_PORTS` のまま)。張った後は送る向きに無音でも送り続ける (NTT 側が切る。秒数は資料に無く、10 秒ほどで切れたという報告が 1 つ)。RTCP は送らない (B.2.2 で NTT 側は中身を見ない。B.2.5 の監視は正しい RTCP を受けた後だけなので、送らなければ当たらない)。送り先が変われば SSRC を替える | [UNI] 別表 1 の B.1.1.6・B.1.1.9・B.1.2・B.2.2・B.2.5 |
| 保留 | 内線が保留したら、ひかり電話へは保留音 (ド・ミ・ソと無音) を送る (みなし保留)。HGW と内線どうしも同じ | [資料] 7.1.3 |
| 緊急通報 | μ-law だけでかける。184・186 の後の 110・118・119 も緊急通報。呼び返しに出る (見分ける信号は資料に無いので、緊急通報の後 30 分は全部の着信を呼び返しとして扱う。段階 4 のまま) | [資料] 7.1.5 |
| 通話中の着信 | キャッチホンは作らないので、外線を使っている間 (鳴らしている・留守電・FAX の送り受けも) の着信は 486 で断る。緊急通報の後 30 分は使っていても鳴らす | [資料] 7.3.1・7.3.3 |
| `#` で始まる番号 | 作らない (断る)。[資料] 7.3.5 は送るときの形 (置き換える文字は書いていない) で、作ることは求めていない | [資料] 7.3.5 |
| FAX | 段階 4 のまま G.711 で送り受けする。T.38 (m=image) はひかり電話が通すが求められていない | [資料] 表 4-2 |

作らないもの: reg-event、MESSAGE、映像、IPv6 の SIP。

「公開の実装」は [asterisk-ntt](https://github.com/morimoto-kenji/asterisk-ntt) と [ftth-sip](https://github.com/menhera-org/ftth-sip)・[ftth-dhcp](https://github.com/menhera-org/ftth-dhcp)。使う人が少なく保守も続くか分からないので、動きを知るのに使うだけで、コードは写さない。

#### 端末設備等規則と適合検査

固定電話端末の決まり ([32 条の 2〜8](https://laws.e-gov.go.jp/law/360M50001000031)) と、検査で見せるもの (記入要領 ([NTT 東](https://www.ntt-east.co.jp/tekigou/pdf/s_kinyu.pdf)) の試験に合わせる):

| 条・項目 | koukan | 確かめ方 |
|---|---|---|
| 32 条の 2 (呼の設定と切断) | INVITE・BYE・CANCEL | 偽のひかり電話のテスト |
| 32 条の 3 (応答の無い発信は 2 分で切る、自動の掛け直し) | 応答を自動で確かめる発信 (FAX) は 2 分以内に切る (60 秒)。自動の掛け直しは作らない | テスト |
| 32 条の 4 (登録の送り直し) | Retry-After があればそれ (短くても 30 秒)、無ければ 30 秒から倍にして 10 分まで | テスト |
| 32 条の 5 (ふくそうを知らせる) | NTT 側が断った応答の番号を内線へ返す (NTT 側の信号の形は資料に無い) | テスト |
| 32 条の 6 (緊急通報) | 外線を許していない内線からも、184・186 付きでも出す | テスト |
| 32 条の 7 (電気的条件) | 市販の NIC (技術的条件 (e31) の 13・14 条は SFP+ でつなぐ端末の条で、当たらない) | - |
| 32 条の 8 (通話でない音の送出電力。別表第五号: アナログに変えた点で平均 -3 dBm 以下) | FAX は spandsp の既定 (-14 dBm0)、DTMF は RFC 4733 (音を作らない)、保留音は -21 dBm0 ほど | 検査で測る |
| 上の表 (ひかり電話の作法) | 偽のひかり電話 (テストの中) が守らせる | テスト |

#### 回線と NTT の相談でしか決められないこと

公開の資料で決めたことは上の表に書いた。残るのは次だけ。

- NTT との相談: オープンソースや汎用の Linux でも、ソフトフォン適合検査の対象になる。残るのは、光コラボの回線で自分だけが使うときの手続き ([法律と認証](legal.md#ひかり電話に直接つなぐとき))
- 回線で見る: 124 が無くてもアドレスをもらえるか、Service-Route・Path・P-Called-Party-ID・P-Associated-URI・着信の Request-URI の実物、セッションタイマの値と refresher、NTT 側のトーキが 18x と UPDATE のどちらで来るか (両方に答える)。どれも今の作りが合わせて動くので、見てから直す
- 回線で見る: ONU の先のスイッチ (インターネットのルーターと並べる) で、スイッチが DSCP 46 を先に出すか (MAC が 2 つでも動いた例はある)
- 検査で測る: 通話でない音の送出電力

進め方: 段階 4 を HGW の内線のまま動かし、NTT に事前相談して適合検査を申し込む。合格してから HGW を外す (インターネットの側にも HGW の代わりのルーターが要る)。

## .NET の決まり

- aizuchi・noren と同じ形: `Directory.Build.props`、Native AOT (警告 0)、distroless (chiseled)、テストは MSTest (MSTest.Sdk、Microsoft.Testing.Platform)
- 画面は noren と同じく RazorSlices と最小 API (Blazor は Native AOT に対応しない)。PWA にする
- ログインは Microsoft の OpenIdConnect で Entra ID
- iPhone のホーム画面のアイコン (`apple-touch-icon.png`、180×180) は `icon.svg` の角を丸めない形を resvg (コンテナの中) で絵にしたもの。角は iOS が丸める
- 画面は全部ログインの後ろ (`/healthz` と静的ファイルを除く)。通すのは ID トークンの `roles` に `OIDC_ROLE` (既定 `user`) がある人だけ (Entra ID のアプリのロール)。通した人はクッキー (1 日、延ばさない) に持ち、鍵は DB と同じボリュームに置く。切れたら IdP へ送り直してロールを確かめるので、ロールを外せば 1 日で入れなくなる (IdP のログインが続いていれば画面は出ない)。すぐ締め出すときは `keys/` と、その人の `push_subscription` の行を消す
- 状態を変える要求 (POST など) は `PUBLIC_URL` の origin からだけ受ける
- 外から来た文字 (URL の id・SIP の Call-ID や Contact・相手の返した理由・IdP の失敗の文・例外の文・子の stderr) は `LogText.Safe` を通してからログに出す (改行と制御文字を `\uXXXX` にし、行を偽らせない)
- Web Push: VAPID の鍵は初めて使うときに作って DB に置く (環境変数にしない。DB を失えば購読も消えるので、鍵だけ残しても意味が無い)。知らせるのは留守電と FAX だけ。iPhone はホーム画面に入れた PWA で購読する。購読の送り先はブラウザが決めるので、Push のサービスの一覧で絞らない (https だけ・リダイレクトは追わない)。ログインした人はサーバーから好きな https の URL へ送らせられるが、使うのは家の者だけなので受け入れる
- 購読は、ログアウトした端末と、ログインし直してロールが無かった人の分を消す。ロールを外した人がその後 1 度も画面を開かなければ、通知は続く (すぐ止めるには上のとおり DB の行を消す)。開かない日が続いただけで止めると、家の人が留守電に気づけなくなるので、期限では止めない
- 画面のスクリプト (service worker の `sw.js` と、購読と FAX を送るフォームの `app.js`) は素の JS にする。どちらも短く、TypeScript にすると tsc を取ってきて確かめる仕組み (noren で csproj に 80 行ほど) のほうが大きい
- 履歴と留守電の間は [htmx](https://htmx.org/) が、読み込み表示を出さずに変わる所だけを入れ替える (見えているリンクは先に取る)。FAX と設定は普通に移る。番号や留守電が出るので、画面はどれもブラウザに持たせない (`Htmx.cs`)。`htmx.js` は Dockerfile が取るので、手元ではどこも普通に移る
- 画面は履歴・留守電 (その場で聞ける)・FAX (PDF で開く。送ったものも状態と並べる)・FAX を送るフォーム・設定 (この端末への通知のスイッチとログアウト)。見た目は denpa の [docs/design.md](https://github.com/danything/denpa/blob/main/docs/design.md) に合わせ、狭い画面はナビを下のタブにする。WAV と TIFF は `SPOOL_DIR` から、履歴にある着信のものだけ出す。FAX の PDF は開くたびに作る (符号を包み直すだけで軽いので、取っておかない)

## 依存

標準のライブラリと短い自前のコードで足りるものは、ライブラリを入れない。入れるときは、自前で書く場合と、同じ種類のライブラリ 4〜5 個を比べる。

| 用途 | 決めたもの | 比べたもの |
|---|---|---|
| Web Push | 自前 (VAPID の ES256 署名と aes128gcm の暗号化。どちらも .NET の暗号の API にある) | Lib.Net.Http.WebPush (MIT、2026 年 1 月が最後)・WebPush (MPL-2.0、BouncyCastle に依る)。.NET の暗号の API で同じことが書ける |
| ひかり電話の DHCP | 自前 (DHCP の読み書き・AF_PACKET・netlink を libc で。1000 行ほど) | Talos の DHCP (55 が固定で 120・125 を求められない)・BusyBox の udhcpc (GPL-2.0)・dhcpcd (BSD-2)・ISC dhclient (2022 年に保守終了)。どれもコマンドで、受けた値 (125 など) を渡すのにシェルの script が要り、distroless のイメージに入らない。.NET の DHCP の端末のライブラリは保守されているものが無い |
| FAX の PDF (受けた FAX を見る) | 自前 (TIFF の G3/G4 を圧縮したまま PDF の CCITTFaxDecode に入れる (ビットの順は直す)。絵を描き直さない) | libtiff の tiff2pdf (イメージにコマンドを足すことになる)・PdfSharp・QuestPDF・ImageSharp (どれも絵を描き直す作りで大きい) |
| PDF を絵にする (FAX を送る) | PDFium (bblanchon/pdfium-binaries の Linux 用、9 MB ほど。同梱のライセンスもイメージに入れる) を自前の P/Invoke (`LibraryImport`。使う関数は 10 個ほど) | Docnet.Core (MIT、PDFium の包み、2023 年から止まっている)・PDFtoImage (MIT、PDFium に SkiaSharp を足すので大きい)・MuPDF.NET (Artifex 公式、AGPL。SkiaSharp や ONNX Runtime まで引き込み大きい)・Ghostscript (AGPL、コマンドをイメージに足す、大きい)・pdf.js (ブラウザで描く、画面に 1.7 MB の JS が要る)。自前で PDF を描くのは重すぎる |
| 画面のテンプレート | RazorSlices | 自前 (エスケープする文字列補間)・Scriban・Fluid・HtmlTags。比べた表は 5ym/noren#199。値は既定でエスケープされ (着信の表示名は外から来る)、書き方は Blazor の Razor と同じなので、Blazor が Native AOT に対応したら (dotnet/aspnetcore#51598、.NET 12 で検討中) ほぼそのまま移せる |
| ログイン | Microsoft.AspNetCore.Authentication.OpenIdConnect | プロトコルは公式に任せる |
| 履歴・購読の保存 | Microsoft.Data.Sqlite | SQLite は .NET に入っていない。読み書きは自前 (Dapper・EF Core は使わない) |
| 留守電の音 | 自前 (HGW の側の RTP の上で、μ-law と WAV の頭 44 バイト) | NAudio.Core (MIT、★6.3k、3.3.0 は 2026 年 10 月。使うのは表 1 つと頭だけ)・SIPSorcery (追加の利用制限があり AGPL と両立しない) |
| テスト | MSTest (MSTest.Sdk) | TUnit。Microsoft が保守し、4.4 から Native AOT に対応し、同じ Microsoft.Testing.Platform で動く。配るイメージには入らない |
| SIP | 自前。UDP と TLS (`SslStream`)、メッセージの読み書き、トランザクション、ダイアログ、登録 (受ける側と HGW へする側)、ダイジェスト認証 (MD5 は .NET にある)、SDP の申し出と答え。RFC 3261 の一部だけで、3,000〜5,000 行ほど。SIPIS も普通の SIP (TLS) で登録してくる | pjproject (GPL-2.0-or-later と商用、★2.7k、2.18 は 2026 年 11 月。C で大きく、包みの pjsua2 は電話機の側で登録を受け付けない)・sofia-sip (LGPL-2.1、★360、1.13.20 は 2026 年 12 月。C でコールバックが多い)・reSIProcate (BSD 系、★800、1.15.0 は 2026 年 12 月。C++ で P/Invoke できない)・re (baresip の土台、BSD-3、★199、4.14.0 は 2026 年 12 月。C で、包む量が自前と変わらない)・drachtio-server (MIT、★340、0.9.14 は 2026 年 12 月。sofia-sip の上の別プロセスで、指図の口を自前で書く)・SIPSorcery (★2.0k、10.0.22 は 2026 年 12 月。追加の利用制限があり AGPL と両立しない)。.NET で保守されているものはほかに無い |
| RTP・SRTP | 自前。RTP の頭と、SDES (RFC 4568) の AES_CM_128_HMAC_SHA1_80 (RFC 3711。32 は扱わない)。鍵の列は `Aes.EncryptEcb`、認証は `HMACSHA1`。ROC と再送の窓も持ち、RFC 3711 の付録の値で試す。300 行ほど | libsrtp を P/Invoke (BSD-3、★1.4k、2.8.3 は 2026 年 12 月。koukan のイメージにも組んで足す)・SharpSRTP (MIT、★6、0.7.0 は 2026 年 12 月。BouncyCastle に依る)・pjmedia (pjproject の中。上と同じ)・SIPSorcery (上と同じ)。DTLS-SRTP は WebRTC 向けで、Groundwire とは SDES で足りるので作らない |
| Opus | libopus 1.6.1 (BSD-3、★3.4k、2026 年 1 月) をソースから組み、自前の P/Invoke (関数は 6 個ほど)。8 kHz で入れて出せば、G.711 との間で標本化を変えずに済む | Concentus (BSD 系、★369、2.2.3 は 2026 年 11 月。C# の移植で、元は libopus 1.1.2、速さは 4〜5 割)・OpusSharp.Core (MIT、★39、1.6.1.4 は 2026 年 6 月。組んだ .so を同梱し、版は相手任せ)・OpusDotNet (MIT、2019 年から止まっている)・FFmpeg の libavcodec (LGPL、大きい)。符号化の自前は無理 |
| G.711・DTMF | 自前 (μ-law の表はある。DTMF は RFC 4733 の telephone-event で、ひかり電話も求める ([資料](https://flets.com/pdf/hikari_tel_2_1_1_9.2.pdf) 4.2.1)) | NAudio (G.711 のためだけに足す)・spandsp の DTMF の聞き分け (音の中の DTMF 用。telephone-event で足りる) |
| 揺らぎの吸収 | 自前 (seq で並べ直し、60 ms ほど待って 20 ms ごとに出す。欠けは Opus の PLC と FEC、G.711 は無音で埋める。150 行ほど) | spandsp の playout (フレームを C の側に預けるので、.NET の配列を固定し続ける)・speexdsp の jitter buffer (BSD-3、★753、1.2.1 は 2022 年)・pjmedia の jbuf (上と同じ) |
| FAX の信号処理 (T.30、V.21・V.27ter・V.29・V.17、ECM、着信の CNG を聞き分ける) | spandsp 3.1.2 (LGPL-2.1、★221、2026 年 12 月、FreeSWITCH が保守) を自前の P/Invoke で呼ぶ (`fax_*`・`t30_*`・`modem_connect_tones_*` の 20 個ほど)。Asterisk の FAX もこれ | 自前 (spandsp の FAX の部分は C で 3 万行ほど。年単位)・t38modem (MPL-1.0 で GPL と両立しない。HylaFAX と OPAL が要る)・iaxmodem (GPL-2.0-or-later、1.3.5 は 2026 年 1 月。IAX で Asterisk が要り、中は spandsp)・HylaFAX+ (SGI の BSD 風、7.0.12 は 2026 年 11 月。FAX のサーバーで、モデムは別に要る)・商用 (Dialogic の SR140 など。AGPL のものと一緒に配れない)。.NET のものは NuGet に無い |
| 留守電の文字起こし | sherpa-onnx 2.0.4 (Apache-2.0、★16.6k、2026 年 12 月。k2-fsa が保守) の C API を自前の P/Invoke で呼び (VAD の 8 個ほど)、音声認識は中の ONNX Runtime の C API で動かす。配布物の linux-x64 の shared-no-tts-lib と linux-aarch64 の shared-cpu-lib (C API の `.so` と ONNX Runtime 1.28、圧縮で 10〜14 MB) を koukan のイメージに入れる。aarch64 は no-tts の配布物が無く、GPL-3.0 の espeak-ng が中に入るので、arm64 のイメージは配らない。モデルは Haas-ja-v1.5 の int8 (third-intelligence の公式の ONNX、Apache-2.0、2026 年 12 月、690 MB) と silero VAD (MIT、0.6 MB) | ReazonSpeech の reazonspeech-k2-v2 (Apache-2.0、170 MB。前に使っていたもの。小さいが誤りが多く、句読点が無い。上の表)・whisper.cpp 1.9.6 (MIT、★56.1k、2026 年 11 月。large-v3-turbo (MIT、574 MB) は区間が抜け、遅い。上)・kotoba-whisper v2 (Apache-2.0、★105。whisper の作りのままで、2024 年 10 月から止まっている)・faster-whisper (MIT、★27.5k、1.2.1 は 2025 年 10 月。Python で CTranslate2 が要る)・Vosk (Apache-2.0、★15.3k、2024 年 4 月から出ていない)・SenseVoice (独自の許諾。改訂がそのまま効く)・Moonshine の日本語 (非商用)・Azure と Google の音声認識 (留守電の声が外に出る)。sherpa-onnx の音声認識は、公式の Haas-ja-v1.5 の ONNX (入力と復号の作りが違う) をそのままでは読めるか確かめておらず、第三者が変換したモデルは使わない |
| FAX の文字起こし (OCR) | PP-OCRv6 small (PaddleOCR 3.7 (2026 年 6 月) から、Apache-2.0、★94.5k。RapidOCR が配る ONNX (PaddleOCR の重みを変換したもの、検出と認識で 31 MB)。日本語を含む) を、上の ONNX Runtime の C API (関数表を `delegate* unmanaged` で呼ぶ。12 個ほど) と自前の前後の処理で動かす | Tesseract 5.5.5 (Apache-2.0、★77.9k、2026 年 11 月。表は上。縦書きの枠を読めない)・RapidOCR 3.10.1 (Apache-2.0、★8.8k、2026 年 12 月。Python と OpenCV)・RapidOcrNet (Apache-2.0、★109、4.2.0 は 2026 年 9 月。SkiaSharp を引き込む)・Microsoft.ML.OnnxRuntime (MIT、1.32.0 は 2026 年 11 月。`GetDelegateForFunctionPointer` を使い Native AOT で警告が出る)・NDLOCR-Lite (CC-BY-4.0、★1.5k、2.0.0 は 2026 年 11 月。Python で、試せていない)・YomiToku (非商用)・EasyOCR (Apache-2.0、★30.2k、2024 年 9 月から出ていない)・Azure と Google の OCR (FAX の中身が外に出る)。認識のモデルを自前で作るのは無理 |

T.38 (段階 5): ひかり電話は m=image (JT-T38) を通す ([資料](https://flets.com/pdf/hikari_tel_2_1_1_9.2.pdf) 4.2.1)。spandsp は T.38 の端末も持つので、要るときに足す。

spandsp・libopus・libtiff は Dockerfile の `native` の段でソースから組み、`LibraryImport` が soname で読む。spandsp は LGPL-2.1 なので `.so` のまま読み、ソースの tar も `licenses/` に入れる (組み方とライセンスは Dockerfile)。

## 使わないもの

- FreePBX: 設定がデータベースにあり、Git に置けない
- MikoPBX: OIDC が無い。FAX は標準に無く、dialplan を手で足す
- rustpbx: 留守電が有料版 (Commerce) だけ

## 出すときにすること

クラスタには Helm の chart ([charts/koukan](../charts/koukan/README.md)、`oci://ghcr.io/danything/charts/koukan`) で出す。手順は [deploy.md](deploy.md)。

- ソースや配布物から取るもの (ライブラリ・モデル・音) の版とハッシュは Renovate が上げないので、手で上げる
