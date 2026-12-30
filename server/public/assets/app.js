// CUSTOS Control Panel: small helpers for the pages. No build step, no dependencies.
'use strict';

// Less motion: Windows with its animation effects off, or "reduce motion" on another system. app.css then shows
// everything without movement; scripts skip their own movement too, and nothing waits for an animation to end.
const stillQuery = window.matchMedia('(prefers-reduced-motion: reduce)');
const still = () => stillQuery.matches;

// A click on a section of the menu (the rail, the bottom bar of a phone and its "More"; layout.php: data-nav) marks
// it open at once, without waiting for the server; the page comes when it answers, at once, with nothing moving or
// fading (app.css, "From page to page"). A tab of a page (.tabs) is marked the same way. Ctrl+click and the like open
// a browser tab and change nothing here. Back to this page from the browser history: the menu and the tabs show this
// page again.
(() => {
    let before = null;
    let tabBefore = null;
    const markTab = (tabs, tab) => {
        for (const other of tabs.querySelectorAll('a')) {
            other.classList.toggle('active', other === tab);
        }
    };
    const mark = (key) => {
        for (const link of document.querySelectorAll('a[data-nav]')) {
            const on = link.getAttribute('data-nav') === key;
            link.classList.toggle('active', on);
            if (on) {
                link.setAttribute('aria-current', 'page');
            } else {
                link.removeAttribute('aria-current');
            }
        }
        const more = document.querySelector('.bar-more');
        if (more) {
            more.classList.toggle('active', [...more.querySelectorAll('a[data-nav]')].some((link) => link.getAttribute('data-nav') === key));
        }
    };
    document.addEventListener('click', (event) => {
        const link = event.target.closest('a[data-nav], .tabs a[href]');
        if (!link || event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || link.target) {
            return;
        }
        if (!link.hasAttribute('data-nav')) {
            const tabs = link.closest('.tabs');
            if (tabBefore === null) {
                tabBefore = [tabs, tabs.querySelector('a.active')];
            }
            markTab(tabs, link);
            return;
        }
        if (before === null) {
            const open = document.querySelector('a[data-nav].active');
            before = open ? open.getAttribute('data-nav') : '';
        }
        mark(link.getAttribute('data-nav'));
    });
    window.addEventListener('pageshow', (event) => {
        if (!event.persisted) {
            return;
        }
        if (tabBefore !== null) {
            markTab(tabBefore[0], tabBefore[1]);
            tabBefore = null;
        }
        if (before !== null) {
            mark(before);
            before = null;
        }
    });
})();

// The site's icons are symbols of one file (layout.php: <body data-icons>); scripts draw them the way icon() does.
const iconSvg = (name) => '<svg class="icon" aria-hidden="true" focusable="false"><use href="'
    + (document.body.getAttribute('data-icons') || '/assets/icons.svg') + '#i-' + name + '"/></svg>';

// The ring of a run in progress (helpers.php ring() and ring_dashes(), the same numbers): two circles with
// pathLength 100, the done part and the rest, a gap between them; a round cap adds half the stroke at each end.
const ringDashes = (p) => {
    const circumference = 2 * Math.PI * 9.5;
    const cap = 1.5 / circumference * 100;
    const gap = 2.5 / circumference * 100;
    return [Math.max(0.01, p - 2 * cap), cap, 100 - p - 2 * gap - 2 * cap, p + gap + cap];
};
const drawRing = (ring, p) => {
    const [valueLength, valueStart, trackLength, trackStart] = ringDashes(Math.max(0, Math.min(100, p)));
    const set = (circle, length, start, shown) => {
        if (!circle) {
            return;
        }
        circle.setAttribute('stroke-dasharray', length.toFixed(2) + ' 100');
        circle.setAttribute('stroke-dashoffset', (-start).toFixed(2));
        circle.setAttribute('visibility', shown ? 'visible' : 'hidden');
    };
    set(ring.querySelector('.ring-track'), trackLength, trackStart, trackLength > 0.5);
    set(ring.querySelector('.ring-value'), valueLength, valueStart, p > 0);
};

// A quiet note at the bottom of the page says why the site is so still, and on Windows where to switch effects on.
(() => {
    const note = document.querySelector('[data-motion-note]');
    if (!note) {
        return;
    }
    if (/Windows/.test(navigator.userAgent)) {
        note.textContent = note.getAttribute('data-windows') || note.textContent;
        note.title = note.getAttribute('data-windows-hint') || note.title;
    }
    const show = () => {
        note.hidden = !still();
    };
    show();
    if (typeof stillQuery.addEventListener === 'function') {
        stillQuery.addEventListener('change', show);
    }
})();

// A form with data-confirm asks first, in the site's own dialog (#confirm-dialog, layout.php): the first sentence is the
// question, the rest explains, and the button repeats the action ("Delete machine"); for a risky action it is red and
// Cancel has the focus. Where the dialog is missing (wall screen, an old browser) the browser asks instead.
(() => {
    const dialog = document.getElementById('confirm-dialog');
    let pending = null;

    const send = (form, submitter) => {
        form.setAttribute('data-confirmed', '');
        if (typeof form.requestSubmit === 'function') {
            form.requestSubmit(submitter && submitter.form === form ? submitter : undefined);
        } else {
            form.submit();
        }
    };

    const ask = (form, submitter, question) => {
        const m = /^(.*?[?？])\s+([\s\S]+)$/.exec(question.trim());
        const title = dialog.querySelector('#confirm-title');
        const text = dialog.querySelector('#confirm-text');
        const ok = dialog.querySelector('[data-confirm-ok]');
        const cancel = dialog.querySelector('[data-confirm-cancel]');
        title.textContent = m ? m[1] : question;
        text.textContent = m ? m[2] : '';
        text.hidden = !m;
        const risky = !!submitter && submitter.classList.contains('danger');
        ok.textContent = (submitter && submitter.textContent.trim()) || ok.getAttribute('data-default') || 'OK';
        ok.className = risky ? 'danger-fill' : '';
        // The menu the question came from closes; the focus comes back to its button afterwards.
        const menu = form.closest('details.dropdown');
        if (menu) {
            menu.open = false;
        }
        pending = { form, submitter, back: menu ? menu.querySelector('summary') : submitter };
        dialog.showModal();
        (risky ? cancel : ok).focus();
    };

    if (dialog) {
        dialog.querySelector('[data-confirm-ok]').addEventListener('click', () => {
            const job = pending;
            pending = null;
            dialog.close();
            if (job) {
                send(job.form, job.submitter);
            }
        });
        dialog.querySelector('[data-confirm-cancel]').addEventListener('click', () => dialog.close());
        // Cancel, Esc and a click outside all end here.
        dialog.addEventListener('close', () => {
            if (pending) {
                const back = pending.back;
                pending = null;
                if (back && back.isConnected) {
                    back.focus();
                }
            }
        });
    }

    document.addEventListener('submit', (event) => {
        const form = event.target;
        const question = form.getAttribute('data-confirm');
        if (!question) {
            return;
        }
        if (form.hasAttribute('data-confirmed')) {
            // Asked and answered: this is the sending itself. The next sending asks again.
            form.removeAttribute('data-confirmed');
            return;
        }
        event.preventDefault();
        if (dialog && typeof dialog.showModal === 'function') {
            ask(form, event.submitter || null, question);
        } else if (window.confirm(question)) {
            send(form, event.submitter || null);
        }
    });
})();

// A form on its way: the button shows that the site is working, and a second click does not send the form again.
// Browser downloads can leave the page in place. A package transfer to Monitor can take several minutes.
(() => {
    const ready = (form) => {
        form.removeAttribute('data-sending');
        for (const button of form.querySelectorAll('.busy')) {
            button.classList.remove('busy');
            button.removeAttribute('aria-busy');
        }
    };
    const download = async (form) => {
        const messages = form.closest('[data-downloading]').dataset;
        const result = form.closest('tr').querySelector('.catalog-result');
        const keys = form.dataset.serverDownload.split(' ');
        const refresh = () => document.dispatchEvent(new CustomEvent('custos:refresh'));
        const controller = new AbortController();
        const show = (message, error = false) => {
            result.setAttribute('role', error ? 'alert' : 'status');
            result.textContent = message;
        };
        let finished = false;
        const finish = (ok, message) => {
            if (finished) return;
            finished = true;
            clearTimeout(limit);
            document.removeEventListener('custos:catalog', check);
            ready(form);
            show(message, !ok);
            if (ok) {
                // Keep the old action disabled until the row with the saved version arrives.
                form.querySelector('button').disabled = true;
                setTimeout(() => {
                    if (result.textContent === message) result.textContent = '';
                    if (form.isConnected) form.querySelector('button').disabled = false;
                }, 15000);
            }
            refresh();
        };
        // A proxy can close a long POST before PHP has finished. Only the exact saved files confirm it.
        // Never repeat a POST automatically or infer success from a button disappearing on a channel change.
        const check = ({ detail: files }) => {
            if (keys.every(key => files.has(key))) finish(true, messages.saved);
        };
        let limit = setTimeout(() => {
            controller.abort();
            finish(false, messages.uncertain);
        }, keys[0].startsWith('installer:') ? 610000 : 310000);
        show(messages.downloading);
        document.addEventListener('custos:catalog', check);
        try {
            const response = await fetch(form.action, {
                method: 'POST', credentials: 'same-origin', cache: 'no-store', body: new FormData(form),
                headers: { 'X-Custos-Download': '1' }, signal: controller.signal, redirect: 'error',
            });
            if (response.status >= 400 && response.status < 500 && response.status !== 408) {
                finish(false, messages.rejected);
                return;
            }
            if (!response.ok) throw new Error('HTTP ' + response.status);
            const data = await response.json();
            if (typeof data.ok !== 'boolean' || typeof data.message !== 'string') throw new Error('Invalid response');
            finish(data.ok, data.message);
        } catch {
            if (finished) return;
            show(messages.confirming);
            // Allow four more normal polls, then leave the choice to retry with the operator.
            clearTimeout(limit);
            limit = setTimeout(() => finish(false, messages.uncertain), 60000);
            refresh();
        }
    };
    document.addEventListener('submit', (event) => {
        const form = event.target;
        if (event.defaultPrevented) {
            return;
        }
        if (form.hasAttribute('data-sending')) {
            event.preventDefault();
            return;
        }
        form.setAttribute('data-sending', '');
        const button = event.submitter || form.querySelector('button[type="submit"], button:not([type])');
        if (button) {
            button.classList.add('busy');
            button.setAttribute('aria-busy', 'true');
        }
        if (form.hasAttribute('data-server-download') && window.fetch && window.AbortController) {
            event.preventDefault();
            download(form);
        } else {
            setTimeout(() => ready(form), 10000);
        }
    });
    window.addEventListener('pageshow', () => {
        for (const form of document.querySelectorAll('form[data-sending]')) {
            ready(form);
        }
    });
})();

// Messages after an action (layout.php, .toasts) float over the page: a plain one goes away by itself after a time long
// enough to read it (the pointer over it holds it), an error stays until its × is pressed.
(() => {
    const box = document.querySelector('.toasts');
    if (!box) {
        return;
    }
    const label = box.getAttribute('data-close-label') || '×';
    const close = (toast) => {
        if (toast.classList.contains('leaving')) {
            return;
        }
        toast.classList.add('leaving');
        setTimeout(() => {
            toast.remove();
            if (!box.querySelector('.flash')) {
                box.remove();
            }
        }, still() ? 0 : 200);
    };
    for (const toast of box.querySelectorAll('.flash')) {
        const error = toast.classList.contains('flash-error');
        toast.setAttribute('role', error ? 'alert' : 'status');
        const x = document.createElement('button');
        x.type = 'button';
        x.className = 'toast-close';
        x.title = label;
        x.setAttribute('aria-label', label);
        x.innerHTML = iconSvg('x');
        x.addEventListener('click', () => close(toast));
        toast.append(x);
        if (error) {
            continue;
        }
        let timer = 0;
        const wait = (ms) => {
            clearTimeout(timer);
            timer = setTimeout(() => close(toast), ms);
        };
        wait(Math.min(12000, 3500 + toast.textContent.length * 45));
        toast.addEventListener('mouseenter', () => clearTimeout(timer));
        toast.addEventListener('mouseleave', () => wait(2500));
    }
})();

