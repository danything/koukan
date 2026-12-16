# 出すときの手順

クラスタ (Kubernetes、gitops) に chart で出すときにすること。値の意味と Secret のキーは [chart の README](../charts/koukan/README.md)。先に HGW モードで出し、網に直接つなぐ (`line: ngn`) のは適合検査に通ってから。

## HGW モード

1. namespace を作り、PSA を `privileged` にする (`hostNetwork`)
2. IdP (Entra ID) にアプリを登録する。戻り先は `<publicUrl>/login/callback`。アプリのロール `user` (`oidc.role`) を作り、使う人に割り当てる
3. DNS に画面の名前と、内線が引く SIP の名前を足す。SIP の名前は HTTP のプロキシ (CDN) を通さず、ノードの外の住所を指す
4. Secret を作る (暗号化して gitops に置く): `koukan` (`oidc-client-secret`) と `koukan-sip` (`hgw-password`・内線ごとのパスワードとクライアント証明書・`client-ca.crt`)。TLS の証明書は `tls.certificate.enabled` で cert-manager に取らせる (`dnsNames` は 3 の SIP の名前)
5. HGW の画面で koukan の内線を作る ([HGW](hgw.md))
6. chart の Application を置く。版は固定する。values は [chart の README](../charts/koukan/README.md#values)
7. ノードの防火壁と HGW のポートを開ける ([chart の README](../charts/koukan/README.md#動かす前に))
8. 戻せるように、`data` と `spool` の PVC のバックアップ (VolSync など) を置く

## 網に直接つなぐ (段階 5)

1. ノードに ONU の側の NIC を足す。Talos では DHCP も住所も無しで上げ、IPv6 を切る (machine config は [chart の README](../charts/koukan/README.md#動かす前に))。CNI (Cilium の `devices` など) がこの NIC を拾わないことを確かめる
2. values を `line: ngn` と `ngn.interface` (カーネルの NIC の名前) にし、`hgw.*` と Secret の `hgw-password` を消す。網の値は DHCP で受けるので、`NGN_*` は普通は要らない。`sip.externalAddress` は外の内線を受ける新しい住所に変える (HGW の静的 IP マスカレードの住所なので)
3. ノードの防火壁で、ONU の側の NIC に網の SIP サーバからの 5060/UDP と RTP を通す。HGW を外したら、HGW のための規則を消す
