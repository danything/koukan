# koukan の Helm chart

koukan を 1 つの Deployment で動かす。形は [設計](../../docs/architecture.md) の「構成」。

```sh
helm install koukan oci://ghcr.io/danything/charts/koukan -n koukan -f values.yaml
```

chart は main で chart かイメージが変わるたびに出る (版は `0.1.<実行の番号>`。[chart.yml](../../.github/workflows/chart.yml))。koukan とモデルのイメージは、出したときの `latest` の digest で固定してあるので、上げるのは chart の版だけでよい。

## 動かす前に

- 要る機械と、chart とイメージの署名の確かめ方は [動かす条件](../../docs/requirements.md)
- **namespace の PSA は `privileged`。** Pod は `hostNetwork` (SIP と RTP を NAT させない) で、baseline に通らない
- ノードで待つポート: `port` (既定 8080。平文の HTTP なので、使うのは Gateway の HTTPS から)・5060/UDP (HGW の SIP。LAN だけ)・5061/TCP (内線の TLS)・10000〜10039/UDP (RTP。内線の側と HGW の側)。ノードの防火壁と HGW の静的 IP マスカレードはこれに合わせる ([設計](../../docs/architecture.md#外からの接続))
- HGW の内線の設定に koukan を足しておく (`hgw.user` とパスワード。[HGW](../../docs/hgw.md))
- `line: ngn` なら、ノード (Talos) で ONU の側の NIC を DHCP も住所も無しで上げ、IPv6 を切っておく (下)。この NIC と表 231 は koukan だけが使う (ほかの機械にこの NIC で DHCP をさせない)。IPv4 の住所は `line-dhcp` が付け外しし、始めるときに前の残りを消す。経路はノードの main の表に入れず表 231 に入れ、受けた住所から出るものとこの NIC に縛ったものだけが引く (規則の優先度 1000。表に無い宛先は届かない)。網が何を渡してもノードのほかの通信は変わらない

Talos の machine config (MAC と `enp3s0` は例。`ngn.interface` には `talosctl get links` のカーネルの名前を書く。Talos は自分の付けた住所と経路しか消さないので、`line-dhcp` の付けたものと取り合わない):

```yaml
# 既存の machine: に足す。網の RA で IPv6 の住所と既定経路が付かないように。sysctl はカーネルの名前で書く (別名は使えない)
machine:
  sysctls:
    net.ipv6.conf.enp3s0.disable_ipv6: "1"
---
apiVersion: v1alpha1
kind: LinkAliasConfig
name: ngn0
selector:
  match: mac(link.permanent_addr) == "aa:bb:cc:dd:ee:ff"
---
# 上げるだけ。DHCPv4Config・DHCPv6Config は置かない。リンクの設定が 1 つでもあると Talos は書いたリンクでしか DHCP をしないので、LAN の NIC にも設定 (静的か DHCPv4Config) が要る
apiVersion: v1alpha1
kind: LinkConfig
name: ngn0
up: true
```
- Secret は chart の外で作る:

| Secret (values) | キー |
|---|---|
| `secrets.koukan` (`koukan`) | `oidc-client-secret` |
| `secrets.sip` (`koukan-sip`) | `hgw-password` (HGW の内線のパスワード)・`password-201` など内線ごとのパスワード (長いランダム)・`client-ca.crt` (内線のクライアント証明書を出す自前の CA)・`cert-201.crt` など内線ごとのクライアント証明書 (端末ごとに並べる) |
| `tls.secretName` (`koukan-sip-tls`) | `tls.crt`・`tls.key` (内線の TLS。無いと koukan は起動しない。証明書の名前は Via と Contact に書くので、内線から引ける名前にする。名前を変えたら koukan を起動し直す)。`tls.certificate.enabled` なら cert-manager が作る |

## values

| 名前 | 中身 |
|---|---|
| `publicUrl`・`oidc.issuer`・`oidc.clientId` | 必須 ([README](../../README.md#環境変数)) |
| `line` | `hgw` (既定) か `ngn` (段階 5。適合検査に合格するまで使わない) |
| `hgw.address`・`hgw.user` | `line: hgw` なら必須。HGW の LAN の住所と、HGW に設定した koukan の内線の番号 |
| `ngn.interface` | `line: ngn` なら必須。ONU の側の NIC。Pod に sidecar の `line-dhcp` (root と NET_ADMIN・NET_RAW) が付き、この NIC に網の住所を付ける |
| `extraEnv` | koukan に足す環境変数 (`EXTENSIONS`・`RING_SECONDS` など) |
| `tls.certificate` | SIP の TLS の証明書を cert-manager で取る。`dnsNames` は外から内線が引く名前 |
| `sip.externalAddress` | 外の内線に SDP で見せる住所 (HGW の静的 IP マスカレード)。IP の住所だけ |
| `httpRoute` | 画面を Gateway API で出す |
| `persistence` | `data` (DB とログインの鍵) と `spool` (留守電・FAX)。どちらも Helm と Argo CD に消させない。`dataSourceRef` で VolSync から戻せる |
| `transcription.enabled` | 留守電と FAX を文字にする。モデルのイメージ (`image.models`) を image volume で付けるので、Kubernetes 1.35 から (それより前は ImageVolume の feature gate) |
| `fsGroup` | Pod の fsGroup |
| `deploymentAnnotations` | 証明書や Secret が変わったら入れ替える注釈 (Reloader など)。koukan は内線のクライアント証明書と `client-ca.crt` を起動のときにしか読まない (TLS の証明書は替われば読み直す) |

ほかは [values.yaml](values.yaml)。
