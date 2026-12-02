/* MatDown service worker: the app as a PWA – small on purpose.
   - Static files (toolkit, styles, scripts, icons): from the cache first, refreshed in the background.
   - The pages to look at (overview, queue, history, library, a download, an item of the library) come from the network; a copy of the last ones opened is
     kept, so without a network their last state is still shown (read-only in effect: every change needs the network). Other pages without a network: the
     offline page (offline.html) with a button to try again.
   - The live state, the APIs, the MCP server, file content and every change (PUT, POST, DELETE) are never touched. */
const VERSION = 'matdown-v2';
const PAGES = 'md-pages';
const SHELL = [
  '/offline.html', '/js/offline.js', '/matui/matui.css', '/matui/matui.js', '/css/app.css', '/favicon.svg', '/img/icon-192.png', '/img/icon-512.png',
  '/img/logo/matdown-logo.svg', '/img/logo/matdown-logo-dark.svg', '/manifest.webmanifest', '/js/util.js', '/js/status.js', '/js/queue.js', '/js/pwa.js',
];
const MAX_PAGES = 30;

self.addEventListener('install', event => {
  event.waitUntil(caches.open(VERSION).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', event => {
  event.waitUntil(caches.keys()
    .then(keys => Promise.all(keys.filter(k => k !== VERSION && k !== PAGES).map(k => caches.delete(k))))
    .then(() => self.clients.claim()));
});

// signing out clears what was kept for this person (sent by pwa.js)
self.addEventListener('message', event => {
  if (event.data === 'md-clear') {
    event.waitUntil(caches.delete(PAGES));
  }
});

function isStatic(url) {
  return /^\/(matui|css|js|img)\//.test(url.pathname) || url.pathname === '/favicon.svg' || url.pathname === '/manifest.webmanifest' || url.pathname === '/offline.html';
}

function isKeptPage(url) {
  return /^\/(Dashboard|Downloads|Downloads\/History|Library|Search)$/i.test(url.pathname) || /^\/Downloads\/Item\/\d+$/i.test(url.pathname) || /^\/Library\/Edit$/i.test(url.pathname);
}

function trim(cache, max) {
  return cache.keys().then(keys => (keys.length > max ? cache.delete(keys[0]) : undefined));
}

function networkFirst(request, cacheName, max, fallback) {
  return fetch(request).then(response => {
    if (response.ok) {
      const copy = response.clone();
      caches.open(cacheName).then(cache => cache.put(request, copy).then(() => trim(cache, max)));
    }
    return response;
  }).catch(() => caches.open(cacheName).then(cache => cache.match(request)).then(hit => hit || (fallback ? caches.match(fallback) : Response.error())));
}

self.addEventListener('fetch', event => {
  const request = event.request;
  if (request.method !== 'GET') return;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin || url.pathname === '/sw.js' || url.pathname === '/health') return;
  if (/^\/(api|live|mcp|sabnzbd|location-files)(\/|$)/.test(url.pathname)) return;

  if (request.mode === 'navigate') {
    event.respondWith(isKeptPage(url) ? networkFirst(request, PAGES, MAX_PAGES, '/offline.html') : fetch(request).catch(() => caches.match('/offline.html')));
    return;
  }

  // scripts and styles without a version in the address: from the network while there is one, so a new build is used at once
  if (isStatic(url) && !url.search.includes('v=') && /^\/(js|css)\//.test(url.pathname)) { event.respondWith(networkFirst(request, VERSION, 500)); return; }

  if (isStatic(url)) {
    event.respondWith(caches.open(VERSION).then(cache => cache.match(request).then(hit => {
      const fresh = fetch(request).then(response => { if (response.ok) cache.put(request, response.clone()); return response; }).catch(() => hit);
      return hit || fresh;
    })));
  }
});