// A table with class row-links opens the first link of a row wherever the row is clicked (Ctrl: in a new tab).
// Links, buttons and menus in the row keep their own job; selecting text does not open anything.
document.addEventListener('click', (event) => {
    const row = event.target.closest('table.row-links tbody tr');
    if (!row || event.button !== 0 || event.target.closest('a, button, input, select, textarea, label, summary, details, form, .row-actions')) {
        return;
    }
    if (String(window.getSelection() || '') !== '') {
        return;
    }
    const link = row.querySelector('a[href]');
    if (!link) {
        return;
    }
    if (event.ctrlKey || event.metaKey || event.shiftKey) {
        window.open(link.href, '_blank', 'noopener');
    } else {
        window.location.href = link.href;
    }
});

// The operator chooses directories on the receiving computer. This form does not send
// paths to the panel, and no server response or URL parameter preselects a permission.
(() => {
    const box = document.getElementById('install-workspace');
    if (!box) return;
    const mode = box.querySelector('select');
    const paths = box.querySelector('textarea');
    const helper = box.querySelector('[data-workspace-helper]');
    const database = box.querySelector('[data-workspace-database]');
    const cloud = box.querySelector('[data-workspace-cloud]');
    const warning = box.querySelector('[role="alert"]');
    const commands = ['install-curl', 'install-wget'].map(id => ({
        field: document.getElementById(id),
        button: document.querySelector('[data-copy="' + id + '"]'),
    }));
    const bytes = value => new TextEncoder().encode(value).length;
    function valid(path) {
        const parts = path.split('/').slice(1);
        return path.startsWith('/') && parts.length <= 64 && bytes(path) <= 1024
            && !/[\p{Cc}\p{Cf}\\\uFFFD]/u.test(path)
            && !/^\/(boot|dev|etc|proc|root|run|sys|opt\/custos|var\/(lib|log)\/custos)(\/|$)/.test(path)
            && parts.every(p => p !== '' && p !== '.' && p !== '..' && p.trim() === p && bytes(p) <= 255);
    }
    function refresh() {
        const grant = mode.value === 'grant';
        paths.parentElement.hidden = helper.parentElement.hidden = database.parentElement.hidden = cloud.parentElement.hidden = !grant;
        const roots = paths.value.split('\n').filter(line => line !== '');
        const bad = grant && (roots.length < 1 || roots.length > 8 || roots.some((p, i) =>
            !valid(p) || roots.some((other, j) => i !== j && (p === other || p.startsWith(other + '/')))));
        paths.setAttribute('aria-invalid', bad ? 'true' : 'false');
        warning.hidden = !bad;
        let suffix = '';
        if (grant && !bad) {
            suffix = ' -s --' + roots.map(path => " --workspace-root '" + path.replaceAll("'", "'\\''") + "'").join('');
            if (helper.checked) suffix += ' --workspace-helper';
            if (database.checked) suffix += ' --workspace-database';
            if (cloud.checked) suffix += ' --workspace-cloud';
        } else if (mode.value === 'off') {
            suffix = ' -s -- --workspace-off';
        }
        for (const {field, button} of commands) {
            field.value = bad ? '' : field.defaultValue + suffix;
            button.disabled = bad;
        }
    }
    box.hidden = false;
    box.addEventListener('input', refresh);
    window.addEventListener('pageshow', refresh);
    refresh();
})();

document.addEventListener('click', async (event) => {
    const button = event.target.closest('[data-copy]');
    if (!button) {
        return;
    }
    const field = document.getElementById(button.getAttribute('data-copy'));
    if (!field) {
        return;
    }
    field.select();
    try {
        await navigator.clipboard.writeText(field.value);
    } catch {
        // Plain HTTP pages have no clipboard API; the selected text can still be copied with Ctrl+C.
        document.execCommand('copy');
    }
    // The button answers in words for a moment: "✓ Copied" (data-copied), then reads as before.
    if (button.hasAttribute('data-copying')) {
        return;
    }
    const before = button.innerHTML;
    button.setAttribute('data-copying', '');
    button.textContent = '✓ ' + (button.getAttribute('data-copied') || '');
    setTimeout(() => {
        button.innerHTML = before;
        button.removeAttribute('data-copying');
    }, 1600);
});

// Links and pictures of the site are not dragged. A press on a link that moves 4 pixels or more before it ends (a quick
// hand on the mouse) started dragging the link, and the click was lost: the menu or a tile did not open. app.css says
// the same for Chrome and Safari (-webkit-user-drag); this is for Firefox.
document.addEventListener('dragstart', (event) => {
    const el = event.target instanceof Element ? event.target : event.target.parentElement;
    if (el && el.closest('a[href], img')) {
        event.preventDefault();
    }
});

// A press whose release never reached the page. Now and then the browser gives a page the press of the mouse button
// but not its release, and nothing comes of the click: a click log (a test build of 1.2.1) caught it in Chrome on
// Windows on about one quick click in ten (links of the menu, rows of a table, the user menu alike), each time about
// 1.5 s after a page had dissolved in; the press itself was on time. The dissolve is gone, this stays as a safety net:
// the next move of the mouse shows the button already let go, and if the pointer is still on what was pressed, the
// site ends the press and clicks it, as the browser would have. Fields, presses with Ctrl and the like, and presses
// that ended in any other way are left alone.
(() => {
    const acts = 'a[href], button, summary, label, [role="button"], [data-dialog], table.row-links tbody tr';
    let press = null;
    document.addEventListener('pointerdown', (event) => {
        press = null;
        const el = event.target instanceof Element ? event.target : null;
        if (!event.isTrusted || event.pointerType !== 'mouse' || event.button !== 0 || event.ctrlKey || event.metaKey
            || event.shiftKey || event.altKey || !el || !el.closest(acts) || el.closest('input, select, textarea, [contenteditable]')) {
            return;
        }
        press = {
            el, act: el.closest(acts), at: performance.now(), id: event.pointerId,
            x: event.clientX, y: event.clientY, sx: event.screenX, sy: event.screenY,
        };
    }, true);
    const over = () => {
        press = null;
    };
    for (const name of ['pointerup', 'pointercancel', 'dragstart', 'click', 'contextmenu', 'keydown']) {
        document.addEventListener(name, over, true);
    }
    window.addEventListener('pagehide', over);
    document.addEventListener('pointermove', (event) => {
        if (!press || !event.isTrusted || event.pointerType !== 'mouse' || (event.buttons & 1) !== 0) {
            return;
        }
        const p = press;
        press = null;
        const age = performance.now() - p.at;
        const under = document.elementFromPoint(event.clientX, event.clientY);
        if (age >= 2000 || !p.el.isConnected || !under || under.closest(acts) !== p.act) {
            return;
        }
        const at = {
            bubbles: true, cancelable: true, composed: true, view: window,
            clientX: p.x, clientY: p.y, screenX: p.sx, screenY: p.sy, button: 0, buttons: 0,
        };
        p.el.dispatchEvent(new PointerEvent('pointerup', { ...at, pointerId: p.id, pointerType: 'mouse', isPrimary: true }));
        p.el.dispatchEvent(new MouseEvent('click', { ...at, detail: 1 }));
    }, { capture: true, passive: true });
})();

// "More" menus (details.dropdown): one open at a time, closed by a click elsewhere or Esc. A menu inside a table that
// scrolls sideways is placed over the page (position: fixed), so that the edge of the table does not cut it off; it
// opens upwards when there is no room below. Any menu opens rightwards when there is no room on the left (phones).
(() => {
    const closeAll = (except) => {
        for (const open of document.querySelectorAll('details.dropdown[open]')) {
            if (open !== except && !open.contains(except)) {
                open.open = false;
            }
        }
    };
    const place = (dropdown) => {
        const menu = dropdown.querySelector('.dropdown-menu');
        const summary = dropdown.querySelector('summary');
        if (!menu || !summary) {
            return;
        }
        menu.style.position = '';
        menu.style.top = '';
        menu.style.bottom = '';
        menu.style.right = '';
        menu.style.left = '';
        if (dropdown.closest('header.top')) {
            return; // app.css places the menus of the top bar
        }
        if (!dropdown.closest('.table-wrap')) {
            // The menu hangs from the right edge of its button; a button at the left of a narrow screen opens it rightwards.
            if (menu.getBoundingClientRect().left < 8) {
                menu.style.right = 'auto';
                menu.style.left = '0';
            }
            return;
        }
        const box = summary.getBoundingClientRect();
        menu.style.position = 'fixed';
        menu.style.right = Math.max(8, document.documentElement.clientWidth - box.right) + 'px';
        if (box.bottom + menu.offsetHeight + 12 > window.innerHeight && box.top > menu.offsetHeight + 12) {
            menu.style.top = (box.top - menu.offsetHeight - 6) + 'px';
        } else {
            menu.style.top = (box.bottom + 6) + 'px';
        }
    };
    // "toggle" does not bubble: listen while it goes down.
    document.addEventListener('toggle', (event) => {
        const dropdown = event.target;
        if (dropdown instanceof HTMLDetailsElement && dropdown.classList.contains('dropdown') && dropdown.open) {
            closeAll(dropdown);
            place(dropdown);
        }
    }, true);
    document.addEventListener('click', (event) => {
        if (!event.target.closest('details.dropdown')) {
            closeAll(null);
        }
    });
    document.addEventListener('keydown', (event) => {
        if (event.key !== 'Escape') {
            return;
        }
        const open = document.querySelector('details.dropdown[open]');
        if (open) {
            open.open = false;
            const summary = open.querySelector('summary');
            if (summary) {
                summary.focus();
            }
        }
    });
    // A fixed menu would stay where it was while the page moves under it.
    window.addEventListener('scroll', () => {
        for (const open of document.querySelectorAll('.table-wrap details.dropdown[open]')) {
            open.open = false;
        }
    }, { passive: true });
})();

// Small dialogs (rename a machine, change its group): [data-dialog="id"] opens <dialog id="id">, [data-dialog-close]
// or a click outside the dialog closes it. The first field gets the focus.
document.addEventListener('click', (event) => {
    const opener = event.target.closest('[data-dialog]');
    if (opener) {
        const dialog = document.getElementById(opener.getAttribute('data-dialog'));
        if (dialog && typeof dialog.showModal === 'function') {
            const menu = opener.closest('details.dropdown');
            if (menu) {
                menu.open = false;
            }
            dialog.showModal();
            const field = dialog.querySelector('input:not([type="hidden"]), select, textarea');
            if (field) {
                field.focus();
                if (typeof field.select === 'function' && field.tagName === 'INPUT') {
                    field.select();
                }
            }
        }
        return;
    }
    const closer = event.target.closest('[data-dialog-close]');
    if (closer && closer.closest('dialog')) {
        closer.closest('dialog').close();
        return;
    }
    if (event.target instanceof HTMLDialogElement && event.target.open) {
        const box = event.target.getBoundingClientRect();
        const inside = event.clientX >= box.left && event.clientX <= box.right && event.clientY >= box.top && event.clientY <= box.bottom;
        if (!inside) {
            event.target.close();
        }
    }
});

// A select with data-autosubmit sends its form as soon as the choice changes.
document.addEventListener('change', (event) => {
    const select = event.target.closest('select[data-autosubmit]');
    if (select && select.form) {
        select.form.requestSubmit ? select.form.requestSubmit() : select.form.submit();
    }
});

