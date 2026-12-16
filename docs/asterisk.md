# Asterisk

HGW との SIP・RTP と FAX を受け持つ。外線の着信は koukan (ARI の Stasis) に渡し、koukan が居なければ断る (603)。内線 (TLS・SRTP・登録) は koukan が持ち、Asterisk とは localhost の SIP トランクでつなぐ。内線からの発信・緊急通報・FAX を受ける・送るは dialplan。

## 置き場所

| パス | 中身 |
|---|---|
| `asterisk/Dockerfile` | Asterisk をソースから組むイメージ (`ghcr.io/danything/koukan-asterisk`) |
| `asterisk/config/` | 設定。イメージの `/etc/asterisk` に入る (手元では読み取り専用で重ねて試せる) |
| `asterisk/config/secrets.example/` | 家ごとの値とパスワードの例。本物はコンテナの `/run/secrets/koukan/` に置く (Git に入れない) |
| `asterisk/compose.yml` | docker compose で試すとき |

家ごとの値 (`/run/secrets/koukan/`):

| ファイル | 中身 |
|---|---|
| `pjsip.conf` | HGW の住所と内線番号とパスワード |
| `ari.conf` | koukan が使う ARI のパスワード |

`pjsip.conf`・`ari.conf` は無いとその設定ごと読まない (パスワードが空の登録を作らないため)。

## 留守電と FAX のファイル

どちらも `/var/spool/asterisk` (koukan と共有するボリューム) に置く。

- 留守電: koukan が `recording/voicemail/<着信の id>.wav` に録る (Asterisk は書かない)
- FAX: `recording/fax/<channel の id>.tif` (koukan と決めた名前)。受け終わると `FAX <状態> <枚数>` をログに出す。送るものは koukan が `recording/fax/out/` に置く
- `recording/fax/` が無いと FAX を受けられない。イメージには作ってあるが、空の PVC を重ねるときは先に作る

## koukan とつなぐ

- 内線へは localhost の SIP トランク (`pjsip.conf` の `koukan`。UDP・μ-law・認証なし、`127.0.0.1:5070` からだけ受ける)。ARI は内線を `PJSIP/<内線>@koukan` で呼び、内線からの発信は `from-koukan` に来る。外線を許す内線は `extensions.conf` の `OUTBOUND_EXTENSIONS`
- 内線へは localhost の SIP トランク (`pjsip.conf` の `koukan`。UDP・μ-law・認証なし、`127.0.0.1:5070` からだけ受ける)。ARI は内線を `PJSIP/<内線>@koukan` で呼び、内線からの発信は `from-koukan` に来る。外線を許す内線は `extensions.conf` の `OUTBOUND_EXTENSIONS`
- HGW からの着信は `Stasis(koukan,incoming,emergency=0|1)` に入る (緊急通報の後 30 分 (`EMERGENCY_SECONDS`) は 1。koukan は留守電に回さず鳴らし続ける)。FAX を聞き分けると、Stasis の中 (内線と話している間・留守電の間) でも `fax` へ移って同じ名前で受ける
- koukan の `SPOOL_DIR` は Asterisk の `/var/spool/asterisk/recording` (同じボリューム)。`ARI_URL` は `http://127.0.0.1:8088`、`ARI_USER` は `koukan`、`ARI_PASSWORD` は秘密の `ari.conf` と同じ値 (Asterisk の設定は環境変数を読めないので、同じ値をファイルと環境変数の両方に置く)
- FAX を送るとき、koukan は ARI で `Local/<番号>@from-ext` を `app=koukan` で呼ぶ。channel の変数 `KOUKAN_OUTBOUND=yes` は Local の両側に写るので、`from-ext` を通る `;2` の側も内線と同じ決まり (010・0570・0990 は 184・186 付きも断る) で外へ出る。相手が出て Stasis に入った `;1` の側を koukan が `sendfax` へ continue し、`SendFAX` が `recording/fax/out/<KOUKAN_FAX>.tif` を送る
- 送った結果は、res_fax が `;1` の channel の変数 (`FAXSTATUS`・`FAXPAGES`・`FAXSTATUSSTRING`) に書く。originate した app は Stasis を出た後もその channel のイベントを受けるので、koukan は ChannelVarset で最後の値を覚え、ChannelDestroyed で決める。相手が出なかったときは ChannelDestroyed の cause (17 は話し中、21 は断られた) で分かる。送れたかは `FAXSTATUS` (`SUCCESS`) で見て、送れなかった理由は `FAXSTATUSSTRING` を残す
- 留守電の案内と録音は koukan が ARI の外部メディア (`chan_websocket`) で持つ。koukan は ARI と同じ HTTP の口の `/media/<id>` につなぐ。Asterisk のイメージに案内の音のファイルは入れない

