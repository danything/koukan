// 画面のスクリプト。service worker を入れ、ホームの「この端末に知らせる」で Web Push を購読する
const button = document.querySelector("#push");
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
  // サーバーが購読を失っていても (DB を作り直したときなど) 届くように、開くたびに送り直す (サーバーは上書き)
  if (sub) await post("/push/subscribe", sub.toJSON()).catch(() => {});
  state.textContent = sub ? "この端末に知らせます。" : "この端末には知らせていません。";
  button.textContent = sub ? "知らせるのをやめる" : "この端末に知らせる";
  button.hidden = false;
}

async function start() {
  if (!("serviceWorker" in navigator) || !("PushManager" in window)) {
    if (state) state.textContent = "このブラウザは通知を受けられません (iPhone はホーム画面に追加してから開きます)。";
    return;
  }
  const reg = await navigator.serviceWorker.register("/sw.js");
  if (!button) return;
  await show(reg);
  button.addEventListener("click", async () => {
    button.disabled = true;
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
      state.textContent = `うまくいきませんでした: ${e.message}`;
    } finally {
      button.disabled = false;
    }
  });
}

start();
