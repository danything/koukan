# syntax=docker/dockerfile:1
# koukan (.NET のアプリ、src/Koukan) のイメージ。Native AOT で 1 つの実行ファイルにする。
#
#   docker build -t koukan .
#   docker build --target test .   (libopus と spandsp を使うテスト)

# 土台のイメージは digest で固定する (Renovate が上げる)
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot@sha256:547160aa4fcc8db1102b1e06d5765411a8b17ebc889db25da513428ad74b3bb7
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90

# libopus (Opus)・spandsp (FAX) と、spandsp と OCR が使う libtiff をソースから組む。
# 版を上げるときは、版と sha256 をまとめて直す (Renovate は上げない)
FROM ${SDK_IMAGE} AS native
RUN apt-get update \
 && apt-get install -y --no-install-recommends make autoconf automake libtool pkg-config xz-utils libjpeg-turbo8-dev \
 && rm -r /var/lib/apt/lists
WORKDIR /native
# 組んだ .so は multiarch の場所に入れる (実行イメージでも同じ場所に置き、名前で dlopen する)
RUN echo "--prefix=/usr --libdir=/usr/lib/$(gcc -dumpmachine) --disable-static" > /configure-args
ARG OPUS_VERSION=1.6.1
ARG OPUS_SHA256=6ffcb593207be92584df15b32466ed64bbec99109f007c82205f0194572411a1
RUN curl -fsSL -o opus.tar.gz "https://downloads.xiph.org/releases/opus/opus-${OPUS_VERSION}.tar.gz" \
 && echo "${OPUS_SHA256}  opus.tar.gz" | sha256sum -c - \
 && tar xzf opus.tar.gz && cd "opus-${OPUS_VERSION}" \
 && ./configure $(cat /configure-args) --disable-doc --disable-extra-programs \
 && make -j"$(nproc)" && make install
# FAX の TIFF は CCITT の G3/G4 だけなので、ほかの圧縮 (と、それが引く GPL の jbigkit など) は外す
ARG TIFF_VERSION=4.7.2
ARG TIFF_SHA256=4996f0c4f93094719b1ca5c6279b20e588773ba8a247533e486416fb662ddb88
RUN curl -fsSL -o tiff.tar.xz "https://download.osgeo.org/libtiff/tiff-${TIFF_VERSION}.tar.xz" \
 && echo "${TIFF_SHA256}  tiff.tar.xz" | sha256sum -c - \
 && tar xJf tiff.tar.xz && cd "tiff-${TIFF_VERSION}" \
 && ./configure $(cat /configure-args) --disable-cxx --disable-tools --disable-tests --disable-contrib --disable-docs \
      --disable-zlib --disable-libdeflate --disable-pixarlog --disable-jpeg --disable-old-jpeg --disable-jbig \
      --disable-lerc --disable-lzma --disable-zstd --disable-webp \
 && make -j"$(nproc)" && make install
ARG SPANDSP_VERSION=3.1.2
ARG SPANDSP_SHA256=644668f459dde4ac5de8e8652fc557b7a50a256fdb7993fa689e9ed8ae64d49e
RUN curl -fsSL -o spandsp.tar.gz "https://github.com/freeswitch/spandsp/archive/refs/tags/v${SPANDSP_VERSION}.tar.gz" \
 && echo "${SPANDSP_SHA256}  spandsp.tar.gz" | sha256sum -c - \
 && tar xzf spandsp.tar.gz && cd "spandsp-${SPANDSP_VERSION}" \
 && ./bootstrap.sh && ./configure $(cat /configure-args) \
 && make -j"$(nproc)" && make install