// Live parts: blocks of a page that show what agents and cron change carry data-part="name" and are put in place again
// every few seconds, so that a page left open shows a new machine, the tasks it sent, a finished run or a change the
// agent confirmed without F5.
// - <main data-live-page="10"> (layout.php, 'live' => 10 in the controller): the page asks for itself again (header
//   X-Custos-Live) and takes the parts with the same names from the answer, and the counters of the menu and the bell.
// - [data-live="url"] with data-live-every (dashboard, wall screen): the URL answers {parts: {name: html}, bell, counts}.
// A part is left as it is for a round while it is in use: it is being pressed (or was a moment ago), a field of it has
// the focus or was changed (a form being filled in keeps what was typed until it is sent), text in it is selected, a
// menu of it is open, a form of it is on its way, or a dialog is open over the page. A folded block (details) stays open or closed as the user left it.
// The requests do not keep the session alive; a page whose session has ended is reloaded so that the login appears.
// After a round that changed something, "custos:parts" goes to the document for the helpers below.
(() => {
    const json = document.querySelector('[data-live]');
    const block = json || document.querySelector('[data-live-page]');
    if (!block) {
        return;
    }
    const wall = block.hasAttribute('data-live-public');
    let url = json ? json.getAttribute('data-live') : null;
    if (wall && url) {
        // Keep the bearer out of both the HTML and the recurring request URL.
        const live = new URL(url, window.location.href);
        if (live.origin !== window.location.origin) return;
        url = live.href;
    }
    const seconds = parseInt(json ? block.getAttribute('data-live-every') : block.getAttribute('data-live-page'), 10);
    const every = Math.max(5, seconds || 15) * 1000;
    const scope = json ? block : document;
    const last = new WeakMap(); // the HTML each part got last time, to leave a part alone when nothing changed
    // Chart.js adds dimensions and styles to canvases. Keep the original markup for the first poll.
    const charts = block.querySelector('[data-part="task-charts"]');
    if (charts) last.set(charts, charts.innerHTML);
    let busy = false;

    // What changed is shown for a moment: a row whose state changed ([data-key] with a new data-sig) lights up, a new
    // one (a problem, a run) slides in, and a progress bar glides to its new value instead of jumping.
    const flag = (el, name, ms = 1600) => {
        el.classList.add(name);
        setTimeout(() => el.classList.remove(name), ms);
    };
    const snapshot = (part) => {
        const map = new Map();
        for (const el of part.querySelectorAll('[data-key]')) {
            map.set(el.getAttribute('data-key'), {
                sig: el.getAttribute('data-sig'),
                values: [...el.querySelectorAll('progress')].map((bar) => bar.value),
                rings: [...el.querySelectorAll('[data-ring]')].map((ring) => parseFloat(ring.getAttribute('data-ring')) || 0),
            });
        }
        return map;
    };
    const glide = (bar, from) => {
        const to = bar.value;
        if (still() || !(to > from)) {
            return;
        }
        const start = performance.now();
        bar.value = from;
        const step = (now) => {
            const k = Math.min(1, (now - start) / 900);
            bar.value = from + (to - from) * (1 - Math.pow(1 - k, 3));
            if (k < 1 && bar.isConnected) {
                window.requestAnimationFrame(step);
            }
        };
        window.requestAnimationFrame(step);
    };
    // A ring glides the same way.
    const glideRing = (ring, from) => {
        const to = parseFloat(ring.getAttribute('data-ring')) || 0;
        if (still() || !(to > from)) {
            return;
        }
        const start = performance.now();
        const step = (now) => {
            const k = Math.min(1, (now - start) / 900);
            drawRing(ring, from + (to - from) * (1 - Math.pow(1 - k, 3)));
            if (k < 1 && ring.isConnected) {
                window.requestAnimationFrame(step);
            }
        };
        drawRing(ring, from);
        window.requestAnimationFrame(step);
    };
    const mark = (part, before) => {
        for (const el of part.querySelectorAll('[data-key]')) {
            const old = before.get(el.getAttribute('data-key'));
            if (!old) {
                flag(el, 'arrived');
                continue;
            }
            if (old.sig !== null && old.sig !== el.getAttribute('data-sig')) {
                flag(el, 'changed');
            }
            el.querySelectorAll('progress').forEach((bar, i) => {
                if (old.values[i] !== undefined) {
                    glide(bar, old.values[i]);
                }
            });
            el.querySelectorAll('[data-ring]').forEach((ring, i) => {
                if (old.rings[i] !== undefined) {
                    glideRing(ring, old.rings[i]);
                }
            });
        }
    };

    // A field changed by hand keeps its part as it is until the page is sent or opened again.
    const touch = (event) => {
        const field = event.target;
        // A fleet filter is restored after replacement. Only unsaved form edits pin a live part.
        if (field instanceof Element && field.matches('input, select:not([data-fleet-group]), textarea')) {
            const part = field.closest('[data-part]');
            if (part && part.dataset.part !== 'saved-files') {
                part.setAttribute('data-touched', '');
            }
        }
    };
    document.addEventListener('input', touch);
    document.addEventListener('change', touch);

    // A press on a part: the part stays until the press has ended and its click has had time to open what it opens.
    // Put in place under the pointer, a new copy of the button or tile would not get the end of the press, so the
    // click would be lost.
    let pressedOn = null;
    let pressTimer = 0;
    document.addEventListener('pointerdown', (event) => {
        clearTimeout(pressTimer);
        pressedOn = event.target instanceof Element ? event.target : null;
    }, true);
    const pressEnded = () => {
        clearTimeout(pressTimer);
        pressTimer = setTimeout(() => {
            pressedOn = null;
        }, 1000);
    };
    document.addEventListener('pointerup', pressEnded, true);
    document.addEventListener('pointercancel', pressEnded, true);

    const inUse = (part) => {
        const focus = document.activeElement;
        if ((pressedOn && part.contains(pressedOn)) || part.hasAttribute('data-touched')
            || (focus && part.contains(focus) && focus.matches('input, select, textarea, [contenteditable]')
                && (!focus.hasAttribute('data-fleet-group') || (CSS.supports('selector(:open)') && focus.matches(':open'))))
            || part.querySelector('details.dropdown[open], form[data-sending]')) {
            return true;
        }
        const selection = window.getSelection();
        return !!selection && !selection.isCollapsed && selection.rangeCount > 0
            && part.contains(selection.getRangeAt(0).commonAncestorContainer);
    };

    const folds = (part) => [...part.querySelectorAll('details:not(.dropdown)')];
    const foldKey = (el, i) => el.id || el.getAttribute('data-key') || String(i);
    const put = (part, html) => {
        if (last.has(part) ? last.get(part) === html : part.innerHTML === html) {
            last.set(part, html);
            return false;
        }
        const open = new Map(folds(part).map((el, i) => [foldKey(el, i), el.open]));
        const before = snapshot(part);
        const receipt = part.querySelector('.catalog-result:not(:empty)');
        const wrap = part.querySelector('.heatmap')?.parentElement;
        const previous = wrap && { scrollLeft: wrap.scrollLeft, scrollTop: wrap.scrollTop };
        const focus = part.id === 'fleet-list' && part.contains(document.activeElement) ? document.activeElement : null;
        part.innerHTML = html;
        if (receipt) part.querySelector('.catalog-result')?.replaceWith(receipt);
        if (previous) {
            const { scrollLeft, scrollTop } = previous;
            queueMicrotask(() => part.querySelector('.heatmap')?.parentElement.scrollTo(scrollLeft, scrollTop));
        }
        if (focus) {
            // Wait for custos:parts to restore the filter and expanded rows before returning keyboard focus.
            queueMicrotask(() => {
                const attr = ['data-filter', 'data-fleet-repeated', 'data-fleet-group', 'aria-controls', 'href'].find(name => focus.hasAttribute(name));
                if (!attr || document.activeElement !== document.body) return;
                const replacement = [...part.querySelectorAll('[' + attr + ']')]
                    .find(el => el.getAttribute(attr) === focus.getAttribute(attr) && el.getClientRects().length);
                replacement?.focus({ preventScroll: true });
            });
        }
        last.set(part, html);
        folds(part).forEach((el, i) => {
            const was = open.get(foldKey(el, i));
            if (was !== undefined && was !== el.open) {
                el.open = was;
            }
        });
        mark(part, before);
        return true;
    };

    const counters = (bell, counts, bellError) => {
        if (typeof bell === 'number') {
            for (const el of document.querySelectorAll('[data-bell]')) {
                const was = Number(el.dataset.bell);
                el.dataset.bell = String(bell);
                el.dataset.error = bellError ? '1' : '0';
                el.textContent = bell > 99 ? '99+' : String(bell);
                el.parentElement.querySelector('[data-bell-count]').textContent = String(bell);
                el.parentElement.querySelector('[data-bell-error]').hidden = !bellError;
                el.hidden = bell === 0;
                if (bell > was) {
                    flag(el, 'bump', 700);
                }
            }
        }
        for (const [key, n] of Object.entries(counts || {})) {
            for (const el of document.querySelectorAll('[data-nav-count="' + key + '"]')) {
                const was = parseInt(el.textContent, 10) || 0;
                el.textContent = String(n);
                el.hidden = n === 0;
                if (n > was) {
                    flag(el, 'bump', 700);
                }
            }
        }
    };

    // Workspace and package transfers still warn on the first failure.
    const offline = (on) => {
        if (wall) return;
        for (const el of block.querySelectorAll('[data-live-offline]')) {
            el.hidden = !on;
        }
    };

    // A missing progress report is local to one run. A missing wall response ages the entire display,
    // including while a request is stuck or the browser is asleep. Use elapsed time, not the TV's time zone.
    let lastWallResponse = Date.now();
    const updateWallAge = () => {
        const elapsed = Math.max(0, Date.now() - lastWallResponse);
        const offline = block.querySelector('[data-live-offline]');
        const ago = ms => block.dataset.wallMinutes.replace('{n}', Math.floor(ms / 60000));
        offline.hidden = elapsed < 2 * every;
        if (!offline.hidden) {
            const age = offline.querySelector('[data-wall-age]');
            if (age.textContent !== ago(elapsed)) age.textContent = ago(elapsed);
        }
        for (const report of block.querySelectorAll('[data-wall-report]')) {
            const age = elapsed + Number(report.dataset.wallReport) * 1000;
            const stale = age >= 2 * every;
            report.parentElement.toggleAttribute('data-stale', stale);
            report.hidden = !stale;
            if (stale) {
                const label = report.dataset.template.replace('{ago}', ago(age)) + ' · ';
                if (report.textContent !== label) report.textContent = label;
            }
        }
    };
    if (wall) {
        setInterval(updateWallAge, 1000);
        document.addEventListener('visibilitychange', updateWallAge);
    }

    // The fresh parts, the bell and the menu counters: from the JSON of the live URL, or from the page itself.
    const fetchFresh = async signal => {
        const headers = url ? { 'Accept': 'application/json' } : { 'X-Custos-Live': '1' };
        if (wall && url) {
            headers['X-Custos-Token'] = new URLSearchParams(window.location.search).get('token') || '';
        }
        const revision = block.querySelector('[data-fleet-revision]');
        if (revision) {
            headers['X-Custos-Fleet'] = revision.dataset.fleetRevision;
        }
        const response = await fetch(url || window.location.href, {
            headers, signal,
            // A custom credential header must not follow a redirect to another origin.
            redirect: wall ? 'error' : 'follow',
            credentials: wall ? 'omit' : 'same-origin',
            cache: 'no-store',
        });
        // 401: the session has ended; 403 on the wall screen: its token was replaced; 503 with X-Custos-Maintenance:
        // the site is being updated. The page shows why (the update page reloads itself until the site is back).
        if (response.status === 401 || (response.status === 403 && block.hasAttribute('data-live-public'))
            || ([403, 404].includes(response.status) && block.querySelector('.workspace'))
            || (response.status === 503 && response.headers.get('X-Custos-Maintenance'))) {
            window.location.reload();
            return null;
        }
        if (!response.ok) {
            throw new Error('HTTP ' + response.status);
        }
        if (url) {
            const data = await response.json();
            if (wall && (typeof data?.parts?.board !== 'string' || !data.parts.board.includes('data-wall-deck'))) {
                throw new Error('Invalid wall response');
            }
            const shown = document.querySelector('footer[data-version]');
            if (data.version && shown && data.version !== shown.dataset.version) {
                window.location.reload();
                return null;
            }
            return data;
        }
        // Somewhere else now (the machine or task was deleted): the page stays as it is.
        if (response.redirected) {
            return {};
        }
        const doc = new DOMParser().parseFromString(await response.text(), 'text/html');
        // The site was updated meanwhile: the whole page, with the new scripts and styles.
        const version = doc.querySelector('footer[data-version]');
        const shown = document.querySelector('footer[data-version]');
        if (version && shown && version.getAttribute('data-version') !== shown.getAttribute('data-version')) {
            window.location.reload();
            return null;
        }
        const parts = {};
        for (const el of doc.querySelectorAll('[data-part]')) {
            parts[el.getAttribute('data-part')] = el.innerHTML;
        }
        const bell = doc.querySelector('[data-bell]');
        const counts = {};
        for (const el of doc.querySelectorAll('[data-nav-count]')) {
            counts[el.getAttribute('data-nav-count')] = parseInt(el.textContent, 10) || 0;
        }
        const files = doc.getElementById('saved-files');
        const saved = files && new Set([...files.querySelectorAll('[data-saved-file]')].map(el => el.dataset.savedFile));
        return { parts, bell: bell ? Number(bell.dataset.bell) : undefined, bellError: bell?.dataset.error === '1', counts, saved };
    };

    let requested = false;
    const refresh = async () => {
        if (busy || document.hidden) {
            return;
        }
        busy = true;
        const controller = wall ? new AbortController() : null;
        const timeout = wall ? setTimeout(() => controller.abort(), every * 2 / 3) : null;
        try {
            const data = await fetchFresh(controller?.signal);
            if (data === null || requested) {
                return;
            }
            offline(false);
            if (data.saved) document.dispatchEvent(new CustomEvent('custos:catalog', { detail: data.saved }));
            // A question or a small form open over the page: its button may belong to a part, so nothing moves.
            if (document.querySelector('dialog[open]')) {
                return;
            }
            let changed = false;
            for (const [name, html] of Object.entries(data.parts || {})) {
                const part = scope.querySelector('[data-part="' + name + '"]');
                if (part && (wall || !inUse(part)) && put(part, html)) {
                    changed = true;
                }
            }
            if (wall) {
                lastWallResponse = Date.now();
                updateWallAge();
            }
            counters(data.bell, data.counts, data.bellError);
            if (changed) {
                document.dispatchEvent(new CustomEvent('custos:parts'));
            }
        } catch {
            // The server is unreachable for a moment: try again on the next round.
            offline(true);
        } finally {
            if (wall) clearTimeout(timeout);
            busy = false;
            if (requested) {
                requested = false;
                refresh();
            }
        }
    };

    // Discard a poll started before a completed transfer and coalesce concurrent completions.
    document.addEventListener('custos:refresh', () => {
        if (busy) requested = true;
        else refresh();
    });
    document.addEventListener('submit', event => {
        if (pressedOn && event.target.contains(pressedOn)) pressedOn = null;
    });
    setInterval(refresh, every);
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden) {
            refresh();
        }
    });
})();

