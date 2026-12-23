# 動かす条件と、配布物の確かめ方

## 条件

| | 必須 | 推奨 | 合わないとき |
|---|---|---|---|
| OS | Linux (コンテナ) | Talos か、ほかの Kubernetes のノード | イメージは linux だけ。chart は Linux のノードにしか置かれない |
| CPU | x86-64 (amd64) | | イメージは amd64 だけ。chart は amd64 のノードにしか置かれない。要る命令が無ければ koukan が起動のときに止まる |
| メモリ | koukan に 1 GiB (コンテナの上限も見る。cgroup v2) | 1.5 GiB (chart の既定の上限) | 通話を動かす設定なら、koukan が理由をログに出して起動しない |
| ディスク | DB に 1 GiB、留守電と FAX に置く分 | 留守電と FAX に 10 GiB (chart の既定) | chart は PVC で求める。取れなければ Pod が始まらない |
| Kubernetes | 文字起こしを使うなら 1.35 以上 (それより前は ImageVolume の feature gate) | | モデルのイメージを付けられず、Pod が始まらない |
| 回線 | ひかり電話。ひかり電話対応のホームゲートウェイの内線としてつなぐ ([HGW](hgw.md)) | | 登録できない理由をログに出す |

止まった理由は `kubectl logs` と `kubectl describe pod` で見られる。

## 配布物の確かめ方

イメージと chart は、main の GitHub Actions が組んで署名する ([artifact attestation](https://docs.github.com/ja/actions/concepts/security/artifact-attestations))。[GitHub CLI](https://cli.github.com/) で、このリポジトリで組んだものから替わっていないことを確かめられる。

```sh
# chart (版は入れるもの)
gh attestation verify oci://ghcr.io/danything/charts/koukan:<版> --repo danything/koukan

# イメージ。digest は chart の値にある
helm show values oci://ghcr.io/danything/charts/koukan --version <版>
gh attestation verify oci://ghcr.io/danything/koukan@<digest> --repo danything/koukan
```

- chart は koukan とモデルのイメージを digest で指すので、chart を確かめれば、付いてくるイメージの中身も決まる
- 入れた後は、chart の既定でコンテナのルートが読み取り専用になり、koukan は一般ユーザーで動く (`line: ngn` で足す `line-dhcp` だけは root)。イメージにシェルは無い
- ソースは公開しているので、手を入れて自分で組むこともできる。それにはこの署名は付かない
