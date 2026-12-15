#!/bin/sh
# 組んだイメージが動き、要るモジュールを読めるかを確かめる。CI と手元 (DOCKER=wslc) で使う
#   asterisk/smoke-test.sh <イメージ> <設定のディレクトリ> [秘密のディレクトリ]
set -eu
image=$1
config=$2
secrets=${3:-}
docker=${DOCKER:-docker}
name=koukan-asterisk-smoke

# wslc は --security-opt を持たないので、権限を落とすのは --cap-drop だけにする
set -- --name "$name" --cap-drop ALL -v "$config:/etc/asterisk:ro"
if [ -n "$secrets" ]; then
  set -- "$@" -v "$secrets:/run/secrets/koukan:ro"
fi
"$docker" run -d "$@" "$image" >/dev/null
trap '"$docker" logs "$name" 2>&1 | tail -n 50; "$docker" rm -f "$name" >/dev/null' EXIT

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
for m in chan_pjsip res_pjsip res_srtp res_rtp_asterisk codec_opus_open_source codec_g722 codec_ulaw \
  res_fax res_fax_spandsp app_voicemail app_dial res_ari res_http_websocket res_security_log pbx_config; do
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

# 秘密があれば、設定のひな形が読めたかも見る (HGW と内線 4 つ、700 と緊急通報)
if [ -n "$secrets" ]; then
  for e in hgw 201 202 203 204; do
    cli "pjsip show endpoint $e" | grep -q "Endpoint:  $e" || { echo "endpoint が無い: $e" >&2; exit 1; }
  done
  for x in 700 110 119; do
    cli "dialplan show $x@from-ext" | grep -q "'$x'" || { echo "dialplan に無い: $x" >&2; exit 1; }
  done
  # 184・186 付きの緊急通報は outbound (外線の許し) を通らずに HGW へ出る。show は選ばれる順に並ぶので、最初の拡張を見る
  for x in 184110 186119; do
    cli "dialplan show $x@from-ext" | grep -m 1 '=>' | grep -qF "'_18[46]11[089]'" || { echo "緊急通報が出ない: $x" >&2; exit 1; }
  done
  cli 'dialplan show outbound' | grep -q 'deny' || { echo "外線を断る道が無い" >&2; exit 1; }
  for x in 0101234567 0570123456 0990123456; do
    cli "dialplan show $x@from-ext" | grep -q 'Hangup(21)' || { echo "断らない: $x" >&2; exit 1; }
  done
fi
echo "ok"
