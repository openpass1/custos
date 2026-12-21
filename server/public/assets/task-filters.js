// Preview the three mask lists for a file found while walking a source folder.
// Mirrors Custos.Core/Backup/FileFilter.cs and SourceScanner.cs, without reading the file.
'use strict';
(() => {
    const box = document.querySelector('[data-filter-check]');
    if (!box) return;
    const messages = JSON.parse(box.dataset.filterCheck);
    const sample = box.querySelector('[data-filter-path]');
    const result = box.querySelector('[data-filter-result]');
    const actions = sample.form.querySelector('.sticky-buttons');
    const fields = ['include', 'exclude', 'exclude_dirs'].map(key =>
        sample.form.elements.namedItem('filters[' + key + ']'));

    // FileSystemName.MatchesSimpleExpression works on UTF-16 units. Both wildcards
    // can consume a separator. Never compile user-supplied masks into a regexp.
    function matches(pattern, value) {
        let p = 0, v = 0, star = -1, restart = 0;
        while (v < value.length) {
            if (pattern[p] === '*') {
                star = ++p;
                restart = v;
            } else if (pattern[p] === '?' || pattern[p] === value[v]) {
                p++;
                v++;
            } else if (star >= 0) {
                p = star;
                v = ++restart;
            } else {
                return false;
            }
        }
        while (pattern[p] === '*') p++;
        return p === pattern.length;
    }

    // Decline ambiguous Unicode mappings, including expansions such as ß to SS.
    // Keep common Latin, Greek and Cyrillic casing, plus uncased characters.
    function fold(value) {
        if (/[\u0000-\u001f\u007f\u0131\u017f\ufeff]/.test(value)) return null;
        for (const c of value) {
            if (c.codePointAt(0) > 0x052f && c.toLowerCase() !== c.toUpperCase()) return null;
        }
        const upper = value.toUpperCase();
        return upper.length === value.length ? upper : null;
    }

    function preview(file, lists) {
        if (file.length > 4096) return { state: 'unsupported' };
        const path = file.replaceAll('\\', '/');
        const parts = path.split('/');
        if (!path.trim() || path[1] === ':' || /[*?]/.test(path)
            || parts.some(part => !part || part === '.' || part === '..')) return { state: 'invalid' };

        // Bound the work on a paste, including testing every ancestor against directory masks.
        const work = lists[0].length + lists[1].length + lists[2].length * parts.length;
        if (work * path.length > 4000000 || work > 65536) return { state: 'unsupported' };
        const value = fold(path);
        if (value === null) return { state: 'unsupported' };
        const rules = [];
        for (const list of lists) {
            const group = [];
            // TaskForm::filters splits Unicode line breaks. A semicolon is literal.
            for (const line of list.split(/\r\n|[\n\r\v\f\u0085\u2028\u2029]/)) {
                // .NET trims Unicode whitespace, whereas JS trim() would also remove U+FEFF.
                if (line.includes('\ufeff')) return { state: 'unsupported' };
                const mask = line.trim();
                if (!mask) continue;
                const text = mask.replaceAll('\\', '/');
                const usePath = text.includes('/');
                if (usePath && (text.startsWith('/') || text[1] === ':')) return { state: 'absolute' };
                if (text.includes('//')) return { state: 'unsupported' };
                // Decide name vs path before trimming, so "bin/" means a top-level folder.
                const pattern = fold(text.endsWith('/') ? text.slice(0, -1) : text);
                // A sole leading star triggers .NET's literal suffix fast path. Escaped
                // separators in that suffix do not behave like ordinary separators.
                if (pattern === null || (pattern.includes('/') && /^\*[^*?]*$/.test(pattern))) return { state: 'unsupported' };
                group.push({ mask, pattern, usePath });
            }
            rules.push(group);
        }

        const [include, exclude, folders] = rules;
        const first = (group, relative, name) => group.find(rule => matches(rule.pattern, rule.usePath ? relative : name));
        let start = 0;
        for (let end = value.indexOf('/'); end >= 0; end = value.indexOf('/', start)) {
            const folder = first(folders, value.slice(0, end), value.slice(start, end));
            if (folder) return { state: 'folder', mask: folder.mask };
            start = end + 1;
        }
        const name = value.slice(start);
        const allowed = first(include, value, name);
        if (include.length && !allowed) return { state: 'include' };
        const skipped = first(exclude, value, name);
        if (skipped) return { state: 'exclude', mask: skipped.mask };
        return { state: 'pass', mask: allowed?.mask };
    }

    const clear = () => {
        result.textContent = '';
        delete result.dataset.state;
        sample.removeAttribute('aria-invalid');
    };
    const check = () => {
        const { state, mask } = preview(sample.value, fields.map(field => field.value));
        const key = state === 'pass' && mask ? 'matched' : state;
        result.dataset.state = state;
        result.textContent = messages[key].replace('{mask}', () => mask);
        sample.setAttribute('aria-invalid', String(state === 'invalid'));

        // Keep focus on the input or button. On phones the keyboard or the sticky
        // save bar may cover the answer even when the button itself was visible.
        const viewport = window.visualViewport;
        const bottom = viewport ? viewport.offsetTop + viewport.height : window.innerHeight;
        const cutoff = Math.min(bottom, actions?.getBoundingClientRect().top ?? bottom);
        const covered = result.getBoundingClientRect().bottom - cutoff;
        if (covered > 0) window.scrollBy({ top: Math.ceil(covered) + 12, behavior: 'instant' });
    };
    for (const field of [sample, ...fields]) field.addEventListener('input', clear);
    sample.form.addEventListener('reset', clear);
    sample.addEventListener('keydown', event => {
        if (event.key === 'Enter' && !event.isComposing) {
            event.preventDefault();
            check();
        }
    });
    box.querySelector('[data-filter-run]').addEventListener('click', check);

    // A blank new task may be tried before adding its first source. Direct file,
    // SSH and database-only sources do not use SourceScanner's folder walk.
    const sources = sample.form.querySelector('[data-rows="sources"]');
    const update = () => {
        const blank = !sources.childElementCount && !box.hasAttribute('data-has-databases');
        const folder = [...sources.querySelectorAll('[data-source-kind]')].some(s => s.value === 'folder' || s.value === 'unc');
        box.hidden = !!sources.querySelector('[data-ssh-source]') || (!blank && !folder);
        clear();
    };
    sources.addEventListener('change', update);
    new MutationObserver(update).observe(sources, { childList: true });
    update();
})();
