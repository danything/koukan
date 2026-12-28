# 接続の構成図

外線のつなぎ方は 2 つあり、chart の `line` で選ぶ。青い破線の中が koukan のソフトで、ブラウザに出る画面 (PWA) も koukan が配る。印刷は横向きが読みやすい。くわしくは[設計](architecture.md)と[出すときの手順](deploy.md)。

## ONU に直接つなぐ形

![ONU の先のスイッチに、ルーターと、koukan の動く機械の ONU の側の NIC をつなぐ。line-dhcp がひかり電話から DHCP で IP・SIP サーバ・番号を受け、koukan がひかり電話と SIP と RTP で話す](images/connection-onu.svg)

適合検査に合格するまで、本物の回線にはつながない ([法律と認証](legal.md#ひかり電話に直接つなぐとき))。

## ホームゲートウェイ (HGW) の内線としてつなぐ形

![ONU の先に HGW があり、その LAN に koukan の動く機械をつなぐ。koukan は HGW の内線として登録し、HGW と SIP と RTP で話す](images/connection-hgw.svg)
