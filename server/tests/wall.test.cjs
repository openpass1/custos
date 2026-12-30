// node --test server/tests/wall.test.cjs
'use strict';
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');
const { Script } = require('node:vm');

// Run the actual wall carousel with a deterministic timer and a one-card viewport.
const source = readFileSync(join(__dirname, '../public/assets/app.js'), 'utf8');
const selector = 'body.wall [data-part="board"]';
const start = source.lastIndexOf('(() => {', source.indexOf(selector));
const script = new Script(source.slice(start, source.indexOf('\n})();', start) + 6));

function wall(machines) {
    const overview = {};
    const grid = {
        style: { setProperty() {} }, classList: { add() {}, remove() {} },
        getBoundingClientRect: () => ({ top: 0, width: 300 }),
        querySelectorAll: () => cards,
    };
    const fleet = { querySelector: key => key === '[data-wall-grid]' ? grid : null };
    const range = { dataset: { template: '{from}-{to}/{all}' } };
    let cards, incidents, timer;
    const list = {
        dataset: { wallList: 'incidents', limit: '3' },
        querySelector: () => range, querySelectorAll: () => incidents,
    };
    overview.querySelectorAll = () => [list];
    const deck = {
        dataset: { seconds: '10', server: 'CUSTOS' },
        querySelector: key => key === '[data-wall-overview]' ? overview : (cards.length ? fleet : null),
    };
    const board = {
        querySelector: () => deck,
        parentElement: { dataset: {}, querySelector: key => key === '[data-wall-server]' ? {} : null },
    };
    const document = Object.assign(new EventTarget(), {
        querySelector: key => key === selector ? board : null,
        documentElement: { clientHeight: 200 }, body: {},
    });
    const refresh = (count = 8, size = machines) => {
        cards = Array.from({ length: size }, (_, i) => ({ dataset: { wallMachine: 'pc' + (i + 1) } }));
        incidents = Array.from({ length: count }, (_, i) => ({ dataset: { wallItem: String(i) } }));
        document.dispatchEvent(new Event('custos:parts'));
    };
    refresh();
    script.runInNewContext({
        document, window: Object.assign(new EventTarget(), { scrollY: 0 }),
        getComputedStyle: () => ({ gridAutoRows: '200px', getPropertyValue: () => '300px' }),
        setTimeout: (callback, ms) => { assert.equal(ms, 10000); timer = callback; return 1; },
        clearTimeout: () => { timer = null; },
    });
    const visible = () => overview.hidden ? cards.find(card => !card.hidden).dataset.wallMachine : range.textContent;
    return {
        refresh, visible, advance: () => { if (timer) timer(); return visible(); },
        hide(hidden) { document.hidden = hidden; document.dispatchEvent(new Event('visibilitychange')); },
    };
}

test('overview-only rotates all incidents, freezing when the tab is hidden', () => {
    const screen = wall(0);
    assert.equal(screen.visible(), '1-3/8');
    assert.equal(screen.advance(), '4-6/8');
    screen.hide(true);
    screen.refresh();
    assert.equal(screen.advance(), '4-6/8');
    screen.hide(false);
    assert.equal(screen.advance(), '7-8/8');
    assert.equal(screen.advance(), '1-3/8');
    screen.refresh(0);
    assert.equal(screen.advance(), '0');
});

test('polls keep the visible group and a long fleet resumes after each two-page break', () => {
    const screen = wall(5);
    for (const expected of ['pc1', 'pc2', '4-6/8', 'pc3', 'pc4', '7-8/8', 'pc5', '1-3/8']) {
        assert.equal(screen.advance(), expected);
        screen.refresh();
        assert.equal(screen.visible(), expected);
    }
    assert.equal(screen.advance(), 'pc1');
    screen.refresh(0, 3);
    assert.equal(screen.advance(), 'pc2');
    assert.equal(screen.advance(), 'pc3');
    screen.refresh(0, 0);
    assert.equal(screen.visible(), '0');
});