// The wall screen changes slides on its own clock. Each live response can replace the cards without changing that clock.
(() => {
    const board = document.querySelector('body.wall [data-part="board"]');
    if (!board) {
        return;
    }

    let view = null;
    let page = -1; // The overview comes before the first fleet page.
    let nextMachine = null;
    let fleetPages = 0;
    let lists = [];

    // Keep an item of the current group in view when rows are added or removed by a poll.
    const readList = element => {
        const name = element.dataset.wallList;
        const limit = Number(element.dataset.limit);
        const items = [...element.querySelectorAll('[data-wall-item]')];
        const old = lists.find(list => list.name === name);
        const anchors = old?.items.slice(old.start, old.start + limit).map(item => item.dataset.wallItem) || [];
        const index = items.findIndex(item => anchors.includes(item.dataset.wallItem));
        const start = index >= 0 ? Math.floor(index / limit) * limit : (old?.start < items.length ? old.start : 0);
        return { name, items, start, limit, range: element.querySelector('[data-wall-range]') };
    };
    const showList = ({ items, limit, start, range }) => {
        items.forEach((item, i) => { item.hidden = i < start || i >= start + limit; });
        if (range) {
            range.textContent = items.length <= limit ? String(items.length) : range.dataset.template
                .replace('{from}', start + 1).replace('{to}', Math.min(items.length, start + limit)).replace('{all}', items.length);
        }
    };
    let capacity = 1;
    let anchor = null;
    let duration = 0;
    let timer = 0;

    const present = (previousStart = page * capacity) => {
        if (!view) {
            return;
        }
        const { overview, fleet, grid, cards, indicator } = view;
        const onFleet = page >= 0;
        overview.hidden = onFleet;
        if (fleet) fleet.hidden = !onFleet;
        if (!onFleet) {
            lists.forEach(showList);
            return;
        }

        // Measure below the heading without cards temporarily causing a vertical scrollbar during refresh or resize.
        grid.classList.add('wall-grid-measuring');
        const style = getComputedStyle(grid);
        const columnGap = parseFloat(style.columnGap) || 0;
        const rowGap = parseFloat(style.rowGap) || 0;
        const cardWidth = parseFloat(style.getPropertyValue('--wall-card-width'));
        const cardHeight = parseFloat(style.gridAutoRows);
        const bounds = grid.getBoundingClientRect();
        const bottomPadding = parseFloat(getComputedStyle(document.body).paddingBottom) || 0;
        const height = document.documentElement.clientHeight - (bounds.top + window.scrollY) - bottomPadding;
        grid.classList.remove('wall-grid-measuring');
        const columns = Math.max(1, Math.floor((bounds.width + columnGap) / (cardWidth + columnGap)) || 1);
        const rows = Math.max(1, Math.floor((height + rowGap) / (cardHeight + rowGap)) || 1);
        grid.style.setProperty('--wall-columns', columns);
        capacity = columns * rows;

        const anchoredIndex = cards.findIndex((card) => card.dataset.wallMachine === anchor);
        const index = anchoredIndex < 0 ? Math.min(previousStart, cards.length - 1) : anchoredIndex;
        page = Math.floor(index / capacity);
        const start = page * capacity;
        anchor = cards[index].dataset.wallMachine;
        cards.forEach((card, i) => { card.hidden = i < start || i >= start + capacity; });
        if (indicator) {
            const template = indicator.dataset.template || '{current} / {total}';
            indicator.textContent = template.replace('{current}', page + 1).replace('{total}', Math.ceil(cards.length / capacity));
        }
    };

    const schedule = () => {
        clearTimeout(timer);
        if (duration > 0 && !document.hidden) {
            timer = setTimeout(advance, duration);
        }
    };
    const advance = () => {
        if (document.hidden) return;
        const { cards } = view;
        const next = page < 0 ? Math.max(0, cards.findIndex(card => card.dataset.wallMachine === nextMachine))
            : (page + 1) * capacity;
        const incidents = lists.some(list => list.name === 'incidents' && list.items.length);
        if (next >= cards.length || (incidents && fleetPages >= 2)) {
            // Advance groups on return to the visible overview only. Keep the next fleet position separately.
            nextMachine = cards[next]?.dataset.wallMachine ?? null;
            page = -1;
            anchor = null;
            fleetPages = 0;
            for (const list of lists) {
                list.start = list.start + list.limit >= list.items.length ? 0 : list.start + list.limit;
            }
        } else {
            page = Math.floor(next / capacity);
            anchor = cards[next].dataset.wallMachine;
            fleetPages++;
        }
        present();
        schedule();
    };

    const sync = () => {
        const deck = board.querySelector('[data-wall-deck]');
        const overview = deck?.querySelector('[data-wall-overview]');
        const fleet = deck?.querySelector('[data-wall-fleet]');
        const grid = fleet?.querySelector('[data-wall-grid]');
        const cards = grid ? [...grid.querySelectorAll('[data-wall-machine]')] : [];
        const previousDuration = duration;
        const previousStart = page * capacity;
        const previousCards = page < 0 ? [] : view.cards.slice(previousStart, previousStart + capacity);
        const seconds = Number(deck?.dataset.seconds);
        const validSeconds = Number.isInteger(seconds) && seconds >= 5 && seconds <= 300;
        lists = overview ? [...overview.querySelectorAll('[data-wall-list]')].map(readList) : [];
        if (deck) {
            const server = board.parentElement.querySelector('[data-wall-server]');
            server.textContent = deck.dataset.server;
            document.title = board.parentElement.dataset.wallTitle + ' · ' + deck.dataset.server;
        }
        view = overview ? { overview, fleet, grid, cards, indicator: fleet?.querySelector('[data-wall-page]') } : null;
        const rotate = cards.length > 0 || lists.some(list => list.items.length > list.limit);
        duration = view && rotate ? (validSeconds ? seconds : 10) * 1000 : 0;
        if (cards.length === 0) {
            page = -1;
            fleetPages = 0;
            nextMachine = anchor = null;
        } else if (page >= 0 && !cards.some((card) => card.dataset.wallMachine === anchor)) {
            const ids = new Set(cards.map((card) => card.dataset.wallMachine));
            // A removed anchor can leave other cards from its page; keep one of them visible if possible.
            anchor = previousCards.find((card) => ids.has(card.dataset.wallMachine))?.dataset.wallMachine ?? null;
        }
        present(previousStart);
        if (duration !== previousDuration) {
            schedule();
        }
    };

    document.addEventListener('visibilitychange', schedule);
    window.addEventListener('resize', () => present());
    const header = board.parentElement.querySelector('.wall-head');
    if (header && typeof ResizeObserver !== 'undefined') {
        // At narrow widths the offline message may add a line while the card data stays the same.
        new ResizeObserver(() => present()).observe(header);
    }
    document.addEventListener('custos:parts', sync);
    sync();
})();

// The machine update picker starts with outdated machines. Checking a machine narrows the scope until the
// administrator explicitly chooses a different one. Live updates leave a touched picker in place as usual.
(() => {
    const selector = 'form[data-update-selection]';
    const selectedMachines = (form) => form.querySelector('input[name="agent_ids[]"]:enabled:checked');
    const sync = (form) => {
        const target = form.elements.target.value;
        const group = form.elements.group_id;
        const emptySelection = target === 'selected' && !selectedMachines(form);
        if (group) {
            group.disabled = target !== 'group';
            group.closest('label').hidden = group.disabled;
        }
        const ready = target !== '' && !emptySelection && (target !== 'group' || !!group?.value);
        for (const button of form.querySelectorAll('button[name="kind"]')) {
            button.disabled = !ready;
        }
        form.querySelector('[data-update-selection-empty]').hidden = !emptySelection;
        return ready;
    };
    const init = () => {
        const form = document.querySelector(selector);
        if (form) {
            const target = form.elements.target;
            if (!target.value) {
                target.value = selectedMachines(form) ? 'selected' : 'outdated';
            }
            sync(form);
        }
    };
    document.addEventListener('change', (event) => {
        const field = event.target;
        const form = field instanceof Element ? field.closest(selector) : null;
        if (!form) {
            return;
        }
        if (field.name === 'agent_ids[]') {
            form.elements.target.value = 'selected'; // stays selected when the last check is removed
        } else if (field.name === 'target' && field.value !== 'selected') {
            for (const box of form.querySelectorAll('input[name="agent_ids[]"]:checked')) {
                box.checked = false;
            }
        }
        sync(form);
    });
    document.addEventListener('submit', (event) => {
        if (event.target.matches(selector) && !sync(event.target)) {
            event.preventDefault();
        }
    }, true);
    document.addEventListener('custos:parts', init);
    window.addEventListener('pageshow', init);
    init();
})();

// Upgraded servers may still have the 100 MiB limit. Warn before sending a large multipart request.
document.querySelectorAll('input[type="file"][data-upload-limit]').forEach(input => {
    const limit = Number(input.dataset.uploadLimit);
    if (limit > 0) {
        const check = () => input.setCustomValidity(input.files[0]?.size > limit ? input.dataset.tooLarge : '');
        input.addEventListener('change', check);
        input.form.addEventListener('reset', () => input.setCustomValidity(''));
        window.addEventListener('pageshow', check);
        check();
    }
});

// CUSTOS ZIPs carry their version in the manifest. Only the 7-Zip installer needs these fields.
(() => {
    const form = document.querySelector('[data-package-upload]');
    if (!form) {
        return;
    }
    const fields = form.querySelector('[data-installer-fields]');
    const sync = () => {
        const file = form.elements.package.files[0];
        const installer = !!file && /\.exe$/i.test(file.name) && !/^CUSTOS-(?:Legacy-)?Setup-/i.test(file.name);
        fields.hidden = !installer;
        form.elements.version.disabled = !installer;
        form.elements.version.required = installer;
        form.elements.sha256.disabled = !installer;
    };
    form.elements.package.addEventListener('change', sync);
    window.addEventListener('pageshow', sync);
    sync();
})();

