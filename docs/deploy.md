# 出すときの手順

クラスタ (Kubernetes、gitops) に chart で出すときにすること。値の意味と Secret のキーは [chart の README](../charts/koukan/README.md)。先に HGW モードで出し、ひかり電話に直接つなぐ (`line: ngn`) のは適合検査に通ってから。

## HGW モード

1. namespace を作り、PSA を `privileged` にする (`hostNetwork`)
2. IdP (Entra ID) にアプリを登録する (gitops の Pulumi で)。戻り先は `<publicUrl>/login/callback`。アプリのロール `user` (`oidc.role`) を作り、使う人に割り当てる
3. DNS に画面の名前と、内線が引く SIP の名前を足す。SIP の名前は CDN を通さず、`sip.externalAddress` (HGW の静的 IP マスカレードの住所) を指す
4. HGW の画面で koukan の内線を作る ([HGW](hgw.md))
5. Secret `koukan` と `koukan-sip` を作り、暗号化して gitops に置く (キーは chart の README)。TLS の証明書は `tls.certificate.enabled` で cert-manager に取らせる (`dnsNames` は 3 の SIP の名前)
6. chart の Application を置く。版は固定し、入れる前に署名を確かめる ([確かめ方](requirements.md#配布物の確かめ方))。values は [chart の README](../charts/koukan/README.md#values)
7. ノードの防火壁と HGW のポートを開ける ([chart の README](../charts/koukan/README.md#動かす前に))
8. 戻せるように、`data` と `spool` の PVC のバックアップ (VolSync など) を置く

## ひかり電話に直接つなぐ (段階 5)

1. ノードに ONU の側の NIC を足す。Talos では DHCP も住所も無しで上げ、IPv6 を切る (machine config は [chart の README](../charts/koukan/README.md#動かす前に))。CNI (Cilium の `devices` など) がこの NIC を拾わないことを確かめる
2. values を `line: ngn` と `ngn.interface` (カーネルの NIC の名前) にし、`hgw.*` と Secret の `hgw-password` を消す。ひかり電話の値は DHCP で受けるので、`NGN_*` は普通は要らない。`sip.externalAddress` と DNS の SIP の名前は、外の内線を受ける新しいアドレスに向け直し、そのアドレスで 5061/TCP と `RTP_PORTS` を開けてノードに通す
3. ノードのファイアウォールで、ONU の側の NIC にひかり電話の SIP サーバからの 5060/UDP と `RTP_PORTS` を通す。HGW を外したら、HGW のための規則を消す