# 実行イメージに写すもの (/out/rootfs) とライセンス (/out/licenses)。ldd で拾った依存 (libjpeg) も写す。
# spandsp は LGPL-2.1 なのでソースの tar も入れる (6 条)。土台 (chiseled) にある glibc と libgcc_s は写さない
RUN lib="/usr/lib/$(gcc -dumpmachine)" \
 && mkdir -p "/out/rootfs$lib" /out/licenses/opus /out/licenses/libtiff /out/licenses/spandsp \
 && for so in libopus.so.0 libtiff.so.6 libspandsp.so.4; do cp -L "$lib/$so" "/out/rootfs$lib/"; done \
 && ldd "$lib/libopus.so.0" "$lib/libspandsp.so.4" | awk '$2 == "=>" && $3 ~ /^\// { print $3 }' | sort -u | while read -r so; do \
      case "$(basename "$so")" in \
        libc.so.*|libm.so.*|ld-linux*|libgcc_s.so.*|libopus.so.*|libtiff.so.*|libspandsp.so.*) ;; \
        *) cp -L "$so" "/out/rootfs$lib/" \
           && pkg="$(dpkg -S "$(readlink -f "$so")" | head -n1 | cut -d: -f1)" && [ -n "$pkg" ] \
           && mkdir -p "/out/licenses/$pkg" && cp "/usr/share/doc/$pkg/copyright" "/out/licenses/$pkg/" || exit 1 ;; \
      esac; \
    done \
 && strip --strip-unneeded /out/rootfs$lib/*.so* \
 && cp "opus-${OPUS_VERSION}/COPYING" /out/licenses/opus/ \
 && cp "tiff-${TIFF_VERSION}/LICENSE.md" /out/licenses/libtiff/ \
 && cp "spandsp-${SPANDSP_VERSION}/COPYING" /out/licenses/spandsp/ \
 && cp spandsp.tar.gz "/out/licenses/spandsp/spandsp-${SPANDSP_VERSION}.tar.gz"

# 留守電と FAX を文字にする sherpa-onnx の C API と、中の ONNX Runtime 1.28 (docs/architecture.md の「文字起こし」)。
# 組まずに配布物を版と sha256 で固定して取る。版を上げるときは、版と sha256 (ライセンスの ADD も) と、Transcription/Sherpa.cs の構造体の位置を確かめる
FROM ${SDK_IMAGE} AS sherpa
RUN apt-get update && apt-get install -y --no-install-recommends bzip2 && rm -r /var/lib/apt/lists
ARG TARGETARCH
ARG SHERPA_VERSION=2.0.4
ARG SHERPA_SHA256_X64=dcf27991f0c4becbc631087df6bb7459ebd9a87cbf7d92d5fbd4c77a7ba61293
ARG SHERPA_SHA256_ARM64=1d2aa0aa974438cca101bb7cbf54995bf305ac0f6992d058f2b3fe29b5c2008c
ARG ONNXRUNTIME_VERSION=1.28.2
# aarch64 は no-tts の配布物が無い。shared-cpu-lib は TTS の espeak-ng (GPL-3.0) を中に持つので、arm64 のイメージは手元だけで使い、配らない
RUN case "$TARGETARCH" in \
      amd64|"") name=linux-x64-shared-no-tts-lib; sha=$SHERPA_SHA256_X64 ;; \
      arm64) name=linux-aarch64-shared-cpu-lib; sha=$SHERPA_SHA256_ARM64 ;; \
    esac \
 && curl -fsSL -o /tmp/sherpa.tar.bz2 "https://github.com/k2-fsa/sherpa-onnx/releases/download/v${SHERPA_VERSION}/sherpa-onnx-v${SHERPA_VERSION}-${name}.tar.bz2" \
 && echo "${sha}  /tmp/sherpa.tar.bz2" | sha256sum -c - \
 && mkdir -p /out/sherpa/licenses/sherpa-onnx /out/sherpa/licenses/onnxruntime \
 && tar xjf /tmp/sherpa.tar.bz2 -C /tmp \
 && cp /tmp/sherpa-onnx-*/lib/libsherpa-onnx-c-api.so /tmp/sherpa-onnx-*/lib/libonnxruntime.so /out/sherpa/ \
 && strip --strip-unneeded /out/sherpa/*.so
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/v${SHERPA_VERSION}/LICENSE /out/sherpa/licenses/sherpa-onnx/
ADD --chmod=644 --checksum=sha256:2f07c72751aed99790b8a4869cf2311df85a860b22ded05fa22803587a48922c https://raw.githubusercontent.com/microsoft/onnxruntime/v${ONNXRUNTIME_VERSION}/LICENSE /out/sherpa/licenses/onnxruntime/
ADD --chmod=644 --checksum=sha256:0e07b95f3a8d6230037707c5c4a2b554d12c4cb67369669ac255635528ffcee2 https://raw.githubusercontent.com/microsoft/onnxruntime/v${ONNXRUNTIME_VERSION}/ThirdPartyNotices.txt /out/sherpa/licenses/onnxruntime/

# 留守電と FAX を文字にするモデルと、そのライセンス (docs/architecture.md の「文字起こし」)。
# 版を上げるときは、URL の版と sha256 をまとめて直す (Renovate は上げない)
FROM scratch AS models-files
# 留守電: Haas-ja-v1.5 の int8 (Apache-2.0)。公式の ONNX のうち、使うものだけ。版は Hugging Face のコミット。
# 替えるときは、Transcription/Haas.cs と LogMel.cs の定数を config.json と比べる
ARG HAAS=https://huggingface.co/third-intelligence/Haas-ja-v1.5-ONNX/resolve/c456bae7792f550169e40c6141ce311f112795c7
ADD --chmod=644 --checksum=sha256:5bdc29727071800d5164282b04024703d8bda5e4eeae5b8d5db9a57f3fc9072d ${HAAS}/Haas-ja-v1.5-int8/encoder_weights.bin /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:b273cdd8d185dfcac1814fde5bf7065af3f0f98fd699ddc6eb796c31fbbd80a1 ${HAAS}/Haas-ja-v1.5-int8/encoder.onnx /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:37b3ee9e7b6b122ec78921d335aac36974c71e1d189db7bc16bc3fc5013581ea ${HAAS}/Haas-ja-v1.5-int8/decoder_step.onnx /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:4b3e45d2570df3050f403e4394738910d6ee91c252701e2c87ff82712adfa871 ${HAAS}/Haas-ja-v1.5-int8/decoder_joint.onnx /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:eb5cf9eb93b8038062ebc849b14ec85098abe1c915bc22262be8ad336bcf563a ${HAAS}/Haas-ja-v1.5-int8/mel_filterbank.f32 /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:6a66c2c694505b41b8987c4885a618e1a32612b43a4935a208a3c9c956b22d02 ${HAAS}/Haas-ja-v1.5-int8/mel_window.f32 /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:156c91933e9297a962ace483cf6a82af744e973c68ed6087b9b283ea0ed5c0d0 ${HAAS}/Haas-ja-v1.5-int8/vocab.json /haas-ja-v1.5/
ADD --chmod=644 --checksum=sha256:52656d72ad01eaf9895ec08b1c5aa9dc72a866d5cbba6504623acee27f8dc59a ${HAAS}/README.md /licenses/haas-ja-v1.5/

# 声の区間: silero VAD (MIT)。sherpa-onnx が配る ONNX
ADD --chmod=644 --checksum=sha256:9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6 https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx /
ADD --chmod=644 --checksum=sha256:2e63e9a38b6e8fc0c7bc37ce174caca1862870856c6daf5697cfb785e925520b https://raw.githubusercontent.com/snakers4/silero-vad/v4.0/LICENSE /licenses/silero-vad/

# FAX: PP-OCRv6 small の検出と認識 (PaddleOCR 3.7、Apache-2.0)。RapidOCR が配る ONNX
ARG RAPIDOCR=https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6
ADD --chmod=644 --checksum=sha256:090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f ${RAPIDOCR}/det/PP-OCRv6_det_small.onnx /ppocr/
ADD --chmod=644 --checksum=sha256:6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884 ${RAPIDOCR}/rec/PP-OCRv6_rec_small.onnx /ppocr/
ADD --chmod=644 --checksum=sha256:3840c5c0c61c294264d2dd77b8777be6ddd90121ef4e0e64abcd22edea581d6e https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/v3.7.0/LICENSE /licenses/paddleocr/
ADD --chmod=644 --checksum=sha256:3e0af25fdd06aa9586ae97adb00ea927ebe5a3805ac77d2d3a81ce5f55693333 https://raw.githubusercontent.com/RapidAI/RapidOCR/v3.10.1/LICENSE /licenses/rapidocr/

# Haas の README は許諾の名前だけなので、Apache-2.0 の本文も入れる
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://www.apache.org/licenses/LICENSE-2.0.txt /licenses/haas-ja-v1.5/

# フォルダは ADD の --chmod で 644 になるので、一般ユーザーが入れるように x を足す。
# 時刻は、組み直しても層の digest が変わらないようにそろえる (変わると、更新のたびに落とし直しになる)
FROM ${SDK_IMAGE} AS models
RUN --mount=from=models-files,target=/files mkdir /out && cp -r /files /out/models && chmod -R a+rX /out && find /out -exec touch -d @0 {} +

# libopus と spandsp を使うテスト (Koukan.Codecs・Koukan.Fax・Koukan.Tests)。CI の check.yml が組む
FROM native AS test
WORKDIR /src
COPY global.json Directory.Build.props Koukan.slnx ./
COPY src/Koukan.Codecs/ src/Koukan.Codecs/
COPY src/Koukan.Fax/ src/Koukan.Fax/
COPY tests/Koukan.Codecs.Tests/ tests/Koukan.Codecs.Tests/
COPY tests/Koukan.Fax.Tests/ tests/Koukan.Fax.Tests/
RUN dotnet run --project tests/Koukan.Codecs.Tests && dotnet run --project tests/Koukan.Fax.Tests
# Koukan.Tests も通話の音で libopus を読む
COPY src/ src/
COPY tests/Koukan.Tests/ tests/Koukan.Tests/
RUN dotnet run --project tests/Koukan.Tests

# AOT の SDK (clang とリンカが入っている)。AOT は動かす CPU と同じ CPU で組む。CI は amd64 だけ
FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json Directory.Build.props Koukan.slnx ./
COPY src/Koukan/Koukan.csproj src/Koukan/
COPY src/Koukan.Codecs/Koukan.Codecs.csproj src/Koukan.Codecs/
COPY src/Koukan.Sdp/Koukan.Sdp.csproj src/Koukan.Sdp/
COPY src/Koukan.Sip/Koukan.Sip.csproj src/Koukan.Sip/
COPY src/Koukan.Media.Rtp/Koukan.Media.Rtp.csproj src/Koukan.Media.Rtp/
COPY src/Koukan.Fax/Koukan.Fax.csproj src/Koukan.Fax/
COPY src/Koukan.Dhcp/Koukan.Dhcp.csproj src/Koukan.Dhcp/
# 実行イメージの CPU に合う RID だけで restore と publish をする (RID を付けないと SQLite の e_sqlite3 が全 RID 分入る)
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      amd64|"") echo linux-x64 ;; \
      arm64) echo linux-arm64 ;; \
      *) echo "対応していない TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac > /rid \
 && dotnet restore src/Koukan/Koukan.csproj -r "$(cat /rid)"
COPY src/ src/
# ページの移動 (本体と、head を合わせる・先読みの拡張を 1 つにまとめる)
# renovate: datasource=npm depName=htmx.org
ARG HTMX_VERSION=4.0.2
ADD https://registry.npmjs.org/htmx.org/-/htmx.org-${HTMX_VERSION}.tgz /tmp/htmx.tgz
RUN mkdir -p /tmp/htmx /out/licenses/htmx && tar xzf /tmp/htmx.tgz -C /tmp/htmx && cp /tmp/htmx/package/LICENSE /out/licenses/htmx/ \
 && cd /tmp/htmx/package/dist && awk 1 htmx.min.js ext/hx-head.min.js ext/hx-preload.min.js > /src/src/Koukan/wwwroot/htmx.js
# デバッグ情報 (Koukan.dbg) は出力に置かない。警告はエラー (Directory.Build.props の TreatWarningsAsErrors)
RUN dotnet publish src/Koukan/Koukan.csproj -c Release --no-restore -r "$(cat /rid)" -p:CopyOutputSymbolsToPublishDirectory=false -o /out/app
# 配信用のイメージにはシェルが無いので、DB と SPOOL_DIR (既定) の置き場もここで作っておく
RUN mkdir -p /out/data
# 実行ファイルに入る .NET の実行環境と NuGet のパッケージ、隣の libe_sqlite3.so の表示 (licenses/dotnet/<パッケージ>/)。
# nuspec と同梱のライセンスを写し、文を同梱しないものは上流のタグから文を取る (Microsoft のものは .NET の LICENSE と同じ MIT)
RUN cd /root/.nuget/packages && for d in */*/; do \
      p="/out/licenses/dotnet/${d%%/*}" && mkdir -p "$p" && cp "$d"*.nuspec "$p/" \
      && find "$d" -maxdepth 1 -type f \( -iname 'license*' -o -iname '*notice*' \) -exec cp -t "$p/" {} + || exit 1; \
    done
