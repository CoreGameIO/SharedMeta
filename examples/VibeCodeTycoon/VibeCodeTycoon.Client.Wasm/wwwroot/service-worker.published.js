// Caches the whole client on install, so the game starts with no network and no server at all.
self.importScripts('./service-worker-assets.js');
self.addEventListener('install', event => event.waitUntil(onInstall()));
self.addEventListener('activate', event => event.waitUntil(onActivate()));
self.addEventListener('fetch', event => event.respondWith(onFetch(event)));

const cachePrefix = 'vibecode-tycoon-';
const cacheName = `${cachePrefix}${self.assetsManifest.version}`;
const include = [/\.dll$/, /\.pdb$/, /\.wasm$/, /\.html$/, /\.js$/, /\.json$/, /\.css$/, /\.woff2?$/, /\.png$/, /\.jpe?g$/, /\.webp$/, /\.svg$/, /\.ico$/, /\.blat$/, /\.dat$/, /\.webmanifest$/];
const exclude = [/^service-worker\.js$/];
const manifestUrls = self.assetsManifest.assets.map(asset => new URL(asset.url, self.registration.scope).href);

async function onInstall() {
    const requests = self.assetsManifest.assets
        .filter(asset => include.some(pattern => pattern.test(asset.url)))
        .filter(asset => !exclude.some(pattern => pattern.test(asset.url)))
        .map(asset => new Request(asset.url, { integrity: asset.hash, cache: 'no-cache' }));
    const cache = await caches.open(cacheName);
    await cache.addAll(requests);
}

async function onActivate() {
    const keys = await caches.keys();
    await Promise.all(keys
        .filter(key => key.startsWith(cachePrefix) && key !== cacheName)
        .map(key => caches.delete(key)));
}

async function onFetch(event) {
    // SignalR negotiation and other API calls go to the network.
    if (event.request.method !== 'GET' || new URL(event.request.url).pathname.startsWith('/meta'))
        return fetch(event.request);

    // Every navigation is answered with the application page, unless it opens a file itself.
    const wantsPage = event.request.mode === 'navigate' && !manifestUrls.includes(event.request.url);
    const cache = await caches.open(cacheName);
    const cached = await cache.match(wantsPage ? 'index.html' : event.request);
    return cached || fetch(event.request);
}
