# 法律と認証

koukan をひかり電話につなぐときの、電気通信事業法まわりの整理です (2026-12-15 に調べたもの。法律の助言ではありません)。

## 今の形 (HGW の内線) で守ること

- 責任分界点は ONU。HGW も koukan も、利用者の「端末設備」([NTT 東 技術参考資料](https://www.ntt-east.co.jp/info-st/katsuyou/2018/temp20-1.pdf)、[ひかり電話 技術参考資料](https://flets-w.com/opt/hikaridenwa/download/hikari_tel6.6.pdf))
- 総務省のガイドラインは「既認定機器を介して接続され、回線に直接つながない機器は認定を要しない」とする ([第 2 版](https://www.soumu.go.jp/main_content/000705080.pdf))。koukan は認定済みの HGW の下にある
- ただし NTT の約款は「終端に接続されている設備を介して」つなぐ自営端末にも、書面の請求と検査を書いている ([約款 別記 5 の 2](https://www.ntt-east.co.jp/tariff/pdf/e13.pdf))。HGW の内線に実際に求めているかは確かめていない
- 端末設備全体として技術基準に合わせる ([約款 38 条の 3](https://www.ntt-east.co.jp/tariff/pdf/e13.pdf)、[JATE Q15](https://www.jate.or.jp/jp/nintei/QandA.html))。koukan では次を守る
  - 110・118・119 の緊急通報を必ず通す ([端末設備等規則 32 条の 6](https://laws.e-gov.go.jp/law/360M50001000031))
  - 自動で掛け直さない (同 32 条の 3 は、自動の掛け直しが 15 回を超えるなら 3 分間に 2 回まで)
- 無線は使わない。使うなら電波法の技適が要る

## 罰則

- 認定の無い端末を使うことは 69 条 1 項で「検査を受けるまで使ってはならない」とされるが、この条を参照する罰則は無い ([電気通信事業法](https://laws.e-gov.go.jp/law/359AC0000000086) 177〜193 条)。起きうるのは、事業者の検査の要求、取り外し、約款による利用停止 (6 か月以内) や解除
- 罰則があるのは、認定の表示を勝手に付けること (187 条、50 万円以下の罰金) と、通信を妨害すること (同法 180 条、[有線電気通信法](https://laws.e-gov.go.jp/law/328AC0000000096) 13 条)
- 未認定の電話端末をつないだだけで起訴・処分された例は見つからなかった。近いのは「マジックホン」の事件 (最決昭和 61 年 6 月 24 日など) で、罪名は通信の妨害と偽計業務妨害だった

## 認証を取るなら

| 道 | 対象 | 費用 (認定と認証は JATE の手数料で、試験の費用は別) |
|---|---|---|
| 技術基準適合認定 (53 条) | 1 台ごと | IP 端末 32,000 円 ([料金表](https://www.jate.or.jp/jp/nintei/pdf/nryoukin2.pdf)) |
| 設計認証 (56 条) | 型式ごと | IP 端末 293,000 円 ([料金表](https://www.jate.or.jp/jp/nintei/pdf/nryoukin1.pdf))。ひかり電話の技術的条件の分が別 ([料金表](https://www.jate.or.jp/jp/nintei/pdf/nryoukin3.pdf)) |
| 自己確認 (63 条) | 製造業者・輸入業者だけ | 届出 |
| 適合検査 (事業法 52 条・69 条) | 申請ごと。NTT 東西が判定 | 無料 ([NTT 東](https://www.ntt-east.co.jp/tekigou/scheme.html)) |
| ソフトフォン適合検査 | ソフトごと。NTT 東西が判定 | 協力機関の確認が有料。金額は協力機関に問う ([NTT 東](https://www.ntt-east.co.jp/tekigou/s_scheme.html)) |

- 認定と認証の対象は物理的な機器。汎用の PC で動くソフトは対象外 ([JATE Q14-3](https://www.jate.or.jp/jp/nintei/QandA.html))。ハードと専用のソフトを一体にすれば対象になる (Q19-1)
- Linux の上の Asterisk で ONU に直接つなぐゲートウェイが、ソフトフォン適合検査に合格した例がある ([アースワークス iGW-N02](https://ews.jp/works/voice-solution/igw-n02/))
- 2025 年から IP 電話端末は「固定電話端末 (記号 G)」にまとまった ([総務省](https://www.soumu.go.jp/main_content/000985328.pdf))

## ひかり電話に直接つなぐとき

段階 5 ([設計](architecture.md#段階-5-ひかり電話に直接つなぐ)) では、koukan が ONU に直接つながる自営端末になる。認定品でないので、NTT の適合検査に合格するまで使わない ([NTT 東](https://www.ntt-east.co.jp/tekigou/gaiyou.html))。

- 受けるのは固定電話端末の適合検査 (接続請求書兼適合検査申請書 ([固定電話端末用](https://www.ntt-east.co.jp/tekigou/pdf/tekigou_kotei.pdf))。費用は無料 ([NTT 東](https://www.ntt-east.co.jp/tekigou/scheme.html)))。端末設備等規則の条ごとの適合を自分で書いて出す。現品の検査や測定データを求められることがある
- ソフトフォン適合検査 ([NTT 東](https://www.ntt-east.co.jp/tekigou/s_gaiyou.html)) は、ソフトを配る人が配る前に受けるもので、協力機関の確認 (有料) と、配る側の仕組み (動かない機械への入れ込みを防ぐ・入れ込むものの改ざんを防ぐ・使う数を管理するか遠くから止める) が要る。オープンソースや汎用の Linux で動くことだけでは対象から外れない。ひかり電話用のソフトとして配るなら、ONU に直接つなぐ形も HGW の内線の形も対象になる (2026-12 に NTT 東に確かめた)
- 認定の無い端末には、つなぐときに事業者の検査を受ける道もある。自分だけが使う koukan を上の固定電話端末の様式で受けてもらえるかは、まだ決まっていない ([窓口](https://www.ntt-east.co.jp/tekigou/s_scheme.html))
- 回線の設備は NTT 東のもので、検査も NTT 東。申請書は申請者と契約者を別の欄に書く。光コラボの契約者が NTT 東へ直接申し込めるかは、まだ確かめていない
- en光 の約款は自営端末の言葉を定めるが、つなぐ手続きの条は無い。重要事項説明は「HGW 又は同様の機能のある機器が必要」とする。同様の機能のある自前の機器を認めているので、契約先には聞かない。検査は回線の設備を持つ NTT 東が受け持つ
- 試験の中身は記入要領 ([NTT 東](https://www.ntt-east.co.jp/tekigou/pdf/s_kinyu.pdf)) に合わせる。通話でない音の送出電力 (32 条の 8、別表第五号の -3 dBm) は検査で測る。測る場として NTT 東のテストベッド (有償・予約制、光コラボの契約でも使える。[NTT 東](https://business.ntt-east.co.jp/support/development/testbed.html)) がある。検査にかかる期間は公開されていない
