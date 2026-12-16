# koukan の Helm chart

koukan と Asterisk を別の Deployment で動かす。形は [設計](../../docs/architecture.md) の「構成」と「出すときにすること」。

```sh
helm install koukan oci://ghcr.io/danything/charts/koukan -n koukan -f values.yaml
```

chart は main で chart かイメージが変わるたびに出る (版は `0.1.<実行の番号>`。[chart.yml](../../.github/workflows/chart.yml))。koukan・Asterisk・モデルのイメージは、出したときの `latest` の digest で固定してあるので、上げるのは chart の版だけでよい。

## 動かす前に

- **namespace の PSA は `privileged`。** どちらの Pod も `hostNetwork` (SIP と RTP を NAT させない・koukan は Asterisk の `127.0.0.1:8088` の ARI につなぐ) で、baseline に通らない
- ノードで待つポート: Asterisk は 5060/UDP (HGW とトランク)・20000〜20039/UDP (RTP。どちらも LAN だけ)、koukan は `port` (既定 8080)・5061/TCP (内線の TLS)・10000〜10039/UDP (内線の RTP)・127.0.0.1:5070/UDP (トランク)。ノードの防火壁と HGW の静的 IP マスカレードはこれに合わせる ([設計](../../docs/architecture.md#外からの接続))
- koukan の画面はノードの `port` で平文の HTTP でも受ける (クッキーは Secure なので、使うのは Gateway の HTTPS から)
- koukan は Asterisk と同じノードに置く (podAffinity)。spool の PVC (RWO) も分け合う
- Secret は chart の外で作る:

| Secret (values) | キー |
|---|---|
| `secrets.koukan` (`koukan`) | `oidc-client-secret`・`ari-password` (`ari.conf` の password と同じ値) |
| `secrets.asterisk` (`koukan-asterisk`) | `pjsip.conf`・`ari.conf` ([例](../../asterisk/config/secrets.example/))。Asterisk の `/run/secrets/koukan/` に出る |
| `secrets.sip` (`koukan-sip`) | `password-201` など内線ごとのパスワード (長いランダム)・`client-ca.crt` (内線のクライアント証明書を出す自前の CA)・`cert-201.crt` など内線ごとのクライアント証明書 (端末ごとに並べる) |
| `tls.secretName` (`koukan-sip-tls`) | `tls.crt`・`tls.key` (内線の TLS。無いと koukan は起動しない。証明書の名前は Via と Contact に書くので、内線から引ける名前にする。名前を変えたら koukan を起動し直す)。`tls.certificate.enabled` なら cert-manager が作る |

## values

| 名前 | 中身 |
|---|---|
| `publicUrl`・`oidc.issuer`・`oidc.clientId` | 必須 ([README](../../README.md#環境変数)) |
| `extraEnv` | koukan に足す環境変数 (`EXTENSIONS`・`RING_SECONDS` など) |
| `tls.certificate` | SIP の TLS の証明書を cert-manager で取る。`dnsNames` は外から内線が引く名前 |
| `sip.externalAddress` | 外の内線に SDP で見せる住所 (HGW の静的 IP マスカレード)。IP の住所だけ |
| `httpRoute` | 画面を Gateway API で出す |
| `persistence` | `data` (DB とログインの鍵) と `spool` (留守電・FAX)。どちらも Helm と Argo CD に消させない。`dataSourceRef` で VolSync から戻せる |
| `transcription.enabled` | 留守電と FAX を文字にする。モデルのイメージ (`image.models`) を image volume で付けるので、Kubernetes 1.35 から (それより前は ImageVolume の feature gate) |
| `fsGroup` | 両方の Pod の fsGroup (`fax/` を両方が書く) |
| `deploymentAnnotations` | 証明書や Secret が変わったら入れ替える注釈 (Reloader など)。koukan は内線のクライアント証明書と `client-ca.crt` を起動のときにしか読まない (TLS の証明書は替われば読み直す) |

ほかは [values.yaml](values.yaml)。
