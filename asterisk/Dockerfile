# syntax=docker/dockerfile:1
# koukan の Asterisk。ソースから組み、要るモジュールだけを入れる。
# 実行は distroless (glibc だけの土台)。シェルは無く、nonroot (65532) で動く。
# 版を上げるときは、下の ARG の版と sha256 をまとめて直す。

ARG DEBIAN_IMAGE=debian:trixie-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0
ARG RUNTIME_IMAGE=gcr.io/distroless/cc-debian13:nonroot@sha256:147226966a55b5d45e282d5c504872f2b0abcc2ef2a3a7eba44f8e175f872bdd

FROM ${DEBIAN_IMAGE} AS build

# 写すライブラリのうち GPL・LGPL の jbigkit (GPL-2.0) と libxcrypt (LGPL-2.1) は、入れた版と同じ版のソースも取る
# (/licenses に入れる。apt が署名で確かめる。同じ段で取るので版がずれない)
RUN sed -i 's/^Types: deb$/Types: deb deb-src/' /etc/apt/sources.list.d/debian.sources \
 && apt-get update && apt-get install -y --no-install-recommends \
      build-essential autoconf automake libtool pkg-config curl ca-certificates bzip2 patch \
      libssl-dev libedit-dev libjansson-dev libxml2-dev libsqlite3-dev uuid-dev \
      libopus-dev libtiff-dev \
 && mkdir /debian-source && cd /debian-source \
 && for p in libjbig0 libcrypt1; do apt-get source --download-only "$(dpkg-query -W -f='${source:Package}=${source:Version}' "$p")"; done

WORKDIR /src

# libsrtp (SRTP)。Debian の libsrtp2 は NSS を使い、NSS が実行時に dlopen する部品を
# distroless に写しきれない。OpenSSL で組む
ARG LIBSRTP_VERSION=2.8.3
ARG LIBSRTP_SHA256=dd658603493bfca0c66acee174c9655083a267f56f69d92a9d931300eb21b059
RUN curl -fsSL -o libsrtp.tar.gz "https://github.com/cisco/libsrtp/archive/refs/tags/v${LIBSRTP_VERSION}.tar.gz" \
 && echo "${LIBSRTP_SHA256}  libsrtp.tar.gz" | sha256sum -c - \
 && tar xzf libsrtp.tar.gz \
 && cd "libsrtp-${LIBSRTP_VERSION}" \
 && ./configure --prefix=/usr --enable-openssl \
 && make -j"$(nproc)" shared_library \
 && make install

# spandsp (FAX の信号処理、LGPL-2.1)。Debian の libspandsp は古いので、freeswitch の版を組む
ARG SPANDSP_VERSION=3.1.2
ARG SPANDSP_SHA256=644668f459dde4ac5de8e8652fc557b7a50a256fdb7993fa689e9ed8ae64d49e
RUN curl -fsSL -o spandsp.tar.gz "https://github.com/freeswitch/spandsp/archive/refs/tags/v${SPANDSP_VERSION}.tar.gz" \
 && echo "${SPANDSP_SHA256}  spandsp.tar.gz" | sha256sum -c - \
 && tar xzf spandsp.tar.gz \
 && cd "spandsp-${SPANDSP_VERSION}" \
 && ./bootstrap.sh \
 && ./configure --prefix=/usr --disable-static \
 && make -j"$(nproc)" \
 && make install

ARG ASTERISK_VERSION=24.0.0
ARG ASTERISK_SHA256=ece42a75bc965180007c56b03f2fd1dc8484eb84fc4cddc090db0ee5d5da1af9
RUN curl -fsSL -o asterisk.tar.gz "https://downloads.asterisk.org/pub/telephony/asterisk/releases/asterisk-${ASTERISK_VERSION}.tar.gz" \
 && echo "${ASTERISK_SHA256}  asterisk.tar.gz" | sha256sum -c - \
 && tar xzf asterisk.tar.gz

# Opus の変換はオープンソース版 (traud/asterisk-opus)。変換のモジュールだけを足す
# (opus.h と res_format_attr_opus は Asterisk 本体のほうが新しいので写さない)
ARG OPUS_COMMIT=a959f072d3f364be983dd27e6e250b038aaef747
ARG OPUS_SHA256=52404693d102a577e27f6df03cb8d7c2425973372aceb193d8aff13453ec6076
RUN curl -fsSL -o asterisk-opus.tar.gz "https://github.com/traud/asterisk-opus/archive/${OPUS_COMMIT}.tar.gz" \
 && echo "${OPUS_SHA256}  asterisk-opus.tar.gz" | sha256sum -c - \
 && tar xzf asterisk-opus.tar.gz \
 && cp "asterisk-opus-${OPUS_COMMIT}/codecs/codec_opus_open_source.c" "asterisk-opus-${OPUS_COMMIT}/codecs/ex_opus.h" \
      "asterisk-${ASTERISK_VERSION}/codecs/"

