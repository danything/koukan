#!/bin/sh
# 組んだイメージが動き、要るモジュールを読めるかを確かめる。CI と手元 (DOCKER=wslc) で使う
#   asterisk/smoke-test.sh <イメージ> <設定のディレクトリ> [秘密のディレクトリ]
set -eu
image=$1
config=$2
secrets=${3:-}
docker=${DOCKER:-docker}
name=koukan-asterisk-smoke

# 着信を試す sipp (静的に組んだ公式の配布物)。SIPP に落としてあるものを渡せば、落とし直さない
SIPP_VERSION=3.8.0
SIPP_SHA256=e4093db1f461b36404e0355a2d72618fd7423419d1fe7e8d5299f0a728629a1d
work=$(mktemp -d)
trap 'rm -f "$work/pjsip.conf" "$work/sipp"; rmdir "$work" || true; "$docker" logs "$name" 2>&1 | tail -n 50; "$docker" rm -f "$name" >/dev/null || true' EXIT
here=$(cd "$(dirname "$0")" && pwd)
# Windows (Git Bash と wslc) では、コンテナに渡す住所を C:/... の形にする
host() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else echo "$1"; fi; }

# wslc は --security-opt を持たないので、権限を落とすのは --cap-drop だけにする
set -- --name "$name" --cap-drop ALL -v "$config:/etc/asterisk:ro"
if [ -n "$secrets" ]; then
  # sipp を HGW として扱わせる (同じコンテナの 127.0.0.1 から送る)
  sed 's/^match = .*/match = 127.0.0.1/' "$secrets/pjsip.conf" >"$work/pjsip.conf"
  sipp=${SIPP:-$work/sipp}
  [ -f "$sipp" ] || curl -fsSL --retry 3 -o "$sipp" "https://github.com/SIPp/sipp/releases/download/v$SIPP_VERSION/sipp"
  echo "$SIPP_SHA256  $sipp" | sha256sum -c - >/dev/null
  chmod +x "$sipp"
  set -- "$@" -v "$secrets:/run/secrets/koukan:ro" -v "$(host "$work/pjsip.conf"):/run/secrets/koukan/pjsip.conf:ro" \
    -v "$(host "$sipp"):/usr/local/bin/sipp:ro" -v "$(host "$here/sipp"):/sipp:ro"
fi
"$docker" run -d "$@" "$image" >/dev/null

cli() { "$docker" exec "$name" asterisk -rx "$1"; }

i=0
until cli 'core waitfullybooted' >/dev/null 2>&1; do
  i=$((i + 1))
  if [ "$i" -ge 30 ]; then
    echo "Asterisk が起動しません" >&2
    exit 1
  fi
  sleep 1
done

cli 'core show version'
modules=$(cli 'module show')
for m in chan_pjsip res_pjsip res_rtp_asterisk codec_ulaw \
  res_fax res_fax_spandsp app_stasis app_dial res_ari res_http_websocket res_security_log pbx_config func_db \
  chan_websocket; do
  # 状態の列は Running か Not Running
  if ! echo "$modules" | grep -E "^$m\.so " | grep -v 'Not Running' | grep -q 'Running'; then
    echo "読めていないモジュール: $m" >&2
    echo "$modules" >&2
    exit 1
  fi
done
if echo "$modules" | grep -q '^chan_sip\.so'; then
  echo "chan_sip が入っている" >&2
  exit 1
fi
cli 'core show translation' | head -n 12

# 秘密があれば、設定のひな形が読めたかも見る (HGW と koukan のトランクと緊急通報)
if [ -n "$secrets" ]; then
  for e in hgw koukan; do
    cli "pjsip show endpoint $e" | grep -q "Endpoint:  $e" || { echo "endpoint が無い: $e" >&2; exit 1; }
  done
  # 緊急通報と断る番号は、show が選ばれる順に並ぶので、最初の拡張を見る
  for x in 110 118 119; do
    cli "dialplan show $x@from-ext" | grep -m 1 '=>' | grep -qF "'$x'" || { echo "緊急通報が出ない: $x" >&2; exit 1; }
  done
  # 184・186 付きの緊急通報は outbound (外線の許し) を通らずに HGW へ出る
  for x in 184110 186119; do
    cli "dialplan show $x@from-ext" | grep -m 1 '=>' | grep -qF "'_18[46]11[089]'" || { echo "緊急通報が出ない: $x" >&2; exit 1; }
  done
  cli 'dialplan show outbound' | grep -q 'deny' || { echo "外線を断る道が無い" >&2; exit 1; }
  # 内線の発信 (koukan から) は、外線を許す内線かを見てから from-ext へ
  cli 'dialplan show from-koukan' | grep -q 'OUTBOUND_EXTENSIONS' || { echo "from-koukan が外線の許しを見ない" >&2; exit 1; }
  for x in 0101234567 0570123456 0990123456 1840012345678 1860101234567; do
    cli "dialplan show $x@from-ext" | grep -m 1 '=>' | grep -qF 'Hangup(21)' || { echo "断らない: $x" >&2; exit 1; }
  done

  # 着信は koukan (Stasis のアプリ) に渡る。ここに koukan は居ないので 603 で断られる。
  # 緊急通報の後かは引数で渡る (dialplan が AstDB の時刻と比べる)
  call() { "$docker" exec "$name" /usr/local/bin/sipp 127.0.0.1:5060 -sf /sipp/stasis.xml -m 1 -p 5080 -nostdin -timeout 30s >/dev/null; }
  # ログの色 (エスケープ) を落としてから、Stasis に渡した引数を数える (0 件でも止めない)
  stasis() { "$docker" logs "$name" 2>&1 | sed 's/\x1b\[[0-9;]*m//g' | grep -cF "\"koukan,incoming,emergency=$1\"" || true; }
  # 呼ぶ前の数との差で見る (同じコンテナで繰り返しても数が合う)
  n=$(stasis 0)
  call || { echo "着信が Stasis に渡らない" >&2; exit 1; }
  [ "$(stasis 0)" = $((n + 1)) ] || { echo "着信が emergency=0 で Stasis に渡らない" >&2; exit 1; }
  # 緊急通報はかけたときと切れたときに時刻を残す。ここでは今かけたことにする
  cli "dialplan show emergency" | grep -cF 'Set(DB(koukan/emergency)=${EPOCH})' | grep -qx 2 || { echo "緊急通報の時刻を残さない" >&2; exit 1; }
  cli "database put koukan emergency $(date +%s)" >/dev/null
  n=$(stasis 1)
  call || { echo "緊急通報の後の着信が Stasis に渡らない" >&2; exit 1; }
  [ "$(stasis 1)" = $((n + 1)) ] || { echo "緊急通報の後の着信が emergency=1 にならない" >&2; exit 1; }
fi
echo "ok"
