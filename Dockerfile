# koukan (.NET のアプリ、src/Koukan) のイメージ。Native AOT で 1 つの実行ファイルにする。
#
#   docker build -t koukan .

# AOT の SDK (clang とリンカが入っている)。AOT は動かす CPU と同じ CPU で組む。CI は amd64 だけ
FROM mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot AS build
WORKDIR /src
COPY global.json Directory.Build.props Koukan.slnx ./
COPY src/Koukan/Koukan.csproj src/Koukan/
# 実行イメージの CPU に合う RID だけで restore と publish をする (RID を付けないと SQLite の e_sqlite3 が全 RID 分入る)
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      amd64|"") echo linux-x64 ;; \
      arm64) echo linux-arm64 ;; \
      *) echo "対応していない TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac > /rid \
 && dotnet restore src/Koukan/Koukan.csproj -r "$(cat /rid)"
COPY src/Koukan/ src/Koukan/
# デバッグ情報 (Koukan.dbg) は出力に置かない。警告はエラー (Directory.Build.props の TreatWarningsAsErrors)
RUN dotnet publish src/Koukan/Koukan.csproj -c Release --no-restore -r "$(cat /rid)" -p:CopyOutputSymbolsToPublishDirectory=false -o /out/app
# 配信用のイメージにはシェルが無いので、DB の置き場もここで作っておく
RUN mkdir -p /out/data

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
 && cp -r /tmp/pdfium/LICENSE /tmp/pdfium/licenses/. /out/licenses/pdfium/

# 段階 2 の留守電の案内 (GREETING_FILE の既定)。Asterisk のイメージ (asterisk/Dockerfile) と同じ版と sha1 の core-sounds-ja (CC BY-SA 3.0)
ARG SOUNDS_VERSION=1.6.1
ARG SOUNDS_SHA1=ce00afea0e7e7310a7bc5096f23162efcd437a48
RUN curl -fsSL -o /tmp/sounds.tgz "https://downloads.asterisk.org/pub/telephony/sounds/releases/asterisk-core-sounds-ja-ulaw-${SOUNDS_VERSION}.tar.gz" \
 && echo "${SOUNDS_SHA1}  /tmp/sounds.tgz" | sha1sum -c - \
 && mkdir -p /out/app/sounds /out/licenses/asterisk-core-sounds-ja \
 && tar xzf /tmp/sounds.tgz -C /out/app/sounds vm-intro.ulaw \
 && tar xzf /tmp/sounds.tgz -C /out/licenses/asterisk-core-sounds-ja "LICENSE-asterisk-core-ja-${SOUNDS_VERSION}" "CREDITS-asterisk-core-ja-${SOUNDS_VERSION}"

# 配信用はシェルもパッケージマネージャも無い chiseled。AOT の実行ファイルは .NET の実行環境が要らないので runtime-deps。uid 1000:1000 で動かす
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled
WORKDIR /usr/src/app
EXPOSE 8080
ENV PORT=8080
# 元のイメージの ASPNETCORE_HTTP_PORTS は使わない (PORT で決める。残すと起動のたびに警告が出る)
ENV ASPNETCORE_HTTP_PORTS=
ENV DB_PATH=/usr/src/app/data/koukan.db
COPY --from=build --chown=1000:1000 /out/data ./data
# アプリは WORKDIR に直に置く (wwwroot と静的ファイルの目録を、起動したところから読む)
COPY --from=build /out/app ./
# 同梱する PDFium と、その中の部品のライセンス
COPY --from=build /out/licenses ./licenses
USER 1000:1000
VOLUME ["/usr/src/app/data"]
ENTRYPOINT ["./Koukan"]
