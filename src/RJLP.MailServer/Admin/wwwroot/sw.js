// Shows notifications sent while webmail is closed, makes webmail installable, and lets a clicked notification bring it forward. Nothing is stored for offline
// use: mail is always fetched from the server.
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));
self.addEventListener('fetch', () => { });
// Sent by the server through the browser's notification service. A tag shared with the open page means one
// notification, not two.
self.addEventListener('push', event => {
  let data = {};
  try { data = event.data.json(); } catch { /* still say that something arrived */ }
  event.waitUntil(self.registration.showNotification(data.title || 'RJLP-Mail',
    { body: data.body || '', tag: data.tag || 'webmail-new', icon: '/mail/icon-192.png' }));
});
self.addEventListener('notificationclick', event => {
  event.notification.close();
  event.waitUntil(self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then(windows =>
    windows.length ? windows[0].focus() : self.clients.openWindow('/mail')));
});
