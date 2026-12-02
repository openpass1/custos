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
    const expanded = new Set(machines.map(machine => machine.id));
    const windowForm = document.getElementById('analytics-window');
    const dialog = get('confirm');
    const feedback = get('feedback');
    const list = get('machines-list');
    let page = 0;
    let draft = {};
    let issues = {};
    let busy = false;
    let previewed = false;
    let message = '';
    let batch = null;
    let toastTimer;
    let pollTimer;

    const clockPattern = '(?:[01][0-9]|2[0-3]):[0-5][0-9]';
    const current = task => draft[task.key] ?? task.times;
    const changed = () => Object.keys(draft);
    const caption = (machine, task) => machine.name + ' · ' + task.name;
    const windowValues = () => [windowForm.elements.from.value, windowForm.elements.to.value];
    const validWindow = () => windowForm.checkValidity();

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

    const minutesOf = time => Number(time.slice(0, 2)) * 60 + Number(time.slice(3));
    const clock = minute => [Math.floor(minute / 60), minute % 60].map(n => String(n).padStart(2, '0')).join(':');

    function timeline(input, task, index) {
        const lane = el('div', null, 'plan-lane');
        const rail = el('div', null, 'plan-rail');
        const duration = Math.min(1440, Math.ceil(task.duration / 60));
        const marker = el('span', null, 'plan-interval');
        const wrap = el('span', null, 'plan-interval continuation');
        const bubble = el('span', null, 'plan-time');
        bubble.setAttribute('aria-hidden', 'true');
        const slider = el('input', null, 'plan-slider');
        slider.type = 'range';
        slider.min = '0';
        slider.max = '1439';
        slider.step = '1';
        slider.id = input.id + '-slider';
        slider.disabled = input.disabled;
        slider.setAttribute('aria-label', input.getAttribute('aria-label'));
        const paint = minute => {
            slider.value = minute;
            input.value = bubble.textContent = clock(minute);
            slider.setAttribute('aria-valuetext', input.value);
            rail.style.setProperty('--start', (minute / 1440 * 100) + '%');
            marker.style.width = (Math.min(duration, 1440 - minute) / 1440 * 100) + '%';
            wrap.style.width = (Math.max(0, minute + duration - 1440) / 1440 * 100) + '%';
        };
        paint(minutesOf(input.value));
        slider.addEventListener('input', () => paint(Number(slider.value)));
        slider.addEventListener('change', () => move(task, index, input.value, slider.id));
        // Grab anywhere in the duration bar without jumping its start to the pointer.
        let drag = null;
        const pointedMinute = event => {
            const rect = rail.getBoundingClientRect();
            return Math.round((event.clientX - rect.left) * 1440 / rect.width);
        };
        slider.addEventListener('pointerdown', event => {
            if (event.button !== 0 || drag) return;
            event.preventDefault();
            slider.focus({preventScroll: true});
            const start = Number(slider.value);
            const pointer = Math.min(1439, Math.max(0, pointedMinute(event)));
            const offset = (pointer - start + 1440) % 1440;
            drag = {id: event.pointerId, origin: start, offset: offset < duration ? offset : 0};
            slider.setPointerCapture(event.pointerId);
            lane.classList.add('dragging');
            if (!drag.offset) paint(pointer);
        });
        slider.addEventListener('pointermove', event => {
            if (drag?.id !== event.pointerId) return;
            const pointer = Math.min(1439, Math.max(0, pointedMinute(event)));
            paint((pointer - drag.offset + 1440) % 1440);
        });
        slider.addEventListener('lostpointercapture', () => {
            if (drag) paint(drag.origin);
            drag = null;
            lane.classList.remove('dragging');
        });
        slider.addEventListener('pointerup', event => {
            if (drag?.id !== event.pointerId) return;
            drag = null;
            lane.classList.remove('dragging');
            slider.releasePointerCapture(event.pointerId);
            move(task, index, input.value, slider.id);
        });
        rail.append(marker, wrap, bubble, slider);
        lane.append(rail);
        return lane;
    }

    function timeField(machine, task, at, index) {
        const input = el('input', null, 'clock-input');
        input.type = 'text';
        input.required = true;
        input.maxLength = 5;
        input.pattern = clockPattern;
        input.placeholder = 'HH:MM';
        input.value = at;
        input.id = 'schedule-' + task.key.replace('/', '-') + '-' + index;
        const label = caption(machine, task) + ' · ' + task.zone;
        input.setAttribute('aria-label', text('start') + ' · ' + label);
        input.disabled = busy || task.pending || !selected.has(machine.id);
        input.addEventListener('change', () => {
            if (input.reportValidity()) move(task, index, input.value, input.id);
            else input.value = current(task)[index];
        });
        input.addEventListener('keydown', event => {
            if (event.key === 'Enter' && input.reportValidity()) input.blur();
        });
        const controls = el('div', null, 'analytics-lane-controls');
        controls.append(button('→', text('auto_slot') + ' · ' + label,
            () => preview([slotsFor(task)[index]], input.id), input.disabled), input);
        const line = el('div', null, 'plan-start');
        line.append(timeline(input, task, index), controls);
        return line;
    }

    function machineRow(machine) {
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
        if (!open) return group;
        const ruler = el('div', null, 'plan-ruler');
        const hours = el('div', null, 'plan-hours');
        for (const hour of ['00', '06', '12', '18', '24']) hours.append(el('span', hour));
        ruler.append(hours);
        group.append(ruler);
        for (const task of machine.tasks) {
            const item = el('div', null, 'analytics-plan-task');
            const info = el('strong', task.name, 'plan-task-name');
            const tip = el('span', [task.rule, task.zone, task.duration === null ? text('duration')
                : text('minutes', {n: Math.ceil(task.duration / 60)})].join(' · '), 'plan-tooltip');
            tip.id = 'tip-' + task.key.replace('/', '-');
            tip.setAttribute('role', 'tooltip');
            info.tabIndex = 0;
            info.setAttribute('aria-describedby', tip.id);
            info.append(tip);
            item.append(info);
            for (const [index, at] of current(task).entries()) item.append(timeField(machine, task, at, index));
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
        const toggleAll = get('toggle-all');
        toggleAll.disabled = !machines.length;
        toggleAll.textContent = text(expanded.size ? 'collapse_all' : 'expand_all');
        list.replaceChildren(...visible.map(machineRow));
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

    get('toggle-all').addEventListener('click', () => {
        if (expanded.size) expanded.clear();
        else machines.forEach(machine => expanded.add(machine.id));
        render();
    });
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