// After a confirmed action, return to the same part of the stored-file list on the freshly rendered page.
(() => {
    const saved = document.getElementById('saved-files');
    if (!saved) {
        return;
    }
    const tools = saved.querySelector('[data-saved-tools]');
    const search = saved.querySelector('[data-saved-search]');
    const bulk = document.getElementById('saved-files-delete');
    let rows = [];
    let boxes = [];
    const storageKey = 'custos-saved-files:' + window.location.pathname;
    const selected = () => boxes.filter(box => box.checked).map(box => box.value);

    const filter = () => {
        const words = search.value.toLowerCase().trim().split(/\s+/);
        for (const row of rows) {
            const version = row.dataset.savedFile.split(':', 2)[1];
            const name = (row.dataset.savedName + ' ' + version).toLowerCase();
            row.hidden = !words.every(word => name.includes(word));
        }
        for (const group of saved.querySelectorAll('.catalog-files')) {
            group.hidden = !group.querySelector('[data-saved-file]:not([hidden])');
        }
        saved.querySelector('[data-saved-no-matches]').hidden = !rows.length || rows.some(row => !row.hidden);
    };

    if (tools) {
        const count = bulk.querySelector('[data-saved-count]');
        const submit = bulk.querySelector('button');
        const confirmation = bulk.dataset.confirm;
        const syncSelection = () => {
            const n = selected().length;
            count.textContent = count.dataset.savedCount.replace('{n}', n);
            bulk.dataset.confirm = confirmation.replace('{n}', n);
            submit.disabled = n === 0;
        };
        const bindRows = () => {
            const keep = new Set(selected());
            rows = [...saved.querySelectorAll('[data-saved-file]')];
            boxes = [...saved.querySelectorAll('input[name="files[]"]')];
            for (const box of boxes) {
                box.hidden = false;
                box.checked = keep.has(box.value);
            }
            tools.hidden = !rows.length;
            filter();
            syncSelection();
        };
        document.addEventListener('custos:parts', bindRows);
        search.addEventListener('input', filter);
        saved.addEventListener('change', syncSelection);
        window.addEventListener('pageshow', syncSelection);
        bindRows();
    }

    document.addEventListener('submit', event => {
        const form = event.target;
        if (event.defaultPrevented || !saved.contains(form) || !form.elements.return_to_saved) {
            return;
        }
        const visible = rows.filter(row => !row.hidden);
        const current = form.closest('[data-saved-file]');
        const checked = selected();
        const top = tools.getBoundingClientRect().bottom;
        const index = visible.indexOf(current);
        const anchors = current ? [current, visible[index + 1], visible[index - 1]]
            : [visible.find(row => !checked.includes(row.dataset.savedFile) && row.getBoundingClientRect().bottom > top)];
        const state = {
            filter: search.value,
            checked: form === bulk ? [] : checked,
            scroll: window.scrollY,
            anchors: anchors.filter(Boolean).map(row => ({
                file: row.dataset.savedFile,
                top: (current && row === visible[index + 1] ? current : row).getBoundingClientRect().top,
            })),
        };
        try {
            sessionStorage.setItem(storageKey, JSON.stringify(state));
        } catch {
            // The server still opens the list and the browser follows its URL fragment.
        }
    });

    window.addEventListener('pageshow', event => {
        if (event.persisted || !saved.open || window.location.hash !== '#saved-files') {
            return;
        }
        let state;
        try {
            state = JSON.parse(sessionStorage.getItem(storageKey));
            sessionStorage.removeItem(storageKey);
        } catch {
            return;
        }
        if (!state || !search) {
            return;
        }
        search.value = state.filter;
        filter();
        for (const box of boxes) {
            box.checked = state.checked.includes(box.value);
        }
        saved.dispatchEvent(new Event('change'));
        requestAnimationFrame(() => {
            for (const anchor of state.anchors) {
                const row = rows.find(row => !row.hidden && row.dataset.savedFile === anchor.file);
                if (row) {
                    window.scrollBy(0, row.getBoundingClientRect().top - anchor.top);
                    row.focus({ preventScroll: true });
                    return;
                }
            }
            window.scrollTo(0, state.scroll);
        });
    });
})();

// Forms with conditional parts (task editor, agent settings, updates):
// - [data-show-if="name=a|b&other!=c"] is shown only while the fields of its scope have these values. The scope is
//   the nearest [data-scope]; inside a row of a list the names are the last part: "kind" stands for sources[3][kind].
// - [data-add-row="x"] adds a copy of <template data-row-template="x"> to [data-rows="x"]; [data-remove-row] removes
//   its row ([data-row]).
// - Hidden parts are left out of the browser's form check: a field of a hidden part (the timer interval of a daily
//   task) cannot show its message, so the browser would silently refuse to send the form. Visible fields are checked
//   as usual; the server checks everything again.
// - In the task editor the account list of a row shows only accounts of the kind the row needs, and 7z is offered
//   only while every destination can seek (client spec 6.5).
(() => {
    const fieldsOf = (scope, name) => [...scope.querySelectorAll('input[name], select[name], textarea[name]')]
        .filter((f) => f.closest('[data-scope]') === scope && (f.name === name || f.name.endsWith('[' + name + ']')));

    const valueOf = (scope, name) => {
        for (const field of fieldsOf(scope, name)) {
            if (field.type === 'radio' || field.type === 'checkbox') {
                if (field.checked) {
                    return field.value;
                }
            } else {
                return field.value;
            }
        }
        return '';
    };

    const holds = (scope, condition) => condition.split('&').every((part) => {
        const m = /^([^!=]+)(!?=)(.*)$/.exec(part.trim());
        if (!m) {
            return true;
        }
        const match = m[3].split('|').includes(valueOf(scope, m[1]));
        return m[2] === '=' ? match : !match;
    });

    const editorChecks = (editor) => {
        const seekable = (editor.getAttribute('data-seekable') || '').split('|');
        const kinds = [...editor.querySelectorAll('select[data-destination-kind]')].map((s) => s.value);
        const mirror = valueOf(editor, 'backup_type') === 'mirror';
        const archive = valueOf(editor, 'archive[format]') !== 'none';
        const bad = kinds.some((k) => !seekable.includes(k));
        for (const radio of editor.querySelectorAll('input[data-needs-seekable]')) {
            // A 7z already chosen stays chosen (the server explains why it cannot be saved); it is not offered anew.
            radio.disabled = editor.disabled || (bad && !radio.checked);
        }
        for (const hint of editor.querySelectorAll('[data-seekable-hint]')) {
            hint.hidden = !bad;
        }
        const layoutName = editor.querySelector('[data-layout-name]');
        if (layoutName) {
            layoutName.hidden = mirror || (!archive && valueOf(editor, 'separate_folders') !== '1');
            layoutName.querySelector('input').disabled = layoutName.hidden;
        }
        const shortening = editor.querySelector('[data-path-shortening]');
        if (shortening) {
            const fileSystems = shortening.dataset.pathShortening.split('|');
            let reason = 'hint';
            if (shortening.dataset.shorteningSupported !== '1') {
                reason = 'agent';
            } else if (mirror) {
                reason = 'mirror';
            } else if (archive) {
                reason = 'archive';
            } else if (editor.querySelector('[data-ssh-source]')) {
                reason = 'ssh';
            } else if (!editor.querySelector('[data-source-kind]')) {
                reason = 'source';
            } else if (!kinds.some(kind => fileSystems.includes(kind))) {
                reason = 'destination';
            }
            for (const field of shortening.querySelectorAll('input')) {
                field.disabled = reason !== 'hint';
            }
            const hint = shortening.querySelector('#path-shortening-hint');
            const message = JSON.parse(shortening.dataset.shorteningHints)[reason];
            if (hint.textContent !== message) {
                hint.textContent = message;
            }
        }
    };

    const describeDestination = (row) => {
        const kind = row.querySelector('[data-destination-kind]');
        const list = row.closest('[data-new-destination]');
        const hostKinds = list.dataset.hostKinds.split('|');
        const targetField = { usb: 'usb_label', s3: 'bucket' }[kind.value] || (hostKinds.includes(kind.value) ? 'host' : '');
        const path = valueOf(row, 'path').trim();
        const target = targetField ? valueOf(row, targetField).trim() : '';
        row.querySelector('[data-destination-name]').textContent = [target, path].filter(Boolean).join(' · ') || list.dataset.newDestination;
        row.querySelector('[data-destination-type]').textContent = kind.selectedOptions[0]?.textContent || '';
    };

    const filterAccounts = (editor, row, reset) => {
        let map = {};
        try {
            map = JSON.parse(editor.getAttribute('data-credential-kinds') || '{}');
        } catch {
            return;
        }
        const select = row.querySelector('select[data-credential-select]');
        if (!select) {
            return;
        }
        const need = map[valueOf(row, 'kind')] || '';
        for (const option of select.querySelectorAll('option[data-kind]')) {
            option.hidden = option.getAttribute('data-kind') !== need;
            if (option.hidden && option.selected && reset) {
                select.value = '';
            }
        }
    };

    const update = (changed) => {
        for (const el of document.querySelectorAll('[data-show-if]')) {
            const scope = el.parentElement ? el.parentElement.closest('[data-scope]') : null;
            if (scope) {
                const was = el.hidden;
                el.hidden = !holds(scope, el.getAttribute('data-show-if'));
                // A part that appears after a choice fades in, so the eye finds what was added.
                if (changed !== null && was && !el.hidden) {
                    el.classList.add('appearing');
                    setTimeout(() => el.classList.remove('appearing'), 400);
                }
            }
        }
        // [data-placeholders='{"folder": "D:\\Data", ...}']: the example in an empty field follows the kind of its row.
        for (const field of document.querySelectorAll('[data-placeholders]')) {
            const scope = field.closest('[data-scope]');
            try {
                const examples = JSON.parse(field.getAttribute('data-placeholders') || '{}');
                field.placeholder = (scope && examples[valueOf(scope, 'kind')]) || '';
            } catch {
                // A broken list leaves the example the page came with.
            }
        }
        for (const editor of document.querySelectorAll('[data-editor]')) {
            editorChecks(editor);
            for (const row of editor.querySelectorAll('[data-row]')) {
                filterAccounts(editor, row, changed !== null && row.contains(changed));
            }
            editor.querySelectorAll('.destination-row').forEach(describeDestination);
        }
    };

    let counter = 0;
    document.addEventListener('click', (event) => {
        const add = event.target.closest('[data-add-row]');
        if (add) {
            const name = add.getAttribute('data-add-row');
            const template = document.querySelector('template[data-row-template="' + name + '"]');
            const rows = document.querySelector('[data-rows="' + name + '"]');
            if (template && rows) {
                const index = 'n' + Date.now().toString(36) + (counter++);
                rows.insertAdjacentHTML('beforeend', template.innerHTML.split('__i__').join(index));
                update(null);
                const first = rows.lastElementChild?.querySelector('[data-destination-kind], input[type="text"]');
                if (first) {
                    first.focus();
                }
            }
            return;
        }
        const remove = event.target.closest('[data-remove-row]');
        if (remove) {
            const row = remove.closest('[data-row]');
            if (row) {
                const destinationList = row.closest('[data-new-destination]');
                const nextFocus = destinationList && (row.nextElementSibling?.querySelector('summary')
                    || row.previousElementSibling?.querySelector('summary')
                    || destinationList.parentElement.querySelector('[data-add-row="destinations"]'));
                row.remove();
                update(null);
                nextFocus?.focus();
            }
        }
    });
    document.addEventListener('change', (event) => update(event.target));
    document.addEventListener('input', (event) => {
        if (event.target.matches('select, input[type="radio"], input[type="checkbox"]')) {
            update(event.target);
        } else {
            const destination = event.target.closest('.destination-row');
            if (destination) {
                describeDestination(destination);
            }
        }
    });
    // Capture phase: runs before the data-confirm question, so nothing is asked about a form that cannot be sent yet.
    document.addEventListener('submit', (event) => {
        const form = event.target;
        if (!form.hasAttribute('data-check-visible')) {
            return;
        }
        for (const field of form.elements) {
            if (!field.willValidate || field.closest('[hidden]') || field.checkValidity()) {
                continue;
            }
            event.preventDefault();
            event.stopImmediatePropagation();
            const folded = field.closest('details:not([open])');
            if (folded) {
                folded.open = true;
            }
            field.reportValidity();
            return;
        }
    }, true);

    const init = () => {
        if (document.querySelector('[data-show-if], [data-editor]')) {
            for (const el of document.querySelectorAll('[data-show-if]')) {
                const form = el.closest('form');
                if (form) {
                    form.noValidate = true;
                    form.setAttribute('data-check-visible', '');
                }
            }
            update(null);
        }
    };
    init();
    // A live part may bring a form with conditional parts (agent settings, updates): it is set up the same way.
    document.addEventListener('custos:parts', init);
})();

