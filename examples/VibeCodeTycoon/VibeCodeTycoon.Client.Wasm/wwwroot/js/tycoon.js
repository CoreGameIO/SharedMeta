// Small browser helpers for the C# client. localStorage itself is called from C# directly.
window.tycoon = (() => {
    const held = new Map();

    const tryLock = name => new Promise((resolve, reject) => {
        navigator.locks.request(name, { ifAvailable: true }, lock => {
            if (!lock) { resolve(false); return; }
            resolve(true);
            // The lock is held until this promise settles.
            return new Promise(release => held.set(name, release));
        }).catch(reject);
    });

    return {
        // The page being replaced by a reload can hold its lock for a moment longer, hence the retries.
        acquireLock: async name => {
            if (held.has(name)) return true;
            if (!navigator.locks) return false;
            for (let attempt = 0; attempt < 8; attempt++) {
                if (await tryLock(name)) return true;
                await new Promise(r => setTimeout(r, 150));
            }
            return false;
        },
        releaseLock: name => {
            held.get(name)?.();
            held.delete(name);
        },
        keys: prefix => {
            const result = [];
            for (let i = 0; i < localStorage.length; i++) {
                const key = localStorage.key(i);
                if (key.startsWith(prefix)) result.push(key);
            }
            return result;
        },
        language: () => navigator.language || "en",
        watchPage: target => {
            const leaving = () => target.invokeMethod("OnPageHidden");
            document.addEventListener("visibilitychange", () => { if (document.hidden) leaving(); });
            window.addEventListener("pagehide", leaving);
            window.addEventListener("online", () => target.invokeMethodAsync("OnBrowserOnline"));
            window.addEventListener("offline", () => target.invokeMethodAsync("OnBrowserOffline"));
        },
    };
})();
