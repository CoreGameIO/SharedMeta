// Development: always fetch from the network, so that a rebuild is visible at once.
// The published build uses service-worker.published.js, which makes the page open without a network.
self.addEventListener('fetch', () => { });
