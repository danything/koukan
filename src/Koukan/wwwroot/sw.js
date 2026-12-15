// service worker。Web Push を受けて知らせを出し、押されたら画面を開くだけ (オフラインのキャッシュはしない)
self.addEventListener("push", (event) => {
  const m = event.data ? event.data.json() : { title: "koukan", body: "", url: "/" };
  event.waitUntil(self.registration.showNotification(m.title, { body: m.body, data: { url: m.url }, icon: "/icon.svg" }));
});

self.addEventListener("notificationclick", (event) => {
  event.notification.close();
  const url = new URL(event.notification.data?.url ?? "/", self.location.origin).href;
  event.waitUntil(
    self.clients.matchAll({ type: "window" }).then((windows) => {
      const open = windows.find((w) => w.url === url);
      return open ? open.focus() : self.clients.openWindow(url);
    }),
  );
});
