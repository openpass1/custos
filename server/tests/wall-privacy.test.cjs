// node --test server/tests/wall-privacy.test.cjs
'use strict';
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');
const { Script } = require('node:vm');

const source = readFileSync(join(__dirname, '../public/assets/app.js'), 'utf8');
const start = source.lastIndexOf('(() => {', source.indexOf("const wall = block.hasAttribute('data-live-public')"));
const script = new Script(source.slice(start, source.indexOf('\n})();', start) + 6));

// Run the actual polling code with a fake clock and a revoked link. Never send a network request.
async function poll(live) {
    const location = new URL('https://panel.example.test/site/wall?token=CanaryWall&other=CanaryOther');
    const requests = [];
    let reloads = 0;
    let refresh;
    location.reload = () => { reloads++; };
    const block = {
        hasAttribute: key => key === 'data-live-public',
        getAttribute: key => key === 'data-live' ? live : '30',
        querySelector: () => null,
    };
    const document = Object.assign(new EventTarget(), { querySelector: key => key === '[data-live]' ? block : null });
    script.runInNewContext({
        document, window: { location }, URL, URLSearchParams, AbortController,
        setInterval: (callback, ms) => { if (ms === 30000) refresh = callback; },
        setTimeout: () => 1, clearTimeout() {},
        fetch: async (url, options) => {
            requests.push({ url, options });
            return { status: 403 };
        },
    });
    await refresh?.();
    return { requests, reloads };
}

test('wall poll keeps secrets out of the URL and reloads the screen when access is revoked', async () => {
    const { requests, reloads } = await poll('/site/wall/live');
    assert.equal(requests.length, 1);
    const [{ url, options }] = requests;
    assert.equal(url, 'https://panel.example.test/site/wall/live');
    assert.equal(options.headers['X-Custos-Token'], 'CanaryWall');
    assert.equal(options.redirect, 'error');
    assert.equal(options.credentials, 'omit');
    assert.equal(options.cache, 'no-store');
    assert.equal(reloads, 1);
});

test('wall does not forward credentials to a foreign live endpoint', async () => {
    const { requests } = await poll('https://other.example.test/wall/live');
    assert.equal(requests.length, 0);
});