ADD --chmod=644 --checksum=sha256:df1ead8112405db9f2abd4714c3cb90e4615246da5bb345431ed25c198647492 https://raw.githubusercontent.com/DamianEdwards/RazorSlices/v0.12.2/LICENSE /out/licenses/dotnet/razorslices/
ADD --chmod=644 --checksum=sha256:cba03f5387b05405e56b688376421acae396136af4b5116738dc6e5160f87ddd https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.19.2/LICENSE.txt /out/licenses/dotnet/microsoft.identitymodel/
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/LICENSE.TXT /out/licenses/dotnet/sqlitepclraw/
ADD --chmod=644 --checksum=sha256:5a1ab2f670f86dd2f8d42e40a8459cc278ca6d5225a7e2a5fa3ea0184396a6d9 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/NOTICE.TXT /out/licenses/dotnet/sqlitepclraw/

# FAX を送るときに PDF を絵にする PDFium (bblanchon/pdfium-binaries)。版を上げるときは、版と 2 つの sha256 をまとめて直す
ARG PDFIUM_RELEASE=chromium/8206
ARG PDFIUM_SHA256_X64=d9a0530e58ba813240eb699ad47c1c699e4dd6f967941b4a76ca1e9e61f38d89
ARG PDFIUM_SHA256_ARM64=f45c3e58b3d1a478533ac19fd8a508e19c6bb847a98de6b320c0e51b14628971
RUN case "$TARGETARCH" in \
      amd64|"") arch=x64; sha=$PDFIUM_SHA256_X64 ;; \
      arm64) arch=arm64; sha=$PDFIUM_SHA256_ARM64 ;; \
    esac \
 && curl -fsSL -o /tmp/pdfium.tgz "https://github.com/bblanchon/pdfium-binaries/releases/download/${PDFIUM_RELEASE}/pdfium-linux-${arch}.tgz" \
 && echo "${sha}  /tmp/pdfium.tgz" | sha256sum -c - \
 && mkdir -p /tmp/pdfium /out/licenses/pdfium \
 && tar xzf /tmp/pdfium.tgz -C /tmp/pdfium \
 && cp /tmp/pdfium/lib/libpdfium.so /out/app/ \
 && strip --strip-unneeded /out/app/libpdfium.so \
 && cp -r /tmp/pdfium/LICENSE /tmp/pdfium/licenses/. /out/licenses/pdfium/