# 入れるモジュール。ここに無いものは組まない (chan_sip は 21 で消えている)。
# OPTIONAL_API はコンパイルの設定。無いと、組まない任意のモジュール (res_statsd など) が必須になる。
# res_stasis_playback・recording・snoop は使わないが、res_ari_channels と res_ari_bridges が要る。
ARG MODULES="\
 OPTIONAL_API \
 chan_pjsip chan_bridge_media chan_websocket res_websocket_client \
 res_pjproject res_pjsip res_pjsip_session res_pjsip_pubsub res_pjsip_sdp_rtp \
 res_pjsip_authenticator_digest res_pjsip_outbound_authenticator_digest res_pjsip_outbound_registration \
 res_pjsip_registrar res_pjsip_endpoint_identifier_ip res_pjsip_endpoint_identifier_user \
 res_pjsip_caller_id res_pjsip_diversion res_pjsip_rfc3326 res_pjsip_dtmf_info res_pjsip_empty_info \
 res_pjsip_nat res_pjsip_acl res_pjsip_logger res_pjsip_refer res_pjsip_path res_pjsip_header_funcs \
 res_sorcery_config res_sorcery_memory res_sorcery_astdb \
 res_rtp_asterisk res_srtp res_timing_timerfd res_security_log res_format_attr_opus \
 res_http_websocket res_ari res_ari_model res_ari_applications res_ari_asterisk res_ari_bridges \
 res_ari_channels res_ari_device_states res_ari_endpoints res_ari_events \
 res_stasis res_stasis_answer res_stasis_device_state res_stasis_playback \
 res_stasis_recording res_stasis_snoop \
 res_fax res_fax_spandsp \
 app_dial app_stasis app_verbose \
 func_callerid func_channel func_logic func_strings func_global func_db \
 func_pjsip_endpoint func_pjsip_contact func_pjsip_aor \
 pbx_config \
 codec_ulaw codec_g722 codec_resample codec_opus_open_source \
 bridge_simple bridge_native_rtp bridge_softmix bridge_holding \
 bridge_builtin_features bridge_builtin_interval_features"

# 同梱の pjproject は並べて組むと時々失敗したので、先に 1 本で組む
WORKDIR /src/asterisk-${ASTERISK_VERSION}
RUN ./configure --prefix=/usr --sysconfdir=/etc --localstatedir=/var \
      --with-pjproject-bundled --disable-xmldoc \
 && make menuselect.makeopts \
 && menuselect/menuselect --disable-all $(for m in ${MODULES}; do printf -- '--enable %s ' "$m"; done) menuselect.makeopts \
 && make third-party \
 && make -j"$(nproc)" \
 && make install

# 実行に要るものだけを /rootfs に集める。共有ライブラリは ldd で拾い、glibc と libstdc++
# (土台にある) は除く。置き場所は土台の ld.so が探す multiarch の場所にそろえる
COPY collect.sh /src/collect.sh
RUN sh /src/collect.sh /rootfs

# ライセンス (/licenses)。GPL・LGPL のものはソースも入れる: 上で sha256 を確かめた tar と、Asterisk が md5 を確かめた pjproject、
# 最初の段で取った Debian のソース。ほかは表示だけ
RUN l=/rootfs/licenses \
 && mkdir -p "$l/asterisk" "$l/asterisk-opus" "$l/pjproject" "$l/spandsp" "$l/libsrtp" \
 && cp ../asterisk.tar.gz LICENSE COPYING "$l/asterisk/" \
 && cp ../asterisk-opus.tar.gz ../asterisk-opus-${OPUS_COMMIT}/LICENSE "$l/asterisk-opus/" \
 && cp /tmp/pjproject-*.tar.bz2 third-party/pjproject/source/COPYING "$l/pjproject/" \
 && cp ../spandsp.tar.gz ../spandsp-${SPANDSP_VERSION}/COPYING "$l/spandsp/" \
 && cp ../libsrtp-${LIBSRTP_VERSION}/LICENSE "$l/libsrtp/" \
 && cp -r /debian-source "$l/"

FROM ${RUNTIME_IMAGE}
COPY --from=build /rootfs/licenses /licenses
COPY --from=build /rootfs/usr /usr
COPY --from=build --chown=65532:65532 /rootfs/var /var
COPY --from=build /rootfs/etc /etc
# 設定のひな形 (家ごとの値と秘密は /run/secrets/koukan/ から #include で読む)
COPY config/*.conf /etc/asterisk/
USER 65532:65532
# SIP (HGW は UDP 5060、内線は TLS 5061)。RTP は rtp.conf の範囲。ARI は localhost だけ
EXPOSE 5060/udp 5061/tcp
ENTRYPOINT ["/usr/sbin/asterisk"]
CMD ["-f"]
