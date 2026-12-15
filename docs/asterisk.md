# Asterisk (段階 0)

段階 0 は Asterisk だけで動く。koukan (.NET) が無くても、着信・留守電・FAX・発信ができる。

## 置き場所

| パス | 中身 |
|---|---|
| `asterisk/Dockerfile` | Asterisk をソースから組むイメージ (`ghcr.io/danything/koukan-asterisk`) |
| `asterisk/config/` | 設定。コンテナの `/etc/asterisk` に読み取り専用で置く |
| `asterisk/config/secrets.example/` | 家ごとの値とパスワードの例。本物はコンテナの `/run/secrets/koukan/` に置く (Git に入れない) |
| `asterisk/compose.yml` | docker compose で試すとき |

家ごとの値 (`/run/secrets/koukan/`):

| ファイル | 中身 |
|---|---|
| `pjsip.conf` | HGW の住所と内線番号とパスワード、外から見た住所、LAN の範囲、内線 201〜204 のパスワード |
| `ari.conf`・`manager.conf` | koukan が使う ARI と AMI のパスワード |
| `tls/tls.crt`・`tls/tls.key` | SIP の TLS の証明書 (クラスタでは cert-manager) |

`pjsip.conf`・`ari.conf`・`manager.conf` は無いとその設定ごと読まない (パスワードが空の内線を作らないため)。

## 留守電と FAX のファイル

どちらも `/var/spool/asterisk` (koukan と共有するボリューム) に置く。メールは送らない。

- 留守電: `voicemail/koukan/200/INBOX/msgNNNN.wav` と `msgNNNN.txt` (相手の番号と時刻)。家で 1 つの箱 (200)。段階 1 からは koukan が `recording/voicemail/` に録る
- FAX: `recording/fax/<channel の id>.tif` (段階 1 の koukan と同じ名前)。受け終わると `FAX <状態> <枚数>` をログに出す。送るものは koukan が `recording/fax/out/` に置く
- `recording/fax/` が無いと FAX を受けられない。イメージには作ってあるが、空の PVC を重ねるときは先に作る

## 着信の流れ (段階 0)

内線 201〜204 を 20 秒鳴らし、誰も出なければ留守電が出る (電話に出るまで相手に料金はかからない)。緊急通報の後 30 分 (`EMERGENCY_SECONDS`) は留守電に回さず、相手が切るまで鳴らし続ける (出るまで FAX も受けない)。FAX の送り手は留守電の案内の間も CNG を出し続けるので、それを聞き分けて FAX を受ける。`extensions.conf` の `KOUKAN_STASIS` を 1 にすると、着信を koukan に渡す (段階 1)。

留守電の案内は、700 で入って 0 → 1 で録り直せる。

## koukan (段階 1) とつなぐ

- `extensions.conf` の `KOUKAN_STASIS` を 1 にすると、HGW からの着信は `Stasis(koukan,incoming)` に入る。FAX を聞き分けると、Stasis の中でも `fax` へ移って同じ名前で受ける
- koukan の `SPOOL_DIR` は Asterisk の `/var/spool/asterisk/recording` (同じボリューム)。`ARI_URL` は `http://127.0.0.1:8088`、`ARI_USER` は `koukan`、`ARI_PASSWORD` は秘密の `ari.conf` と同じ値 (Asterisk の設定は環境変数を読めないので、同じ Secret からファイルと環境変数の両方に出す)
- FAX を送るとき (段階 1)、koukan は ARI で `Local/<番号>@from-ext` を `app=koukan` で呼ぶ。channel の変数 `KOUKAN_OUTBOUND=yes` は Local の両側に写るので、`from-ext` を通る `;2` の側も内線と同じ決まり (010・0570・0990 は 184・186 付きも断る) で外へ出る。相手が出て Stasis に入った `;1` の側を koukan が `sendfax` へ continue し、`SendFAX` が `recording/fax/out/<KOUKAN_FAX>.tif` を送る
- 送った結果は、res_fax が `;1` の channel の変数 (`FAXSTATUS`・`FAXPAGES`・`FAXERROR`) に書く。originate した app は Stasis を出た後もその channel のイベントを受けるので、koukan は ChannelVarset で最後の値を覚え、ChannelDestroyed で決める。相手が出なかったときは ChannelDestroyed の cause (17 は話し中、21 は断られた) で分かる。`FAXERROR` は送れたときも `HANGUP` になることがあるので、送れたかは `FAXSTATUS` (`SUCCESS`) で見る
- 留守電の案内 (koukan の `GREETING`、既定 `sound:vm-intro`) は、イメージに入れた日本語の案内 (Asterisk の core-sounds-ja、CC BY-SA 3.0) から鳴る。HGW の endpoint の言葉が `ja` なので、`vm-intro` は日本語になる