// SMTP form: choosing SSL or STARTTLS fills in the usual port (465 or 587), unless a non-standard port was typed in;
// the SMTP login is copied into the sender address while the two are the same (usually they are). Both stay editable.
(() => {
    const block = document.querySelector('[data-smtp]');
    if (!block) {
        return;
    }
    const encryption = block.querySelector('[name="smtp_encryption"]');
    const port = block.querySelector('[name="smtp_port"]');
    const login = block.querySelector('[name="smtp_user"]');
    const from = block.querySelector('[name="mail_from"]');
    const ports = { ssl: '465', starttls: '587', none: '25' };
    if (encryption && port) {
        encryption.addEventListener('change', () => {
            const standard = port.value === '' || Object.values(ports).includes(port.value);
            if (standard && ports[encryption.value]) {
                port.value = ports[encryption.value];
            }
        });
    }
    if (login && from) {
        let same = from.value === '' || from.value === login.value;
        from.addEventListener('input', () => {
            same = from.value === '' || from.value === login.value;
        });
        login.addEventListener('input', () => {
            if (same) {
                from.value = login.value.includes('@') ? login.value : '';
            }
        });
    }
})();

// Charts of the task page (7.4): source size, written volume and duration of the latest runs, anomalies in red.
// Chart.js (public/assets/vendor) is loaded only on that page; the data comes in <script id="task-chart-data">.
// A click on a point opens that run.
const drawTaskCharts = (holder, canvases) => {
    let data;
    try {
        data = JSON.parse(holder.textContent);
    } catch {
        return;
    }
    const css = getComputedStyle(document.documentElement);
    const color = (name, fallback) => (css.getPropertyValue(name) || '').trim() || fallback;
    const text = data.text;
    const bytes = (value) => {
        if (value === null || value === undefined) {
            return '—';
        }
        let v = Number(value);
        let i = 0;
        while (v >= 1024 && i < text.units.length - 1) {
            v /= 1024;
            i++;
        }
        const number = i === 0 ? String(Math.round(v)) : v.toFixed(v < 10 ? 1 : 0).replace('.', text.decimal);
        return number + ' ' + text.units[i];
    };
    const minutes = (seconds) => seconds === null ? '—' : (Math.round(seconds / 6) / 10).toString().replace('.', text.decimal) + ' ' + text.minutes;
    const accent = color('--info', '#1f5fbf');
    const bad = color('--bad', '#b3261e');
    const muted = color('--muted', '#687083');
    const grid = color('--border', '#dde1e8');
    window.Chart.defaults.color = muted;
    window.Chart.defaults.font.family = css.fontFamily;
    const pointColors = data.anomaly.map((a, i) => a || data.status[i] === 'error' ? bad : accent);
    const pointSizes = data.anomaly.map((a) => a ? 6 : 2);

    const make = (canvas, kind, values, format) => new window.Chart(canvas, {
        type: kind,
        data: {
            labels: data.labels,
            datasets: [{
                data: values,
                borderColor: accent,
                backgroundColor: kind === 'bar' ? pointColors : accent,
                pointBackgroundColor: pointColors,
                pointBorderColor: pointColors,
                pointRadius: pointSizes,
                pointHoverRadius: 7,
                borderWidth: 2,
                tension: 0.2,
                spanGaps: true,
            }],
        },
        options: {
            responsive: true,
            maintainAspectRatio: false,
            animation: false,
            interaction: { mode: 'index', intersect: false },
            plugins: {
                legend: { display: false },
                tooltip: {
                    callbacks: {
                        label: (item) => {
                            const lines = [format(item.raw)];
                            if (canvas.getAttribute('data-chart') === 'source' && data.files[item.dataIndex] !== null) {
                                lines.push(text.files + ': ' + Number(data.files[item.dataIndex]).toLocaleString());
                            }
                            if (data.anomaly[item.dataIndex]) {
                                lines.push(text.anomaly);
                            }
                            return lines;
                        },
                    },
                },
            },
            scales: {
                // Days under the axis, the full time in the tooltip.
                x: { ticks: { maxTicksLimit: 8, maxRotation: 0, autoSkipPadding: 12, callback: (value) => data.days[value] }, grid: { display: false } },
                y: { beginAtZero: true, ticks: { callback: (value) => format(value), maxTicksLimit: 5 }, grid: { color: grid } },
            },
            onClick: (event, elements) => {
                if (elements.length > 0 && data.runs[elements[0].index]) {
                    window.location.href = data.runs[elements[0].index];
                }
            },
        },
    });

    for (const canvas of canvases) {
        const which = canvas.getAttribute('data-chart');
        if (which === 'source') {
            make(canvas, 'line', data.source, bytes);
        } else if (which === 'written') {
            make(canvas, 'bar', data.written, bytes);
        } else if (which === 'duration') {
            make(canvas, 'line', data.duration, minutes);
        }
    }
};

document.addEventListener('DOMContentLoaded', () => {
    const part = document.querySelector('[data-part="task-charts"]');
    if (!part || !window.Chart) return;

    let canvases = [];
    const sync = () => {
        // Other parts refresh independently. Keep the current charts until their own canvases are replaced.
        if (canvases[0]?.isConnected) return;
        for (const canvas of canvases) window.Chart.getChart(canvas)?.destroy();
        canvases = part.querySelectorAll('canvas[data-chart]');
        const holder = part.querySelector('#task-chart-data');
        if (holder) drawTaskCharts(holder, canvases);
    };
    document.addEventListener('custos:parts', sync);
    sync();
});

// "Back to top" (layout.php): the button shows once the menu and the top lines of the page have scrolled away.
(() => {
    const SHOW_AFTER_PX = 300;
    const button = document.querySelector('[data-to-top]');
    if (!button) {
        return;
    }
    let pending = false;
    const update = () => {
        pending = false;
        button.classList.toggle('shown', window.scrollY > SHOW_AFTER_PX);
    };
    const schedule = () => {
        if (!pending) {
            pending = true;
            window.requestAnimationFrame(update);
        }
    };
    window.addEventListener('scroll', schedule, { passive: true });
    window.addEventListener('resize', schedule, { passive: true });
    update();
    button.addEventListener('click', () => {
        window.scrollTo({ top: 0, behavior: still() ? 'auto' : 'smooth' });
        // The button hides at the top; keyboard focus goes to the first link of the page instead of getting lost.
        const first = document.querySelector('header.top a');
        if (first) {
            first.focus({ preventScroll: true });
        }
    });
})();

// Task editor (tasks/_form.php): the table of contents marks the section on screen and opens a folded one it jumps to;
// a field that the browser finds invalid opens its folded section first, so that it can be shown; a folded section
// whose fields were changed says so in its summary line instead of the summary of the saved values.
(() => {
    const toc = document.querySelector('[data-toc]');
    if (!toc) {
        return;
    }
    const links = [...toc.querySelectorAll('a[href^="#"]')];
    const sections = links.map((link) => document.getElementById(link.getAttribute('href').slice(1))).filter(Boolean);
    const mark = (id) => {
        for (const link of links) {
            link.setAttribute('aria-current', link.getAttribute('href') === '#' + id ? 'true' : 'false');
        }
    };
    // The current section is the last one whose top has passed a line a little below the top bar. After a jump from
    // the table of contents the chosen one stays marked until the reader scrolls by hand: a short section at the end
    // of the page may never reach the line.
    let pending = false;
    let chosen = null;
    const update = () => {
        pending = false;
        if (chosen) {
            mark(chosen);
            return;
        }
        const line = 120;
        let current = sections[0];
        for (const section of sections) {
            if (section.getBoundingClientRect().top <= line) {
                current = section;
            }
        }
        if (current) {
            mark(current.id);
        }
    };
    for (const type of ['wheel', 'touchstart', 'keydown']) {
        window.addEventListener(type, () => {
            chosen = null;
        }, { passive: true });
    }
    const schedule = () => {
        if (!pending) {
            pending = true;
            window.requestAnimationFrame(update);
        }
    };
    window.addEventListener('scroll', schedule, { passive: true });
    window.addEventListener('resize', schedule, { passive: true });
    update();
    toc.addEventListener('click', (event) => {
        const link = event.target.closest('a[href^="#"]');
        const target = link && document.getElementById(link.getAttribute('href').slice(1));
        if (!target) {
            return;
        }
        event.preventDefault();
        chosen = target.id;
        mark(chosen);
        if (target instanceof HTMLDetailsElement && !target.open) {
            target.classList.add('at-once');
            target.open = true;
            window.setTimeout(() => target.classList.remove('at-once'), 50);
        }
        target.scrollIntoView({ behavior: still() ? 'auto' : 'smooth', block: 'start' });
        history.replaceState(null, '', link.getAttribute('href'));
        const focusable = target.querySelector('summary, h2');
        if (focusable) {
            focusable.setAttribute('tabindex', focusable.tagName === 'SUMMARY' ? '0' : '-1');
            focusable.focus({ preventScroll: true });
        }
    });
    const target = location.hash && document.getElementById(location.hash.slice(1));
    if (target instanceof HTMLDetailsElement && target.classList.contains('fold')) {
        target.open = true;
    }
    // "invalid" does not bubble: listen while it goes down.
    document.addEventListener('invalid', (event) => {
        const fold = event.target.closest && event.target.closest('details.fold');
        if (fold) {
            fold.open = true;
        }
    }, true);
    const changed = (event) => {
        const fold = event.target.closest && event.target.closest('details.fold');
        const summary = fold && fold.querySelector('[data-fold-summary]');
        if (summary && summary.textContent !== summary.getAttribute('data-fold-summary')) {
            summary.textContent = summary.getAttribute('data-fold-summary');
        }
    };
    document.addEventListener('input', changed);
    document.addEventListener('change', changed);
})();

for (const button of document.querySelectorAll('[data-idle-off]')) {
    button.hidden = false;
    button.addEventListener('click', () => {
        const field = button.form.elements.logout_after_days;
        field.value = '0';
        field.dispatchEvent(new Event('input', { bubbles: true }));
        field.focus();
    });
}

