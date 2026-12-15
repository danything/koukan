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
USER 1000:1000
VOLUME ["/usr/src/app/data"]
ENTRYPOINT ["./Koukan"]
