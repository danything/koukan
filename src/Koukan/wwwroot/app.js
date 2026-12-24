// 画面のスクリプト。service worker を入れ、設定の「この端末に知らせる」(スイッチ) で Web Push を購読する。FAX を送るフォームも受け持つ
const toggle = document.querySelector("#push");
const state = document.querySelector("#push-state");

function base64url(s) {
  const b = atob(s.replace(/-/g, "+").replace(/_/g, "/"));
  return Uint8Array.from(b, (c) => c.charCodeAt(0));
}

async function post(path, body) {
  const res = await fetch(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  if (!res.ok) throw new Error(`${path}: ${res.status}`);
}

async function show(reg) {
  const sub = await reg.pushManager.getSubscription();
  const endpoint = document.querySelector("input[name=endpoint]");
  if (endpoint) endpoint.value = sub?.endpoint ?? "";
  // サーバーが購読を失っていても (ログアウトの後や DB を作り直したときなど) 届くように、どの画面でも開くたびに送り直す (サーバーは上書き)
  if (sub) await post("/push/subscribe", sub.toJSON()).catch(() => {});
  if (!toggle) return;
  toggle.checked = Boolean(sub);
  state.textContent = "留守電と FAX が届いたら知らせます。";
  toggle.disabled = false;
}

async function start() {
  if (!("serviceWorker" in navigator) || !("PushManager" in window)) {
    if (state) state.textContent = "このブラウザは通知を受けられません (iPhone はホーム画面に追加すると使えます)。";
    return;
  }
  const reg = await navigator.serviceWorker.register("/sw.js");
  await show(reg);
  if (!toggle) return;
  toggle.addEventListener("change", async () => {
    toggle.disabled = true;
    try {
      const sub = await reg.pushManager.getSubscription();
      if (sub) {
        await post("/push/unsubscribe", { endpoint: sub.endpoint });
        await sub.unsubscribe();
      } else {
        const key = await (await fetch("/push/key")).text();
        const fresh = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: base64url(key) });
        try {
          await post("/push/subscribe", fresh.toJSON());
        } catch (e) {
          // サーバーに残せなければ、ブラウザの購読も残さない (届かないのに「知らせます」と出さない)
          await fresh.unsubscribe();
          throw e;
        }
      }
      await show(reg);
    } catch (e) {
      // ブラウザの英語は出さない (コンソールにだけ残す)
      console.error(e);
      state.textContent = Notification.permission === "denied" ? "端末の設定で通知を許可してください。" : "うまくいきませんでした。";
      // スイッチを実際の購読に戻す
      toggle.checked = Boolean(await reg.pushManager.getSubscription());
      toggle.disabled = false;
    }
  });
}

start().catch((e) => {
  console.error(e);
  if (state) state.textContent = "通知の準備ができませんでした。";
});

// 開いたままの画面も、1 日たって戻ってきたら読み直す (ログインが切れていて、留守電を聞けないので)
const opened = Date.now();
document.addEventListener("visibilitychange", () => {
  if (!document.hidden && Date.now() - opened > 24 * 60 * 60 * 1000) location.reload();
});

// FAX を送るフォーム。画像は canvas で JPEG にして送る (透けたところは白)。長い辺は 2400 点まで (FAX の幅は 1728 点)
const faxForm = document.querySelector("#fax-send");
const MAX_BYTES = 20 * 1024 * 1024;

// 画面にそのまま出せる日本語の失敗 (ブラウザの英語の例外と分ける)
class Shown extends Error {}

async function toJpeg(file) {
  const bitmap = await createImageBitmap(file);
  const scale = Math.min(1, 2400 / Math.max(bitmap.width, bitmap.height));
  const canvas = document.createElement("canvas");
  canvas.width = Math.round(bitmap.width * scale);
  canvas.height = Math.round(bitmap.height * scale);
  const ctx = canvas.getContext("2d");
  ctx.fillStyle = "#fff";
  ctx.fillRect(0, 0, canvas.width, canvas.height);
  ctx.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
  bitmap.close();
  return new Promise((resolve, reject) =>
    canvas.toBlob((b) => (b ? resolve(b) : reject(new Shown("画像を JPEG にできませんでした"))), "image/jpeg", 0.9),
  );
}

faxForm?.addEventListener("submit", async (event) => {
  event.preventDefault();
  const state = document.querySelector("#fax-state");
  const submit = faxForm.querySelector("button[type=submit]");
  const data = new FormData(faxForm);
  const file = data.get("file");
  submit.disabled = true;
  try {
    if (file.type.startsWith("image/")) {
      state.textContent = "画像を JPEG にしています…";
      data.set("file", await toJpeg(file), "image.jpg");
    }
    if (data.get("file").size > MAX_BYTES) throw new Shown("ファイルが大きすぎます (20 MB まで)");
    state.textContent = "送る準備をしています…";
    const res = await fetch(faxForm.action, { method: "POST", body: data });
    if (!res.ok) {
      const text = await res.text();
      // 本文を出すのは koukan が返す 400 だけ (前に置いたプロキシの英語や HTML を出さない)
      if (res.status === 401) throw new Shown("ログインが切れました。ページを読み込み直してください");
      if (res.status === 413) throw new Shown("ファイルが大きすぎます (20 MB まで)");
      throw res.status === 400 && text ? new Shown(text) : new Error(`${res.status}`);
    }
    location.href = "/fax";
  } catch (e) {
    console.error(e);
    state.textContent = e instanceof Shown ? `送れませんでした: ${e.message}` : "送れませんでした。";
    // 戻すのは失敗のときだけ (うまくいったら一覧へ移るまで押させない)
    submit.disabled = false;
  }
});
