(() => {
    'use strict';
    const root = document.querySelector('[data-planner]');
    if (!root) return;

    const get = name => root.querySelector('[data-' + name + ']');
    const words = JSON.parse(root.dataset.messages);
    const text = (name, args = {}) => words[name].replace(/\{(\w+)\}/g, (original, key) => args[key] ?? original);
    const machines = JSON.parse(root.dataset.machines);
    const tasks = new Map(machines.flatMap(machine => machine.tasks.map(task => [task.key, task])));
    const selected = new Set(machines.map(machine => machine.id));
    const expanded = new Set(machines.slice(0, 1).map(machine => machine.id));
    const windowForm = document.getElementById('analytics-window');
    const dialog = get('confirm');
    const feedback = get('feedback');
    const list = get('machines-list');
    const day = 1440;
    let page = 0;
    let draft = {};
    let issues = {};
    let busy = false;
    let previewed = false;
    let message = '';
    let batch = null;
    let toastTimer;
    let pollTimer;

    const minutes = value => Number(value.slice(0, 2)) * 60 + Number(value.slice(3, 5));
    const wrap = value => (value % day + day) % day;
    const clock = value => {
        value = wrap(value);
        return String(Math.floor(value / 60)).padStart(2, '0') + ':' + String(value % 60).padStart(2, '0');
    };
    const current = task => draft[task.key] ?? task.times;
    const changed = () => Object.keys(draft);
    const caption = (machine, task) => machine.name + ' · ' + task.name;
    const windowValues = () => [windowForm.elements.from.value, windowForm.elements.to.value];
    const validWindow = () => windowValues().every(Boolean) && windowValues()[0] !== windowValues()[1];

    function el(name, content, className) {
        const node = document.createElement(name);
        if (content) node.textContent = content;
        if (className) node.className = className;
        return node;
    }

    function button(symbol, label, action, disabled = false, className = 'secondary') {
        const node = el('button', symbol, className);
        node.type = 'button';
        node.disabled = disabled;
        node.setAttribute('aria-label', label);
        node.title = label;
        node.addEventListener('click', action);
        return node;
    }

    function request(action, extra = {}) {
        const url = root.dataset.api + action;
        const body = new URLSearchParams({_csrf: windowForm.elements._csrf.value, ...extra});
        return fetch(url, action === 'status' ? {cache: 'no-store'} : {method: 'POST', body})
            .then(async response => {
                if (!response.headers.get('Content-Type')?.includes('application/json')) throw new Error(text('request'));
                const data = await response.json();
                if (data.error) throw new Error(data.error);
                return data;
            });
    }

    function payload(slots = []) {
        const [from, to] = windowValues();
        return {
            group: root.dataset.group, from, to,
            draft: JSON.stringify(Object.fromEntries(changed().map(key => [key, {times: draft[key], revision: tasks.get(key).revision}]))),
            targets: JSON.stringify(slots),
        };
    }

    function slotsFor(task) {
        if (task.pending) return [];
        return task.times.map((_, index) => ({key: task.key, revision: task.revision, index}));
    }

    async function preview(slots = [], focus = null) {
        if (busy) return;
        if (!validWindow()) {
            message = text('invalid');
            previewed = false;
            displaySummary();
            return;
        }
        busy = true;
        previewed = false;
        message = text('busy');
        render();
        try {
            const result = await request('preview', payload(slots));
            if (result.changes) draft = result.changes;
            issues = result.issues ?? {};
            previewed = true;
            message = slots.length && !Object.keys(issues).length ? text('placed', {n: slots.length}) : '';
        } catch (error) {
            message = error.message;
        } finally {
            busy = false;
            render();
            if (focus) document.getElementById(focus)?.focus({preventScroll: true});
        }
    }

    function move(task, index, time, focus) {
        if (busy || !time || current(task)[index] === time) return;
        const times = [...current(task)];
        times[index] = time;
        if (times.every((value, i) => value === task.times[i])) delete draft[task.key];
        else draft[task.key] = times;
        if (new Set(times).size !== times.length) {
            previewed = false;
            issues = {[task.key]: {reason: 'duplicate'}};
            render();
            document.getElementById(focus)?.focus({preventScroll: true});
            return;
        }
        preview([], focus);
    }

    function scale() {
        const [from, to] = windowValues();
        const start = from ? minutes(from) : 0;
        const span = to ? wrap(minutes(to) - start) || day : day;
        const project = minute => {
            const offset = wrap(minute - start);
            return offset > span && day - offset < offset - span ? offset - day : offset;
        };
        let left = 0;
        let right = span;
        for (const task of tasks.values()) {
            for (const time of current(task)) {
                const x = project(minutes(time) + task.offset);
                left = Math.min(left, x);
                right = Math.max(right, x + Math.ceil((task.duration ?? 0) / 60));
            }
        }
        return {start, span, left, right, length: right - left, project};
    }

    function drawBar(bar, x, duration, axis) {
        bar.style.left = 100 * (x - axis.left) / axis.length + '%';
        bar.style.width = 100 * Math.max(0, Math.min(duration, axis.right - x)) / axis.length + '%';
    }

    function lane(machine, task, at, index, axis) {
        const track = el('div', null, 'analytics-track');
        const window = el('span', null, 'analytics-track-window');
        drawBar(window, 0, axis.span, axis);
        track.append(window);
        const start = axis.project(minutes(at) + task.offset);
        const duration = Math.ceil((task.duration ?? 0) / 60);
        const id = 'schedule-' + task.key.replace('/', '-') + '-' + index;
        const label = caption(machine, task) + ' · ' + at + ' · ' + task.zone;
        const input = el('input');
        input.type = 'time';
        input.value = at;
        input.setAttribute('aria-label', text('start') + ' · ' + label);
        input.id = id + '-time';
        input.disabled = busy || task.pending || !selected.has(machine.id);
        input.addEventListener('change', () => move(task, index, input.value, input.id));
        const bar = button('', label, () => {}, input.disabled, 'analytics-bar');
        bar.id = id;
        bar.classList.toggle('has-issue', !!issues[task.key]);
        drawBar(bar, start, duration, axis);
        track.append(bar);
        let drag;
        bar.addEventListener('pointerdown', event => {
            if (event.button !== 0) return;
            drag = {x: event.clientX, width: track.getBoundingClientRect().width, time: at};
            bar.setPointerCapture(event.pointerId);
        });
        bar.addEventListener('pointermove', event => {
            if (!drag || Math.abs(event.clientX - drag.x) < 3) return;
            const x = start + (event.clientX - drag.x) * axis.length / drag.width;
            const delta = Math.round((axis.start + x - task.offset) / 5) * 5 + task.offset - axis.start;
            const constrained = Math.max(axis.left, Math.min(axis.right - duration, delta));
            drawBar(bar, constrained, duration, axis);
            input.value = drag.time = clock(axis.start + constrained - task.offset);
        });
        bar.addEventListener('pointerup', () => {
            if (drag) move(task, index, drag.time, id);
            drag = null;
        });
        bar.addEventListener('pointercancel', () => {
            drag = null;
            drawBar(bar, start, duration, axis);
            input.value = at;
        });
        bar.addEventListener('keydown', event => {
            if (!['ArrowLeft', 'ArrowRight'].includes(event.key)) return;
            event.preventDefault();
            move(task, index, clock(minutes(at) + (event.key === 'ArrowLeft' ? -5 : 5)), id);
        });
        const row = el('div', null, 'analytics-plan-lane');
        const controls = el('div', null, 'analytics-lane-controls');
        controls.append(button('→', text('auto_slot') + ' · ' + label, () => preview([slotsFor(task)[index]], id), input.disabled), input);
        row.append(controls, track);
        return row;
    }

    function machineRow(machine, axis) {
        const group = el('section', null, 'analytics-machine');
        const header = el('div', null, 'analytics-machine-row');
        const label = el('label');
        const check = el('input');
        check.type = 'checkbox';
        check.checked = selected.has(machine.id);
        check.disabled = busy;
        check.addEventListener('change', () => {
            if (check.checked) selected.add(machine.id);
            else {
                selected.delete(machine.id);
                for (const task of machine.tasks) delete draft[task.key];
            }
            if (changed().length) preview();
            else reset();
        });
        label.append(check, el('span', machine.name));
        const open = expanded.has(machine.id);
        const toggle = button(open ? '−' : '+', text(open ? 'collapse' : 'expand') + ' · ' + machine.name, () => {
            if (open) expanded.delete(machine.id);
            else expanded.add(machine.id);
            render();
            root.querySelector('[data-expand="' + machine.id + '"]')?.focus({preventScroll: true});
        });
        toggle.dataset.expand = machine.id;
        toggle.setAttribute('aria-expanded', String(open));
        const slots = machine.tasks.flatMap(slotsFor);
        header.append(button('→', text('auto_machine') + ' · ' + machine.name, () => {
            expanded.add(machine.id);
            preview(slots);
        }, busy || !check.checked || !slots.length), label, el('span', text('machine', {n: machine.tasks.length}), 'hint'), toggle);
        group.append(header);
        if (!open) {
            const overview = el('div', null, 'analytics-track analytics-machine-track');
            for (const task of machine.tasks) {
                for (const at of current(task)) {
                    const bar = el('span', null, 'analytics-bar');
                    drawBar(bar, axis.project(minutes(at) + task.offset), Math.ceil((task.duration ?? 0) / 60), axis);
                    bar.classList.toggle('has-issue', !!issues[task.key]);
                    overview.append(bar);
                }
            }
            overview.setAttribute('aria-hidden', 'true');
            group.append(overview);
            return group;
        }

        for (const task of machine.tasks) {
            const item = el('div', null, 'analytics-plan-task');
            item.append(el('strong', task.name));
            const notes = [task.rule, task.zone, task.duration === null ? text('duration') : text('minutes', {n: Math.ceil(task.duration / 60)})];
            if (task.pending) notes.push(text('pending'));
            if (!task.editable) notes.push(text('unsupported'));
            item.append(el('div', notes.join(' · '), 'hint'));
            for (const [index, at] of current(task).entries()) item.append(lane(machine, task, at, index, axis));
            group.append(item);
        }
        return group;
    }

    function displaySummary() {
        feedback.replaceChildren();
        if (message) feedback.append(el('p', message));
        const entries = Object.entries(issues);
        if (entries.length) {
            const details = el('details');
            details.open = true;
            details.append(el('summary', text('problems', {n: entries.length})));
            const reasons = el('ul', null, 'analytics-conflicts');
            for (const [key, issue] of entries) {
                const machine = machines.find(item => item.tasks.some(task => task.key === key));
                const reason = text(issue.reason, {other: issue.other});
                reasons.append(el('li', caption(machine, tasks.get(key)) + ' — ' + reason));
            }
            details.append(reasons);
            feedback.append(details);
        }
        const edits = changed();
        if (edits.some(key => !tasks.get(key).editable)) feedback.append(el('p', text('unsupported'), 'hint'));
        get('changes').textContent = text('changes', {n: edits.length});
        get('apply').disabled = busy || !previewed || !edits.length || !!entries.length || edits.some(key => !tasks.get(key).editable);
        get('reset').disabled = busy || (!edits.length && !message && !entries.length);
        get('bulk').disabled = busy || !machines.some(machine => selected.has(machine.id) && machine.tasks.some(task => !task.pending));
    }

    function render() {
        const search = get('search').value.toLocaleLowerCase().trim();
        const filtered = machines.filter(machine => machine.name.toLocaleLowerCase().includes(search)
            || machine.tasks.some(task => task.name.toLocaleLowerCase().includes(search)));
        const perPage = get('page-size').value;
        const size = perPage === 'all' ? Math.max(1, filtered.length) : Number(perPage);
        const pages = Math.max(1, Math.ceil(filtered.length / size));
        page = Math.min(page, pages - 1);
        const first = page * size;
        const visible = filtered.slice(first, first + size);
        get('range').textContent = text('range', {from: visible.length ? first + 1 : 0, to: first + visible.length, total: filtered.length});
        get('prev').disabled = page === 0;
        get('next').disabled = page + 1 >= pages;
        get('all').checked = machines.length > 0 && selected.size === machines.length;
        get('all').indeterminate = selected.size > 0 && selected.size < machines.length;
        get('all').disabled = busy || !machines.length;
        get('selected').textContent = text('selected', {n: selected.size, total: machines.length});
        const axis = scale();
        get('scale').replaceChildren(...Array.from({length: 5}, (_, i) =>
            el('span', clock(axis.start + axis.left + Math.round(i * axis.length / 4)))));
        list.replaceChildren(...visible.map(machine => machineRow(machine, axis)));
        if (!visible.length) list.append(el('p', text(machines.length ? 'no_results' : 'empty'), 'empty'));
        displaySummary();
    }

    function reset() {
        draft = {};
        issues = {};
        message = '';
        previewed = false;
        render();
    }

    function setBatch(result) {
        batch = result;
        get('last').hidden = !result.batch;
        get('undo').hidden = !!result.undone;
        get('undo').disabled = busy;
        get('status-title').textContent = text(result.undone ? 'undone' : 'last');
        const rows = [];
        for (const [key, entry] of Object.entries(result.entries ?? {})) {
            const task = tasks.get(key);
            if (task) {
                task.pending = ['queued', 'delivered'].includes(entry.state) || (entry.applied && !entry.observed);
                if (entry.applied && entry.current_revision === entry.revision && task.revision < entry.revision) {
                    task.times = entry.times;
                    task.revision = entry.revision;
                }
            }
            let state = entry.state;
            if (result.undone && state === 'done') state = 'undo_done';
            const phrase = entry.message === 'schedule_revision_conflict' ? text('revision_conflict') : text(state);
            rows.push(el('li', entry.caption + ' · ' + phrase + (entry.message && entry.message !== 'schedule_revision_conflict' ? ' · ' + entry.message : '')));
        }
        get('command-status').replaceChildren(...rows);
        const waiting = Object.values(result.entries ?? {}).some(entry => ['queued', 'delivered'].includes(entry.state) || (entry.applied && !entry.observed));
        clearTimeout(pollTimer);
        if (waiting) pollTimer = setTimeout(poll, 5000);
    }

    async function poll() {
        try {
            if (busy || dialog.open || list.contains(document.activeElement)) {
                pollTimer = setTimeout(poll, 5000);
                return;
            }
            const result = await request('status');
            if (!busy && !dialog.open) {
                setBatch(result);
                render();
            }
        } catch {
            if (batch?.batch) pollTimer = setTimeout(poll, 10000);
        }
    }

    function toast() {
        const notice = get('undo-toast');
        if (notice.hidden) return;
        clearTimeout(toastTimer);
        toastTimer = setTimeout(() => { notice.hidden = true; }, 5000);
    }

    async function commit() {
        if (busy) return;
        busy = true;
        get('commit').disabled = true;
        try {
            const result = await request('apply', payload());
            if (!result.batch) {
                issues = result.issues ?? {};
                previewed = false;
                message = text('stale');
            } else {
                reset();
                setBatch(result);
                message = text('saved');
                get('undo-toast').hidden = false;
                toast();
            }
            dialog.close();
        } catch (error) {
            message = error.message;
            previewed = false;
            dialog.close();
        } finally {
            busy = false;
            get('commit').disabled = false;
            get('undo').disabled = false;
            render();
        }
    }

    async function undo() {
        if (busy || !batch?.batch || batch.undone) return;
        busy = true;
        try {
            setBatch(await request('undo', {batch: batch.batch}));
            clearTimeout(toastTimer);
            get('undo-toast').hidden = true;
            message = text('undo_queued');
        } catch (error) {
            message = error.message;
        } finally {
            busy = false;
            get('undo').disabled = false;
            render();
        }
    }

    get('bulk').addEventListener('click', () => preview(machines.filter(machine => selected.has(machine.id)).flatMap(machine => machine.tasks.flatMap(slotsFor))));
    get('all').addEventListener('change', event => {
        selected.clear();
        if (event.target.checked) machines.forEach(machine => selected.add(machine.id));
        else reset();
        render();
    });
    get('search').addEventListener('input', () => { page = 0; render(); });
    get('page-size').addEventListener('change', () => { page = 0; render(); });
    get('prev').addEventListener('click', () => { page--; render(); });
    get('next').addEventListener('click', () => { page++; render(); });
    get('reset').addEventListener('click', reset);
    windowForm.addEventListener('change', () => {
        if (changed().length) preview();
        else reset();
    });
    get('apply').addEventListener('click', () => {
        const rows = machines.flatMap(machine => machine.tasks.filter(task => draft[task.key]).map(task => {
            const entry = el('li');
            entry.append(el('strong', caption(machine, task)), el('div', task.times.join(', ') + ' → ' + draft[task.key].join(', ') + ' · ' + task.zone));
            return entry;
        }));
        get('confirm-list').replaceChildren(...rows);
        dialog.showModal();
        get('close').focus();
    });
    get('close').addEventListener('click', () => { if (!busy) dialog.close(); });
    dialog.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
    get('commit').addEventListener('click', commit);
    get('undo').addEventListener('click', undo);
    get('toast-undo').addEventListener('click', undo);
    get('undo-toast').addEventListener('pointerenter', () => clearTimeout(toastTimer));
    get('undo-toast').addEventListener('focusin', () => clearTimeout(toastTimer));
    get('undo-toast').addEventListener('pointerleave', toast);
    get('undo-toast').addEventListener('focusout', toast);
    render();
    poll();
})();
