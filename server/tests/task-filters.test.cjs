// node --test server/tests/task-filters.test.cjs
'use strict';
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');
const { Script } = require('node:vm');

const script = new Script(readFileSync(join(__dirname, '../public/assets/task-filters.js'), 'utf8'));

// Run the actual deferred script with only the editor controls available.
function editor() {
    const form = new EventTarget();
    const sources = Object.assign(new EventTarget(), {
        childElementCount: 0, kinds: [], ssh: false,
        querySelectorAll: () => sources.kinds.map(value => ({ value })),
        querySelector: () => sources.ssh,
    });
    const scrolls = [];
    const actions = { top: 620, getBoundingClientRect: () => actions };
    const window = { innerHeight: 840, scrollBy: ({ top }) => scrolls.push(top) };
    form.querySelector = key => key === '.sticky-buttons' ? actions : sources;
    const inputs = new Map(['include', 'exclude', 'exclude_dirs'].map(key => ['filters[' + key + ']', new EventTarget()]));
    form.elements = { namedItem: name => inputs.get(name) };
    const path = Object.assign(new EventTarget(), { form, setAttribute() {}, removeAttribute() {} });
    const button = new EventTarget();
    const output = { dataset: {}, bottom: 410, getBoundingClientRect: () => output };
    const messages = Object.fromEntries(['pass', 'matched', 'include', 'exclude', 'folder', 'absolute', 'invalid', 'unsupported']
        .map(key => [key, key + ' {mask}']));
    const controls = { '[data-filter-path]': path, '[data-filter-run]': button, '[data-filter-result]': output };
    const box = { hidden: true, hasAttribute: () => false, dataset: { filterCheck: JSON.stringify(messages) }, querySelector: key => controls[key] };
    script.runInNewContext({
        window,
        document: { querySelector: key => key === '[data-filter-check]' ? box : null },
        MutationObserver: class { observe() {} },
    });
    assert.equal(box.hidden, false);
    function check(file, include = '', exclude = '', folders = '') {
        path.value = file;
        const lists = [include, exclude, folders];
        for (const field of inputs.values()) field.value = lists.shift();
        button.dispatchEvent(new Event('click'));
        return output.dataset.state;
    }
    return { check, path, inputs, output, box, sources, window, scrolls };
}

test('only scroll when the save bar or the phone keyboard covers the result', () => {
    const { check, output, window, scrolls } = editor();
    check('file.txt');
    assert.deepEqual(scrolls, []);
    output.bottom = 700;
    check('file.txt');
    assert.deepEqual(scrolls, [92]);
    window.visualViewport = { offsetTop: 10, height: 440 };
    output.bottom = 560;
    check('file.txt');
    assert.deepEqual(scrolls, [92, 122]);
});

test('only folder walks have a verdict, including after a source changes kind', () => {
    const { box, sources, output, check } = editor();
    check('file.txt');
    sources.childElementCount = 1;
    for (const kind of ['file', 'folder', 'unc']) {
        sources.kinds = [kind];
        sources.dispatchEvent(new Event('change'));
        assert.equal(box.hidden, kind === 'file');
        assert.equal(output.dataset.state, undefined);
    }
    sources.ssh = true;
    sources.dispatchEvent(new Event('change'));
    assert.equal(box.hidden, true);
});

test('file name masks, inclusion before exclusion, literal semicolons and Unicode line endings', () => {
    const { check, output } = editor();
    assert.equal(check('Docs/report.docx'), 'pass');
    assert.equal(check('Docs/Report.XLSX', ' *.pdf \r\n\r*.xlsx\n'), 'pass');
    assert.equal(output.textContent, 'matched *.xlsx');
    assert.equal(check('Docs/Report.XLSX', '*.pdf', '*.xlsx'), 'include');
    assert.equal(check('Docs/~$Report.XLSX', '*.xlsx', '~$*\n*.tmp'), 'exclude');
    assert.equal(output.textContent, 'exclude ~$*');
    assert.equal(check('фото/Май.JPG', '*.pdf\u0085Архив/*.xlsx\u2028ФОТО/???.jpg\u2029*.zip'), 'pass');
    assert.equal(check('Résumé.TXT', 'RÉSUMÉ.txt'), 'pass');
    assert.equal(check('🌲.jpg', '?.jpg'), 'include');
    assert.equal(check('🌲.jpg', '??.jpg'), 'pass');
    assert.equal(check('a.txt', '*.txt;*.jpg'), 'include');
    assert.equal(check('a;b', 'a;b'), 'pass');
    assert.equal(check('x', '[x]'), 'include');
    assert.equal(check('README', '*.*'), 'include');
});

test('relative masks cross separators and excluded parent folders stop traversal first', () => {
    const { check, output } = editor();
    assert.equal(check('Archive/sub/x.zip', '', 'archive\\*.zip'), 'exclude');
    assert.equal(check('Other\\x.zip', '', 'Archive/*.zip'), 'pass');
    assert.equal(check('a/b/c', 'a?b/c'), 'pass');
    assert.equal(check('projects/Old/file', '', '', 'Projects\\old'), 'folder');
    assert.equal(check('Other/Old/file', '', '', 'Projects\\old'), 'pass');
    assert.equal(check('web/node_modules/bin/cache.TMP', '*.txt', '*.tmp', 'node_modules\nbin'), 'folder');
    assert.equal(output.textContent, 'folder node_modules');
    assert.equal(check('bin/tool', '', '', 'bin/'), 'folder');
    assert.equal(check('web/bin/tool', '', '', 'bin/'), 'pass');
    assert.equal(check('web/bin', '', '', 'bin'), 'pass');
});

test('no verdict for absolute masks, ambiguous expressions or invalid relative paths', () => {
    const { check } = editor();
    for (const mask of ['D:\\Data\\Secret\\*', '\\\\nas\\data', '/site/*.tmp']) {
        assert.equal(check('Secret/key.txt', '', mask), 'absolute');
    }
    for (const path of ['', '/x', 'D:\\x', 'a//file', '../doc', 'sub/./file', 'dir/', '*.jpg']) {
        assert.equal(check(path), 'invalid');
    }
    assert.equal(check('a/b', '*/b'), 'unsupported');
    assert.equal(check('straße', 'STRASSE'), 'unsupported');
    assert.equal(check('a', '*'.repeat(70000)), 'unsupported');
});

test('Enter checks locally, editing any mask or the sample clears the result', () => {
    const { check, path, inputs, output } = editor();
    check('file.txt', '*.tmp');
    inputs.get('filters[include]').value = '*.txt';
    for (const field of [path, ...inputs.values()]) {
        field.dispatchEvent(new Event('input'));
        assert.equal(output.textContent, '');
        assert.equal(output.dataset.state, undefined);
        const enter = Object.assign(new Event('keydown', { cancelable: true }), { key: 'Enter' });
        path.dispatchEvent(enter);
        assert.equal(enter.defaultPrevented, true);
        assert.equal(output.dataset.state, 'pass');
    }
    assert.equal(inputs.get('filters[include]').value, '*.txt');
});