## 手元で動かす (wslc)

wslc は compose を持たないので、同じことをコマンドで書く。`asterisk/` で動かす。

```sh
wslc build -t koukan-asterisk:dev .
cp -r config/secrets.example secrets       # 値は例のままでも起動はする
wslc network create --subnet 10.231.7.0/24 koukan-asterisk
MSYS_NO_PATHCONV=1 wslc run -d --name koukan-asterisk --network koukan-asterisk --ip 10.231.7.10 --cap-drop ALL \
  -v "$(pwd -W)/config:/etc/asterisk:ro" -v "$(pwd -W)/secrets:/run/secrets/koukan:ro" koukan-asterisk:dev
wslc exec koukan-asterisk asterisk -rx "module show"
wslc exec koukan-asterisk asterisk -rx "pjsip show endpoints"
```

モジュールと設定を読めるかは `DOCKER=wslc MSYS_NO_PATHCONV=1 sh smoke-test.sh koukan-asterisk:dev "$(pwd -W)/config" "$(pwd -W)/config/secrets.example"` でも確かめられる (CI と同じ)。

## HGW で開けるポート

外 (SIPIS とスマホ) から koukan へ。HGW の静的 IP マスカレードでノードの住所に向ける ([設計](architecture.md#外からの接続))。

| ポート | 使い道 |
|---|---|
| 5061/TCP | SIP の TLS (koukan) |
| 10000〜10039/UDP | 内線の RTP (SRTP)。koukan の `RTP_PORTS` |

Asterisk の 5060/UDP (HGW とトランク) と RTP (`config/rtp.conf` の 20000〜20039) は LAN の中だけで、外へは開けない。ARI (8088) は localhost だけで待つ。

## 開通してから確かめること

回線が開通して HGW が来るまで、HGW との間は試せない。来たら順に確かめる。

- [ ] HGW の画面で内線 (IP 電話) を作り、番号とパスワードを `pjsip.conf` (秘密) に書く
- [ ] `pjsip show registrations` で HGW に登録できている
- [ ] HGW が送る INVITE の宛先 (Request-URI) が `koukan` か。違えば `from-hgw` の書き方を直す
- [ ] 外から家の番号にかけると 201〜204 が鳴る。出て話せる (μ-law と Opus の変換)
- [ ] 20 秒出ないと留守電になる (koukan の案内が聞こえる)。`recording/voicemail/` に wav が残り、画面で聞ける
- [ ] 留守電は `#` か 10 秒の無音で録り終えて切れる
- [ ] 緊急通報の後は留守電にならず鳴り続ける (本当にはかけず、`database put koukan emergency <今の UNIX 時刻>` で試し、`database del koukan emergency` で戻す)
- [ ] 内線から 0 で始まる番号と 1 で始まる番号 (117 など) にかけられる。相手に家の番号が出る
- [ ] 010・0570・0990 は 184・186 を付けても断られる。外線を許していない内線 (`extensions.conf` の `OUTBOUND_EXTENSIONS` から外す) からは 0 で始まる番号が断られる。110・118・119 (184・186 付きも) は許していなくても HGW へ出る (dialplan で見るだけ。本当にはかけない)
- [ ] FAX を受けられる。留守電の案内の途中で CNG を聞いて `recording/fax/` に tif が残り、枚数が合う。spandsp の TIFF は白が 0 (PhotometricInterpretation = WhiteIsZero) なので、koukan の PDF で白黒が逆になっていないかを目で見る
- [ ] 本物の留守電・手書きの FAX・相手の機械が粗く (normal で) 送った FAX が、画面で読める文字になる (手元では合成の音と紙だけで確かめた)
- [ ] 内線が出た後に FAX の音 (CNG) が来ても受けられる。内線は切れ、`recording/fax/` に tif が残る
- [ ] koukan の画面から FAX を送れる。相手の FAX 機に全部のページが届き、履歴が「送った」と枚数になる。話し中の番号へは「話し中」になる (手元では偽の HGW (ReceiveFAX をする 2 台目の Asterisk) へ送れることまで確かめた)
- [ ] (段階 3 でポートを開けてから) 外 (携帯の網) の Groundwire から SIPIS 経由で登録でき、着信のプッシュが届く。音が両方向に出る
- [ ] SRTP の無い呼び (Groundwire の設定で SRTP を切る) は断られる
- [ ] 間違ったパスワードの登録が koukan のログに出て、続けると締め出される
