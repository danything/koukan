#!/bin/sh
# 組んだ Asterisk の実行に要るものを $1 (/rootfs) に集める。Dockerfile の build の段で動かす
set -eu
out=$1
lib=/usr/lib/x86_64-linux-gnu

mkdir -p "$out/usr/sbin" "$out$lib" "$out/usr/lib/asterisk" \
  "$out/etc/asterisk" "$out/var/lib/asterisk" "$out/var/spool/asterisk/recording/fax" \
  "$out/var/log/asterisk" "$out/var/run/asterisk"

cp /usr/sbin/asterisk "$out/usr/sbin/"
cp -r /usr/lib/asterisk/modules "$out/usr/lib/asterisk/"

# libasterisk*.so と spandsp は /usr/lib に入るが、ほかと同じ multiarch の場所に置く
targets="/usr/sbin/asterisk $(ls /usr/lib/libasterisk*.so.* /usr/lib/asterisk/modules/*.so)"
for f in $targets; do
  ldd "$f" | awk '$2 == "=>" && $3 ~ /^\// { print $3 }'
done | sort -u | while read -r so; do
  case "$(basename "$so")" in
    # 土台 (distroless の cc) にあるもの
    libc.so.*|libm.so.*|libpthread.so.*|libdl.so.*|librt.so.*|ld-linux*|libstdc++.so.*|libgcc_s.so.*) ;;
    # ソースから組んだもの。ライセンスは Dockerfile で入れる
    libasterisk*|libspandsp.so.*) cp -L "$so" "$out$lib/$(basename "$so")" ;;
    # Debian のものは、著作権の表示も写す
    *)
      cp -L "$so" "$out$lib/$(basename "$so")"
      pkg=$(dpkg -S "$(readlink -f "$so")" | cut -d: -f1)
      mkdir -p "$out/licenses/debian/$pkg"
      cp "/usr/share/doc/$pkg/copyright" "$out/licenses/debian/$pkg/"
      ;;
  esac
done

# デバッグの情報を落とす (Asterisk と同梱の pjproject は落とさずに入る)
strip --strip-unneeded "$out/usr/sbin/asterisk" "$out"/usr/lib/asterisk/modules/*.so "$out$lib"/libasterisk*.so.* "$out$lib"/libspandsp.so.*
