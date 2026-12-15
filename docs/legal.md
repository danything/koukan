# 法律と認証

koukan をひかり電話につなぐときの、電気通信事業法まわりの整理です (2026-12-15 に調べたもの。法律の助言ではありません)。

## 今の形 (HGW の内線) で守ること

- 責任分界点は ONU。HGW も koukan も、利用者の「端末設備」([NTT 東 技術参考資料](https://www.ntt-east.co.jp/info-st/katsuyou/2018/temp20-1.pdf)、[ひかり電話 技術参考資料](https://flets-w.com/opt/hikaridenwa/download/hikari_tel6.6.pdf))
- 総務省のガイドラインは「既認定機器を介して接続され、回線に直接つながない機器は認定を要しない」とする ([第 2 版](https://www.soumu.go.jp/main_content/000705080.pdf))。koukan は認定済みの HGW の下にある
- ただし NTT の約款は「終端に接続されている設備を介して」つなぐ自営端末にも、書面の請求と検査を書いている ([約款 別記 5 の 2](https://www.ntt-east.co.jp/tariff/pdf/e13.pdf))。HGW の内線に実際に求めているかは確かめていない
- 端末設備全体として技術基準に合わせる ([約款 38 条の 3](https://www.ntt-east.co.jp/tariff/pdf/e13.pdf)、[JATE Q15](https://www.jate.or.jp/jp/nintei/QandA.html))。koukan では次を守る
  - 110・118・119 の緊急通報を必ず通す ([端末設備等規則 32 条の 6](https://laws.e-gov.go.jp/law/360M50001000031))
  - 自動で掛け直さない (同 32 条の 3 は 3 分間に 2 回まで)
- 無線は使わない。使うなら電波法の技適が要る

## 罰則

- 認定の無い端末を使うことは 69 条 1 項で「検査を受けるまで使ってはならない」とされるが、この条を参照する罰則は無い ([電気通信事業法](https://laws.e-gov.go.jp/law/359AC0000000086) 177〜193 条)。起きうるのは、事業者の検査の要求、取り外し、約款による利用停止 (6 か月以内) や解除
- 罰則があるのは、認定の表示を勝手に付けること (187 条、50 万円以下の罰金) と、通信を妨害すること (同法 180 条、[有線電気通信法](https://laws.e-gov.go.jp/law/328AC0000000096) 13 条)
- 未認定の電話端末をつないだだけで起訴・処分された例は見つからなかった。近いのは「マジックホン」の事件 (最決昭和 61 年 6 月 24 日など) で、罪名は通信の妨害と偽計業務妨害だった

## 認証を取るなら

| 道 | 対象 | 費用 (JATE の手数料、試験の費用は別) |
|---|---|---|
| 技術基準適合認定 (53 条) | 1 台ごと | IP 端末 32,000 円 ([料金表](https://www.jate.or.jp/jp/nintei/pdf/nryoukin2.pdf)) |
| 設計認証 (56 条) | 型式ごと | IP 端末 293,000 円 ([料金表](https://www.jate.or.jp/jp/nintei/pdf/nryoukin1.pdf))。ひかり電話の技術的条件の分が別 ([料金表](https://www.jate.or.jp/jp/nintei/pdf/nryoukin3.pdf)) |
| 自己確認 (63 条) | 製造業者・輸入業者だけ | 届出 |
| ソフトフォン適合検査 | NTT 東西が判定 | 未確認 ([概要](https://www.ntt-east.co.jp/tekigou/s_gaiyou.html)) |

- 認定と認証の対象は物理的な機器。汎用の PC で動くソフトは対象外 ([JATE Q14-3](https://www.jate.or.jp/jp/nintei/QandA.html))。ハードと専用のソフトを一体にすれば対象になる (Q19-1)
- ソフトのままなら NTT 東西のソフトフォン適合検査。Linux の上の Asterisk で ONU に直接つなぐゲートウェイが合格した例がある ([アースワークス iGW-N02](https://ews.jp/works/voice-solution/igw-n02/))
- 2025 年から IP 電話端末は「固定電話端末 (記号 G)」にまとまった ([総務省](https://www.soumu.go.jp/main_content/000985328.pdf))