## 手元で動かす (wslc)

wslc は compose を持たないので、同じことをコマンドで書く。`asterisk/` で動かす。

```sh
wslc build -t koukan-asterisk:dev .
cp -r config/secrets.example secrets       # 値は例のままでも起動はする
mkdir -p secrets/tls
MSYS_NO_PATHCONV=1 wslc run --rm -v "$(pwd -W)/secrets/tls:/out" debian:trixie-slim sh -c \
  'apt-get update -qq && apt-get install -y -qq openssl >/dev/null && openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 30 -subj /CN=localhost -keyout /out/tls.key -out /out/tls.crt && chmod 644 /out/tls.key'
wslc network create --subnet 10.231.7.0/24 koukan-asterisk
MSYS_NO_PATHCONV=1 wslc run -d --name koukan-asterisk --network koukan-asterisk --ip 10.231.7.10 --cap-drop ALL \
  -v "$(pwd -W)/config:/etc/asterisk:ro" -v "$(pwd -W)/secrets:/run/secrets/koukan:ro" koukan-asterisk:dev
wslc exec koukan-asterisk asterisk -rx "module show"
wslc exec koukan-asterisk asterisk -rx "pjsip show endpoints"
```

モジュールと設定を読めるかは `DOCKER=wslc MSYS_NO_PATHCONV=1 sh smoke-test.sh koukan-asterisk:dev "$(pwd -W)/config" "$(pwd -W)/config/secrets.example"` でも確かめられる (CI と同じ)。

## HGW で開けるポート

外 (SIPIS とスマホ) から PBX へ。HGW の静的 IP マスカレードで PBX の住所に向ける。

| ポート | 使い道 |
|---|---|
| 5061/TCP | SIP の TLS |
| 10000〜10039/UDP | RTP (SRTP)。`config/rtp.conf` の範囲 |

5060/UDP (HGW との SIP) は LAN の中だけで、外へは開けない。ARI (8088) と AMI (5038) は localhost だけで待つ。

## 開通してから確かめること

回線が開通して HGW が来るまで、HGW との間は試せない。来たら順に確かめる。

- [ ] HGW の画面で内線 (IP 電話) を作り、番号とパスワードを `pjsip.conf` (秘密) に書く
- [ ] `pjsip show registrations` で HGW に登録できている
- [ ] HGW が送る INVITE の宛先 (Request-URI) が `koukan` か。違えば `from-hgw` の書き方を直す
- [ ] 外から家の番号にかけると 201〜204 が鳴る。出て話せる (μ-law と Opus・G.722 の変換)
- [ ] 20 秒出ないと留守電になる。`voicemail/koukan/200/INBOX/` に wav が残る。700 で聞ける
- [ ] 緊急通報の後は留守電にならず鳴り続ける (本当にはかけず、`database put koukan emergency <今の UNIX 時刻>` で試し、`database del koukan emergency` で戻す)
- [ ] 内線から 0 で始まる番号と 1 で始まる番号 (117 など) にかけられる。相手に家の番号が出る
- [ ] 010・0570・0990 は 184・186 を付けても断られる。外線を許していない内線 (`KOUKAN_OUTBOUND` を消す) からは 0 で始まる番号が断られる。110・118・119 (184・186 付きも) は許していなくても HGW へ出る (dialplan で見るだけ。本当にはかけない)
- [ ] FAX を受けられる。留守電の案内の途中で CNG を聞いて `recording/fax/` に tif が残り、枚数が合う。spandsp の TIFF は白が 0 (PhotometricInterpretation = WhiteIsZero) なので、koukan の PDF で白黒が逆になっていないかを目で見る
- [ ] koukan の画面から FAX を送れる。相手の FAX 機に全部のページが届き、履歴が「送った」と枚数になる。話し中の番号へは「話し中」になる (手元では偽の HGW (ReceiveFAX をする 2 台目の Asterisk) へ送れることまで確かめた)
- [ ] 外 (携帯の網) の Groundwire から SIPIS 経由で登録でき、着信のプッシュが届く。音が両方向に出る
- [ ] SRTP の無い呼び (Groundwire の設定で SRTP を切る) は断られる
- [ ] 間違ったパスワードの登録が `/var/log/asterisk/security` に残る