// The dashboard keeps filters, expanded machines and the chosen history range across live updates.
(() => {
    const fleet = document.querySelector('.fleet');
    if (!fleet) {
        return;
    }
    const expanded = new Set();
    const period = fleet.querySelector('[data-fleet-history]');
    const list = document.getElementById('fleet-list');
    const choices = [...period.querySelectorAll('input[type="radio"]')];
    const storageKey = 'custos:heatmap:' + period.dataset.fleetHistory;
    let mode = 'auto';
    try {
        const saved = localStorage.getItem(storageKey);
        if (choices.some(input => input.value === saved)) mode = saved;
    } catch { /* The controls still work in this tab without browser storage. */ }

    // Measure the space left after the navigation rail and panel padding, not the physical screen.
    const showDays = () => {
        const width = list.clientWidth;
        const automatic = width >= 1200 ? 30 : width >= 620 ? 14 : 7;
        fleet.dataset.days = mode === 'auto' ? automatic : mode;
        fleet.dispatchEvent(new Event('custos:period'));
        const wrap = list.querySelector('.table-wrap');
        if (wrap) wrap.scrollLeft = wrap.scrollWidth;
    };
    for (const input of choices) {
        input.checked = input.value === mode;
        input.addEventListener('change', () => {
            mode = input.value;
            showDays();
            try {
                if (mode === 'auto') localStorage.removeItem(storageKey);
                else localStorage.setItem(storageKey, mode);
            } catch { /* Keep the in-memory selection. */ }
        });
    }
    if (typeof ResizeObserver !== 'undefined') {
        let width = list.clientWidth;
        new ResizeObserver(() => {
            // A live update or an expanded machine can change height alone. Keep the scroll position.
            if (width === list.clientWidth) return;
            width = list.clientWidth;
            showDays();
        }).observe(list);
    } else {
        window.addEventListener('resize', showDays);
    }
    const setOpen = (button, open) => {
        button.setAttribute('aria-expanded', String(open));
        document.getElementById(button.getAttribute('aria-controls')).hidden = !open;
    };
    fleet.addEventListener('click', event => {
        const button = event.target.closest('.fleet-toggle');
        if (button) {
            const id = button.getAttribute('aria-controls');
            expanded.has(id) ? expanded.delete(id) : expanded.add(id);
            setOpen(button, expanded.has(id));
        }
    });
    fleet.addEventListener('custos:restore-fleet', event => {
        expanded.clear();
        for (const button of fleet.querySelectorAll('.fleet-toggle')) {
            const id = button.getAttribute('aria-controls');
            if (event.detail.includes(id)) expanded.add(id);
            setOpen(button, expanded.has(id));
        }
    });
    // Keep the link a single tap. Mouse, keyboard and touch share the same day description.
    const preview = fleet.querySelector('.fleet-preview');
    if (preview) {
        let timer;
        const showCell = event => {
            const cell = event.target.closest('.heatmap .heat');
            if (!cell) return;
            clearTimeout(timer);
            const row = cell.closest('tr');
            const name = row.querySelector('.fleet-name') || row.querySelector('th');
            preview.textContent = name.textContent.trim() + ' · ' + cell.textContent.trim();
            preview.hidden = false;
            if (event.pointerType === 'touch') timer = setTimeout(hide, 3500);
        };
        const hide = () => { preview.hidden = true; };
        fleet.addEventListener('focusin', showCell);
        fleet.addEventListener('focusout', hide);
        fleet.addEventListener('pointerover', showCell);
        fleet.addEventListener('pointerout', e => { if (e.pointerType !== 'touch') hide(); });
        document.addEventListener('keydown', e => { if (e.key === 'Escape') hide(); });
        document.addEventListener('custos:parts', hide);
        window.addEventListener('pagehide', hide);
    }
    // The running card updates more often than the 30-day history.
    const progress = () => {
        const items = new Map([...document.querySelectorAll('.dashboard-now .progress-item')]
            .map(el => [el.dataset.key + '/' + el.dataset.progressTask, el.querySelector('.percent')?.textContent]));
        for (const el of fleet.querySelectorAll('[data-fleet-progress]')) {
            const value = items.get('r' + el.dataset.fleetProgress);
            el.textContent = value ? ' · ' + value : '';
        }
    };
    // Keep reasons readable without JavaScript and in an older tab polling during an upgrade.
    const enhance = () => {
        const chips = fleet.querySelector('[data-fleet-revision]');
        if (!chips || !chips.hidden) return;
        chips.hidden = false;
        const wasHidden = period.hidden;
        period.hidden = !list.querySelector('.heatmap');
        if (wasHidden && !period.hidden) showDays();
        for (const button of fleet.querySelectorAll('.fleet-toggle')) {
            button.hidden = false;
            setOpen(button, expanded.has(button.getAttribute('aria-controls')));
        }
        for (const id of expanded) {
            if (!document.getElementById(id)) expanded.delete(id);
        }
    };
    enhance();
    progress();
    document.addEventListener('custos:parts', enhance);
    document.addEventListener('custos:parts', progress);
})();

// Lists with quick choices and a search ([data-list-filter="id of the list"], the machine list): rows carry
// data-flags and data-search; a group (tbody[data-group]) without a shown row hides with its heading. The list and
// the choices are live parts (they come again from the server every few seconds): the choice made and the search typed
// are applied to them again each time.
(() => {
    // Keep the search in this tab, out of server logs and links copied to other people. Each sign-in has its own
    // list state. Opening a list from the dashboard or main menu still shows the whole fleet.
    const key = 'custos:fleet:' + document.body.dataset.listSession + ':';
    const read = id => {
        try {
            const state = JSON.parse(sessionStorage.getItem(key + id));
            return state && Date.now() - state.at < 1800000 ? state : null;
        } catch { return null; }
    };
    const rememberLinks = () => {
        for (const link of document.querySelectorAll('a[data-list-return]')) {
            const url = new URL(link.href);
            const state = read(url.pathname.endsWith('/agents') ? 'agent-list' : 'task-list');
            url.search = '';
            url.hash = '';
            if (state) {
                if (state.group && /^(none|[0-9]+)$/.test(state.group)) {
                    url.searchParams.set('group', state.group);
                }
                url.hash = 'return';
            }
            link.href = url.href;
        }
    };
    window.addEventListener('pageshow', rememberLinks);
    document.addEventListener('custos:parts', rememberLinks);
    for (const tools of document.querySelectorAll('[data-list-filter]')) {
        const id = tools.getAttribute('data-list-filter');
        const search = tools.querySelector('[data-list-search]');
        const pressed = tools.querySelector('[data-filter][aria-pressed="true"]');
        let filter = pressed ? pressed.getAttribute('data-filter') || '' : '';
        let selected = '';
        let posted = false;
        let fleetGroup = '';
        let repeated = false;
        const save = () => {
            const row = selected && [...document.querySelectorAll('tr[data-key]')].find(el => el.dataset.key === selected && !el.hidden);
            const state = { filter, search: search?.value || '', group: new URLSearchParams(location.search).get('group'),
                selected, top: row ? row.getBoundingClientRect().top : null, posted, at: Date.now() };
            if (id === 'fleet-list') {
                const wrap = tools.querySelector('.table-wrap');
                state.fleetGroup = fleetGroup;
                state.repeated = repeated;
                state.expanded = [...tools.querySelectorAll('.fleet-toggle[aria-expanded=true]')].map(b => b.getAttribute('aria-controls'));
                state.left = wrap?.scrollLeft;
                state.scroll = wrap?.scrollTop;
            }
            try {
                history.replaceState({ list: state, key: key + id }, '');
                sessionStorage.setItem(key + id, JSON.stringify(state));
            } catch { /* Navigation still works with storage disabled. */ }
        };
        document.addEventListener('click', event => {
            const row = event.target.closest('tr[data-key]');
            if (row && document.getElementById(id)?.contains(row)) {
                selected = row.dataset.key;
            }
        }, true);
        document.addEventListener('submit', event => {
            if (!event.defaultPrevented && event.target.elements.back?.value === 'tasks') {
                selected = event.target.closest('tr[data-key]')?.dataset.key || '';
                posted = true;
            }
        });
        window.addEventListener('pagehide', save);
        const apply = () => {
            for (const chip of tools.querySelectorAll('[data-filter]')) {
                chip.setAttribute('aria-pressed', String((chip.getAttribute('data-filter') || '') === filter));
            }
            const list = document.getElementById(id);
            if (!list) {
                return;
            }
            const empty = list.querySelector('[data-list-empty]');
            const table = list.querySelector('table');
            const group = tools.querySelector('[data-fleet-group]');
            if (group) group.value = fleetGroup;
            if (!group || group.selectedIndex === -1) {
                fleetGroup = '';
                if (group) group.value = '';
            }
            tools.querySelector('[data-fleet-repeated]')?.setAttribute('aria-pressed', String(repeated));
            for (const total of list.querySelectorAll('.fleet-total')) {
                total.hidden = filter !== '' || repeated || (total.dataset.total || '') !== fleetGroup;
            }
            const words = (search ? search.value : '').trim().toLowerCase().split(/\s+/).filter(Boolean);
            let shown = 0;
            const counts = new Map([...tools.querySelectorAll('[data-fleet-revision] [data-filter]')].map(chip => [chip, 0]));
            for (const body of list.querySelectorAll('tbody[data-group]')) {
                let inBody = 0;
                const matches = (!fleetGroup || body.dataset.fleetId === fleetGroup)
                    && (!repeated || /1.*1/.test((body.dataset.failures || '').slice(-Number(tools.dataset.days || 30))));
                for (const row of body.querySelectorAll('tr[data-search]')) {
                    const flags = (row.getAttribute('data-flags') || '').split(' ');
                    const text = row.getAttribute('data-search') || '';
                    if (matches) {
                        for (const [chip, n] of counts) {
                            if (!chip.dataset.filter || flags.includes(chip.dataset.filter)) counts.set(chip, n + 1);
                        }
                    }
                    const ok = matches && (filter === '' || flags.includes(filter)) && words.every((word) => text.includes(word));
                    row.hidden = !ok;
                    inBody += ok ? 1 : 0;
                }
                body.hidden = inBody === 0;
                shown += inBody;
            }
            for (const [chip, n] of counts) chip.querySelector('b').textContent = String(n);
            if (empty) {
                empty.hidden = shown > 0;
            }
            if (table) {
                const revealHistory = table.hidden && shown > 0 && table.classList.contains('heatmap');
                table.hidden = shown === 0;
                if (revealHistory) table.parentElement.scrollLeft = table.parentElement.scrollWidth;
            }
        };
        tools.addEventListener('custos:period', apply);
        tools.addEventListener('change', event => {
            if (event.target.matches('[data-fleet-group]')) {
                fleetGroup = event.target.value;
                apply();
                save();
            }
        });
        tools.addEventListener('click', (event) => {
            if (event.target.closest('[data-fleet-repeated]')) {
                repeated = !repeated;
                apply();
                save();
                return;
            }
            const chip = event.target.closest('[data-filter]');
            if (chip && !chip.disabled) {
                filter = chip.getAttribute('data-filter') || '';
                apply();
                save();
            }
        });
        if (search) {
            search.addEventListener('input', () => {
                apply();
                save();
            });
            search.addEventListener('keydown', (event) => {
                if (event.key === 'Escape' && search.value !== '') {
                    search.value = '';
                    apply();
                    save();
                }
            });
        }
        const restore = () => {
            const last = read(id);
            const state = history.state?.key === key + id ? history.state.list
                : (location.hash === '#return' || (id === 'fleet-list' && location.hash === '#fleet-list') || last?.posted) ? last : null;
            if (state) {
                if (search) search.value = state.search;
                filter = state.filter;
                fleetGroup = state.fleetGroup || '';
                repeated = !!state.repeated;
                if (Array.isArray(state.expanded)) tools.dispatchEvent(new CustomEvent('custos:restore-fleet', { detail: state.expanded }));
                selected = state.selected;
                posted = false;
            }
            apply();
            if (Number.isFinite(state?.left)) tools.querySelector('.table-wrap')?.scrollTo(state.left, state.scroll || 0);
            if (last?.posted) {
                try { sessionStorage.removeItem(key + id); } catch { /* Optional. */ }
            }
            if (state && Number.isFinite(state.top)) {
                requestAnimationFrame(() => {
                    const row = [...document.querySelectorAll('tr[data-key]')].find(el => el.dataset.key === selected && !el.hidden);
                    if (row) window.scrollBy(0, row.getBoundingClientRect().top - state.top);
                });
            }
        };
        window.addEventListener('pageshow', restore);
        apply();
        document.addEventListener('custos:parts', apply);
    }
})();