# 留守電の案内 (GREETING の既定)。core-sounds-ja (CC BY-SA 3.0)
ARG SOUNDS_VERSION=1.6.1
ARG SOUNDS_SHA1=ce00afea0e7e7310a7bc5096f23162efcd437a48
RUN curl -fsSL -o /tmp/sounds.tgz "https://downloads.asterisk.org/pub/telephony/sounds/releases/asterisk-core-sounds-ja-ulaw-${SOUNDS_VERSION}.tar.gz" \
 && echo "${SOUNDS_SHA1}  /tmp/sounds.tgz" | sha1sum -c - \
 && mkdir -p /out/app/sounds /out/licenses/asterisk-core-sounds-ja \
 && tar xzf /tmp/sounds.tgz -C /out/app/sounds vm-intro.ulaw \
 && tar xzf /tmp/sounds.tgz -C /out/licenses/asterisk-core-sounds-ja "LICENSE-asterisk-core-ja-${SOUNDS_VERSION}" "CREDITS-asterisk-core-ja-${SOUNDS_VERSION}"

# 配信用はシェルもパッケージマネージャも無い chiseled。AOT の実行ファイルは .NET の実行環境が要らないので runtime-deps。uid 1000:1000 で動かす
FROM ${RUNTIME_IMAGE}
WORKDIR /usr/src/app
EXPOSE 8080
# 元のイメージの ASPNETCORE_HTTP_PORTS は使わない (PORT で決める。残すと起動のたびに警告が出る)
ENV ASPNETCORE_HTTP_PORTS=
# モデル (/models)。--link で、土台やコードが変わっても同じ層のまま
COPY --link --from=models /out/ /
COPY --from=build --chown=1000:1000 /out/data ./data
# アプリは WORKDIR に直に置く (wwwroot と静的ファイルの目録を、起動したところから読む)
COPY --from=build /out/app ./
# build の段で集めたライセンス
COPY --from=build /out/licenses ./licenses
# libopus・spandsp・libtiff と、その依存 (multiarch の場所)。ライセンスと spandsp のソース
COPY --from=native /out/rootfs/ /
COPY --from=native /out/licenses ./licenses
# sherpa-onnx と ONNX Runtime (アプリの隣) と、そのライセンス (licenses/)
COPY --from=sherpa /out/sherpa/ ./
USER 1000:1000
VOLUME ["/usr/src/app/data"]
ENTRYPOINT ["./Koukan"]
