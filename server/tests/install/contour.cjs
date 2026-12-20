// Replay the HTML, live response and assets from upgrade.sh. No access to a running site is needed.
const assert = require('node:assert/strict');
const path = require('node:path');
const { chromium } = require('playwright-core');

async function check(browser, reducedMotion) {
    const page = await browser.newPage({ reducedMotion });
    page.setDefaultTimeout(5000);
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    const routes = new Map([
        ['/', 'dashboard.html'], ['/assets/app.css', 'app.css'], ['/assets/app.js', 'app.js'],
        ['/dashboard/live', 'live.json'], ['/updates', 'updates.html'],
        ['/task', 'task-1.html'], ['/assets/vendor/chart.umd.min.js', 'chart.umd.min.js'],
    ]);
    await page.route('**/*', route => {
        const file = routes.get(new URL(route.request().url()).pathname);
        return file ? route.fulfill({ path: path.join(process.argv[2], file) }) : route.abort();
    });
    await page.goto('http://panel.test/');
    const filter = page.locator('.fleet [data-filter=attention]');
    const details = page.locator('tr[data-flags~=attention] .fleet-toggle').first();
    const history = page.locator('[data-fleet-history]');
    const revision = page.locator('[data-fleet-revision]');
    const before = await revision.getAttribute('data-fleet-revision');
    await filter.press('Enter');
    await details.press('Enter');

    // A detail row spans all 30 days. Hidden columns used to squash the remaining dates into a few pixels.
    for (const width of [1440, 1024, 721, 720, 481, 480, 320, 390]) {
        await page.setViewportSize({ width, height: 844 });
        const widths = await page.locator('.heat-day:visible').evaluateAll(days => days.map(el => el.offsetWidth));
        assert.equal(widths.length, width <= 480 ? 5 : width <= 720 ? 6 : 14);
        assert.ok(Math.min(...widths) >= 21, 'Overlapping dates at ' + width + 'px');
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        assert.ok(await page.locator('.fleet-reasons').first().isVisible());
    }

    await history.press('Enter');
    const wrap = page.locator('.fleet .table-wrap');
    assert.ok(await wrap.evaluate(el => el.scrollLeft > 0 && el.scrollLeft === el.scrollWidth - el.clientWidth),
        'The full history must open at the most recent day');
    await wrap.evaluate(el => { el.scrollLeft = 240; });
    const poll = page.waitForRequest('**/dashboard/live');
    await page.evaluate(() => document.dispatchEvent(new CustomEvent('custos:refresh')));
    assert.equal((await poll).headers()['x-custos-fleet'], before);
    await page.waitForFunction(old => document.querySelector('[data-fleet-revision]').dataset.fleetRevision !== old, before);
    assert.equal(await filter.getAttribute('aria-pressed'), 'true');
    assert.equal(await details.getAttribute('aria-expanded'), 'true');
    assert.equal(await history.getAttribute('aria-pressed'), 'true');
    assert.equal(await page.locator('.heat-day:visible').count(), 30);
    assert.equal(await wrap.evaluate(el => el.scrollLeft), 240);
    await page.goto('http://panel.test/updates');
    const uploads = page.locator('input[name=package][data-upload-limit]');
    assert.equal(await uploads.count(), 2);
    for (const input of await uploads.all()) {
        // The old setup keeps its 100 MiB limit on upgrade. Exercise both boundaries without sending a ZIP.
        assert.equal(await input.getAttribute('data-upload-limit'), String(100 * 1024 * 1024));
        const checks = await input.evaluate(el => {
            const select = size => {
                const list = new DataTransfer();
                list.items.add(new File(['test'], 'agent.zip'));
                el.files = list.files;
                Object.defineProperty(el.files[0], 'size', { value: size });
                el.dispatchEvent(new Event('change', { bubbles: true }));
                return el.validationMessage;
            };
            const limit = Number(el.dataset.uploadLimit);
            const rejected = select(limit + 1);
            const accepted = select(limit);
            select(limit + 1);
            el.form.reset();
            return [rejected.includes('upload_max_filesize'), accepted, el.validity.customError];
        });
        assert.deepEqual(checks, [true, '', false]);
    }
    // Keep the tab open as a second and third result arrive, then age the history back below two points.
    await page.goto('http://panel.test/task');
    const charts = page.locator('[data-part="task-charts"]');
    assert.match(await charts.locator('h2').innerText(), /\(1\)/);
    assert.equal(await charts.locator('canvas').count(), 0);
    for (const n of [2, 3, 1]) {
        routes.set('/task', 'task-' + n + '.html');
        const request = page.waitForRequest('**/task');
        await page.evaluate(() => document.dispatchEvent(new CustomEvent('custos:refresh')));
        assert.equal((await request).headers()['x-custos-live'], '1');
        await charts.locator('h2').filter({ hasText: '(' + n + ')' }).waitFor();
        const points = await charts.evaluate(part => {
            const canvases = [...part.querySelectorAll('canvas')];
            const current = canvases.map(canvas => Chart.getChart(canvas));
            document.dispatchEvent(new CustomEvent('custos:parts'));
            return {
                instances: Object.keys(Chart.instances).length,
                stable: canvases.every((canvas, i) => Chart.getChart(canvas) === current[i]),
                data: current.map(chart => [...chart.data.datasets[0].data]),
            };
        });
        const series = scale => Array.from({ length: n }, (_, i) => (i + 1) * scale);
        assert.deepEqual(points, {
            instances: n < 2 ? 0 : 3, stable: true,
            data: n < 2 ? [] : [series(100), series(10), series(1)],
        });
    }
    // On a tab opened with existing charts, the first unchanged poll must keep the original canvases.
    routes.set('/task', 'task-3.html');
    await page.goto('http://panel.test/task');
    const canvas = await charts.locator('canvas').first().elementHandle();
    await page.evaluate(() => {
        // Make an unrelated part visibly different so we can wait for this specific poll to finish.
        document.querySelector('[data-part="head"]').appendChild(document.createElement('span')).id = 'poll-marker';
        document.dispatchEvent(new CustomEvent('custos:refresh'));
    });
    await page.locator('#poll-marker').waitFor({ state: 'detached' });
    assert.ok(await canvas.evaluate(el => el.isConnected && !!Chart.getChart(el)));
    assert.deepEqual(errors, []);
    await page.close();
    console.log('Contour (' + reducedMotion + '): live dashboard, task charts and both upload limits verified.');
}

(async () => {
    const browser = await chromium.launch({ executablePath: process.argv[3] });
    try {
        await check(browser, 'reduce');
        await check(browser, 'no-preference');
    } finally {
        await browser.close();
    }
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
