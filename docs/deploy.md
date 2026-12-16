# 出すときの手順

クラスタ (Kubernetes、gitops) に chart で出すときにすること。値の意味と Secret のキーは [chart の README](../charts/koukan/README.md)。先に HGW モードで出し、網に直接つなぐ (`line: ngn`) のは適合検査に通ってから。

## HGW モード

1. namespace を作り、PSA を `privileged` にする (`hostNetwork`)
2. IdP (Entra ID) にアプリを登録する。戻り先は `<publicUrl>/login/callback`。アプリのロール `user` (`oidc.role`) を作り、使う人に割り当てる
3. DNS に画面の名前と、内線が引く SIP の名前を足す。SIP の名前は HTTP のプロキシ (CDN) を通さず、ノードの外の住所を指す
4. Secret を作る (暗号化して gitops に置く): `koukan` (`oidc-client-secret`) と `koukan-sip` (`hgw-password`・内線ごとのパスワードとクライアント証明書・`client-ca.crt`)。TLS の証明書は `tls.certificate.enabled` で cert-manager に取らせる (`dnsNames` は 3 の SIP の名前)
5. HGW の画面で koukan の内線を作る ([HGW](hgw.md))
6. chart の Application を置く。版は固定する。主な values:
   - `publicUrl`・`oidc.issuer`・`oidc.clientId`
   - `hgw.address`・`hgw.user`
   - `sip.externalAddress` (外の内線に見せる住所)
   - `tls.certificate`・`httpRoute`
   - `deploymentAnnotations` (Reloader など)
   - `persistence` (戻すなら `dataSourceRef`)
7. 防火壁: 外から 5061/TCP と `RTP_PORTS` (既定 10000〜10039/UDP) を通す。5060/UDP と RTP は HGW (LAN) から。回線の側も同じポートを開ける (静的 IP マスカレード。IPv4 は PPPoE か固定 IP が要る。[設計](architecture.md#外からの接続))
8. 戻せるように、`data` と `spool` の PVC のバックアップ (VolSync など) を置く

## 網に直接つなぐ (段階 5)

1. ノードに ONU の側の NIC を足す。Talos では DHCP も住所も無しで上げ、IPv6 を切る (machine config は [chart の README](../charts/koukan/README.md#動かす前に))。CNI (Cilium の `devices` など) がこの NIC を拾わないことを確かめる
2. values を `line: ngn` と `ngn.interface` (カーネルの NIC の名前) にし、`hgw.*` と Secret の `hgw-password` を消す。網の値は DHCP で受けるので、`NGN_*` は普通は要らない
3. HGW を外したら、HGW のための防火壁の規則を消す