// Ripple (Material 3): pressing a button, a menu item, a chip, a tile or a section of the menu spreads a soft-edged
// circle from the pointer, with the times of Material 3 (its web ripple): it shows within 0.105 s, grows for 0.45 s
// and, once the press has ended (but not sooner than 0.225 s after it began), fades for 0.375 s. Slower times were
// tried in 1.1.3-1.2.0 and made the site feel slow. In the narrow rail and the phone's bottom bar the circle fills the
// pill around the icon. Tabs have none. A press that opens a page (a section, a link, a button that sends its
// form) would cut the circle off half-way: the press is handed to the new page (sessionStorage) and the circle goes on
// there, from where it was, on the same section, button or link if the page has it. Nothing of it with less motion
// asked for.
(() => {
    const hosts = 'button, a.button-link, details.dropdown > summary, .icon-button, .menu-item, .nav-item, .bar-item, .editor-toc a, a.tile, .sr-item';
    const TIMES = { grow: 450, press: 225, fade: 375 };
    const CARRY = 'custos.ripple';
    // Where the circle of an element is drawn: the pill around the icon where the menu has one, else the element.
    const hostOf = (el) => {
        const pill = el.querySelector(':scope > .nav-icon');
        return pill && getComputedStyle(pill).display !== 'contents' ? pill : el;
    };
    // A circle on its host around the point (x, y) of it, as it is `age` ms after the press began.
    const spread = (host, x, y, age, times) => {
        const box = host.getBoundingClientRect();
        if (box.width === 0) {
            return null;
        }
        const longest = Math.max(box.width, box.height);
        // The edge of the circle is soft (app.css), so it is drawn that much wider than the farthest corner needs.
        const size = 2 * (Math.hypot(Math.max(x, box.width - x), Math.max(y, box.height - y)) + Math.max(0.35 * longest, 75));
        const wave = document.createElement('span');
        wave.className = 'ripple';
        const dot = document.createElement('i');
        dot.style.width = dot.style.height = size + 'px';
        dot.style.left = (x - size / 2) + 'px';
        dot.style.top = (y - size / 2) + 'px';
        wave.append(dot);
        host.append(wave);
        if (dot.animate) {
            const grow = dot.animate([{ transform: 'scale(' + (0.2 * longest / size) + ')' }, { transform: 'scale(1)' }],
                { duration: times.grow, easing: 'cubic-bezier(.2, 0, 0, 1)', fill: 'forwards' });
            grow.currentTime = Math.min(Math.max(age, 0), times.grow);
        }
        return wave;
    };
    // The press has ended: the circle stays for the rest of its shortest time, then fades and goes.
    const release = (wave, age, times) => {
        setTimeout(() => {
            wave.classList.remove('pressed');
            setTimeout(() => wave.remove(), times.fade + 50);
        }, Math.max(0, times.press - age));
    };
    // What the element is: a section of the menu by its name and place, else where it leads (a link) or sends to (a
    // button) and its text. The next page finds its own copy of it by these.
    const signature = (el) => {
        if (el.hasAttribute('data-nav')) {
            return 'nav|' + el.getAttribute('data-nav') + '|' + (el.closest('.bottom-nav') ? 'bar' : 'rail');
        }
        const form = el.form || null;
        return [el.tagName, el.getAttribute('href') || '', form ? (form.getAttribute('action') || '') + ' ' + (el.name || '') + '=' + (el.value || '') : '',
            (el.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 80)].join('|');
    };
    const usable = (el) => el && !el.disabled && !el.classList.contains('link') && !el.closest('.month-days');

    // The press that opened this page goes on. This runs before the first frame (layout.php: blocking="render").
    let carried = null;
    try {
        carried = JSON.parse(window.sessionStorage.getItem(CARRY) || 'null');
        window.sessionStorage.removeItem(CARRY);
    } catch (error) {
        carried = null;
    }
    if (carried && !still() && typeof carried.key === 'string' && [carried.x, carried.y, carried.at].every(Number.isFinite)) {
        const age = Date.now() - carried.at;
        const el = age >= 0
            ? [...document.querySelectorAll(hosts)].find((one) => usable(one) && signature(one) === carried.key && one.getClientRects().length > 0) : null;
        const times = TIMES;
        const wave = el && age < times.press + times.grow ? spread(hostOf(el), carried.x, carried.y, age, times) : null;
        if (wave) {
            // It was already showing on the page before: it shows at once here, without fading in again.
            const dot = wave.firstChild;
            dot.style.transition = 'none';
            wave.classList.add('pressed');
            void dot.offsetWidth;
            dot.style.transition = '';
            release(wave, age, times);
        }
    }

    let pressed = null;
    document.addEventListener('pointerdown', (event) => {
        pressed = null;
        if (still() || event.button !== 0) {
            return;
        }
        const el = event.target.closest(hosts);
        if (!usable(el)) {
            return;
        }
        const times = TIMES;
        const host = hostOf(el);
        const box = host.getBoundingClientRect();
        const x = event.clientX - box.left;
        const y = event.clientY - box.top;
        const wave = spread(host, x, y, 0, times);
        if (!wave) {
            return;
        }
        // The style without "pressed" has to be in force first, or the circle would not fade in.
        void wave.offsetWidth;
        wave.classList.add('pressed');
        const born = performance.now();
        pressed = { el, at: Date.now(), x, y, times, clicked: false };
        const end = () => {
            document.removeEventListener('pointerup', end);
            document.removeEventListener('pointercancel', end);
            release(wave, performance.now() - born, times);
        };
        document.addEventListener('pointerup', end);
        document.addEventListener('pointercancel', end);
    });
    // A plain click that follows the press may open a page in this browser tab (Ctrl+click and the like open another
    // one and leave this page as it is). The keyboard ends what the pointer started.
    document.addEventListener('click', (event) => {
        if (pressed && pressed.el.contains(event.target) && event.button === 0
            && !(event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || pressed.el.target)) {
            pressed.clicked = true;
        } else {
            pressed = null;
        }
    });
    document.addEventListener('keydown', () => {
        pressed = null;
    });
    // This page goes while its circle is still on: the circle goes on on the next page.
    window.addEventListener('pagehide', () => {
        const press = pressed;
        pressed = null;
        if (!press || !press.clicked || Date.now() - press.at >= press.times.press + press.times.grow) {
            return;
        }
        try {
            window.sessionStorage.setItem(CARRY, JSON.stringify({ key: signature(press.el), x: press.x, y: press.y, at: press.at }));
        } catch (error) {
            // No storage (a private window of an old browser): the circle ends with the page, as before.
        }
    });
})();

// Fields (Material 3 outlined): the text of a short label moves into a notch of the field's frame. It works on labels
// written as <label>Text <input ...></label> (also select, textarea and a field with its unit; the text may be in
// spans, as when it follows the kind of a destination); a label whose text is longer than its field, or with
// something else before the field, stays above it as before. A field that is hidden
// (a folded section, a part shown for one kind of destination, a closed dialog) is measured again once it shows.
(() => {
    const fieldOf = (label) => {
        if (label.matches('.check, .choice, .day, .search-field') || label.closest('.month-days')) {
            return null;
        }
        let text = '';
        for (const node of label.childNodes) {
            if (node.nodeType === Node.TEXT_NODE) {
                text += node.textContent;
                continue;
            }
            if (node.nodeType !== Node.ELEMENT_NODE) {
                continue;
            }
            if (node.matches('span:not(.unit-input):not(.note), b')) {
                text += node.textContent;
                continue;
            }
            const field = node.matches('select, textarea, .unit-input')
                || (node.matches('input') && !/^(checkbox|radio|hidden|file|range|color|submit|button)$/.test(node.type));
            return field && text.trim() !== '' ? node : null;
        }
        return null;
    };
    const prepare = (label) => {
        label.setAttribute('data-fl', '');
        const field = fieldOf(label);
        if (!field) {
            return;
        }
        const span = document.createElement('span');
        span.className = 'fl';
        for (const node of [...label.childNodes]) {
            if (node === field) {
                break;
            }
            span.append(node);
        }
        label.insertBefore(span, field);
    };
    const measure = (label) => {
        const span = label.querySelector(':scope > .fl');
        const field = span && span.nextElementSibling;
        if (!field) {
            return;
        }
        const width = field.offsetWidth;
        if (width === 0) {
            return; // hidden now: measured again when it shows
        }
        label.classList.add('fl-on');
        span.style.maxWidth = Math.max(0, width - 22) + 'px';
        const fits = span.scrollWidth <= span.clientWidth + 1;
        label.classList.toggle('fl-on', fits);
        if (!fits) {
            span.style.maxWidth = '';
        }
    };
    let queued = false;
    const run = () => {
        queued = false;
        for (const label of document.querySelectorAll('label:not([data-fl])')) {
            prepare(label);
        }
        for (const label of document.querySelectorAll('label[data-fl]')) {
            measure(label);
        }
        // Fields side by side keep their frames on one line: when one label of a row has to stay above its field,
        // the others of the row stand above theirs too.
        for (const row of document.querySelectorAll('.field-grid, .row-fields, form.filters')) {
            const labels = [...row.querySelectorAll('label[data-fl]')].filter((label) => label.querySelector(':scope > .fl'));
            if (labels.some((label) => !label.classList.contains('fl-on') && label.offsetWidth > 0)) {
                labels.forEach((label) => label.classList.remove('fl-on'));
            }
        }
    };
    const later = () => {
        if (!queued) {
            queued = true;
            window.requestAnimationFrame(run);
        }
    };
    run();
    for (const name of ['change', 'click', 'custos:parts']) {
        document.addEventListener(name, later);
    }
    document.addEventListener('toggle', later, true);
    let resizing = 0;
    window.addEventListener('resize', () => {
        clearTimeout(resizing);
        resizing = setTimeout(later, 150);
    });
    if (document.fonts && document.fonts.ready) {
        document.fonts.ready.then(later);
    }
})();

// Search of machines and tasks (top bar): matches show under the field as one types; the arrows choose one, Enter
// opens it (or, with none chosen, the page with all matches), Esc closes the list. "/" anywhere outside a field puts
// the cursor in the search. On a phone the field hides behind a button of the top bar.
(() => {
    const form = document.querySelector('form.search[data-search]');
    if (!form) {
        return;
    }
    const input = form.querySelector('input[name="q"]');
    const box = form.querySelector('.search-results');
    const source = form.getAttribute('data-search');
    let timer = 0;
    let asked = 0;
    let items = [];
    let active = -1;
    let lastQuery = null;

    const show = (on) => {
        box.hidden = !on;
        input.setAttribute('aria-expanded', on ? 'true' : 'false');
    };
    const choose = (i) => {
        active = i;
        items.forEach((item, k) => item.setAttribute('aria-selected', k === i ? 'true' : 'false'));
        if (items[i]) {
            input.setAttribute('aria-activedescendant', items[i].id);
            items[i].scrollIntoView({ block: 'nearest' });
        } else {
            input.removeAttribute('aria-activedescendant');
        }
    };
    const ask = async () => {
        const q = input.value.trim();
        if (q === lastQuery) {
            show(q !== '' && box.innerHTML.trim() !== '');
            return;
        }
        lastQuery = q;
        if (q === '') {
            box.innerHTML = '';
            items = [];
            show(false);
            return;
        }
        const mine = ++asked;
        let html;
        try {
            const response = await fetch(source + (source.includes('?') ? '&' : '?') + 'q=' + encodeURIComponent(q), {
                credentials: 'same-origin',
                cache: 'no-store',
            });
            if (response.status === 401) {
                window.location.reload();
                return;
            }
            if (!response.ok) {
                lastQuery = null;
                return;
            }
            html = await response.text();
        } catch {
            lastQuery = null;
            return;
        }
        if (mine !== asked) {
            return; // a newer question is on its way
        }
        box.innerHTML = html;
        items = [...box.querySelectorAll('.sr-item')];
        choose(-1);
        show(document.activeElement === input && html.trim() !== '');
    };
    const close = () => {
        show(false);
        choose(-1);
    };
    const open = () => {
        document.body.classList.add('searching');
        input.focus();
        input.select();
    };

    input.addEventListener('input', () => {
        clearTimeout(timer);
        timer = setTimeout(ask, 140);
    });
    input.addEventListener('focus', () => {
        if (input.value.trim() !== '') {
            ask();
        }
    });
    input.addEventListener('keydown', (event) => {
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            if (box.hidden || items.length === 0) {
                return;
            }
            event.preventDefault();
            // Down from the last match and up from the first one come back to the field.
            let next = active + (event.key === 'ArrowDown' ? 1 : -1);
            if (next >= items.length) {
                next = -1;
            } else if (next < -1) {
                next = items.length - 1;
            }
            choose(next);
        } else if (event.key === 'Enter' && !box.hidden && items[active]) {
            event.preventDefault();
            window.location.href = items[active].href;
        } else if (event.key === 'Escape') {
            if (!box.hidden) {
                close();
            } else {
                input.blur();
            }
        }
    });
    // A click on a match must not take the focus from the field first (the list would close under the pointer).
    box.addEventListener('mousedown', (event) => event.preventDefault());
    form.addEventListener('submit', (event) => {
        if (input.value.trim() === '') {
            event.preventDefault();
        }
    });
    form.addEventListener('focusout', () => {
        setTimeout(() => {
            if (!form.contains(document.activeElement)) {
                close();
                document.body.classList.remove('searching');
            }
        }, 0);
    });
    document.addEventListener('click', (event) => {
        if (event.target.closest('[data-search-open]')) {
            open();
        }
    });
    document.addEventListener('keydown', (event) => {
        if (event.key !== '/' || event.ctrlKey || event.metaKey || event.altKey || event.defaultPrevented) {
            return;
        }
        const target = event.target;
        if (target instanceof Element && target.closest('input, textarea, select, [contenteditable], dialog[open]')) {
            return;
        }
        event.preventDefault();
        open();
    });
})();
