// The database form stays on screen while the agent lists folders or performs a trial dump.
// Only an explicit click on a folder can fill a destination. Database labels are never read as paths.
'use strict';
(() => {
    const ids = form => [...form.querySelectorAll('input[name="ids[]"]:checked')].map(input => input.value);
    const feedback = form => form.querySelector('[data-db-feedback]');
    const show = (form, message, error = false) => {
        const node = feedback(form);
        node.classList.toggle('bad-text', error);
        node.textContent = message;
        if (error) node.scrollIntoView({block: 'nearest'});
    };
    const selected = form => {
        const count = ids(form).length;
        if (count > 0 && count <= 64) return true;
        show(form, feedback(form).dataset.invalid, true);
        return false;
    };
    document.addEventListener('submit', event => {
        const form = event.target;
        if (!form.matches('.workspace-db-form')) return;
        const name = form.elements.namedItem('name');
        if (form.hasAttribute('data-db-busy') || !selected(form)) {
            event.preventDefault();
        } else if (name && (name.value !== name.value.trim() || new TextEncoder().encode(name.value).length > 128)) {
            event.preventDefault();
            name.focus();
            show(form, feedback(form).dataset.invalid, true);
        }
    }, true);

    document.addEventListener('input', event => {
        const field = event.target;
        const form = field.closest('.workspace-db-form');
        if (!form) return;
        if (field.hasAttribute('data-db-filter')) {
            const filter = field.value.trim().toLocaleLowerCase();
            for (const label of form.querySelectorAll('.workspace-db-list label')) {
                label.hidden = !label.textContent.toLocaleLowerCase().includes(filter);
            }
        }
        if (!form.hasAttribute('data-db-busy') && field.name === 'ids[]') show(form, '');
    });

    const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
    // Keep the command UUID from the redirect. Retrying GET is safe, resubmitting the POST is not.
    async function request(form, action, path = '') {
        const body = new FormData();
        body.set('_csrf', form.elements.namedItem('_csrf').value);
        body.set('revision', form.elements.namedItem('revision').value);
        body.set('request_id', crypto.randomUUID());
        if (action === 'list') {
            body.set('path', path);
        } else {
            body.set('parent', form.elements.namedItem('parent').value);
            for (const id of ids(form)) body.append('ids[]', id);
        }
        const target = new URL(action, form.action);
        const options = {credentials: 'same-origin', cache: 'no-store', mode: 'same-origin'};
        let response = await fetch(target, {...options, method: 'POST', body});
        const receipt = new URL(response.url);
        const command = receipt.searchParams.get('operation');
        if (!command || !response.redirected || receipt.pathname !== target.pathname.slice(0, -action.length - 1)) {
            throw new Error();
        }
        for (let i = 0; i < 80; i++) {
            if (!response.ok || !form.isConnected) throw new Error();
            const document = new DOMParser().parseFromString(await response.text(), 'text/html');
            const result = document.querySelector('[data-part="operation"] [data-workspace-action]');
            if (!result || result.dataset.key !== command || result.dataset.workspaceAction !== action) throw new Error();
            if (!['queued', 'delivered'].includes(result.dataset.sig)) return result;
            await sleep(i < 4 ? 1500 : 4000);
            response = await fetch(receipt, options);
        }
        throw new Error();
    }

    function button(container, text, callback) {
        const control = document.createElement('button');
        control.type = 'button';
        control.className = 'secondary small';
        control.textContent = text;
        control.addEventListener('click', callback);
        container.append(control);
    }

    function folders(form, result, input, path) {
        const info = feedback(form).dataset;
        const list = document.createElement('div');
        list.className = 'workspace-db-folders';
        input.closest('.workspace-db-path').after(list);
        if (path) button(list, info.roots, () => call(form, input));
        // Forms include CSRF and command fields. Read only the value of the list operation in each row.
        const items = result.querySelectorAll('.workspace-folder form:first-child input[name="path"]');
        if (!items.length) list.append(document.createTextNode(info.empty));
        for (const item of items) {
            const row = document.createElement('div');
            list.append(row);
            button(row, item.value, () => call(form, input, item.value));
            button(row, info.select, () => {
                input.value = item.value;
                input.dispatchEvent(new Event('input', {bubbles: true}));
                input.focus();
                list.remove();
            });
        }
        if (result.querySelector('[data-truncated]')) list.append(document.createTextNode(info.partial));
        list.scrollIntoView({block: 'nearest'});
    }

    async function call(form, input, path) {
        if (form.hasAttribute('data-db-busy') || (!input && !selected(form))) return;
        form.closest('[data-part]').setAttribute('data-touched', '');
        form.setAttribute('data-db-busy', '');
        form.querySelector('.workspace-db-folders')?.remove();
        const controls = form.querySelectorAll('button, input[type="checkbox"]');
        controls.forEach(control => control.disabled = true);
        show(form, feedback(form).dataset.wait);
        try {
            const result = await request(form, input ? 'list' : 'dbtrial', path);
            if (result.dataset.sig !== 'done') {
                show(form, result.querySelector('[data-workspace-error]')?.textContent || feedback(form).dataset.lost, true);
            } else if (input) {
                show(form, '');
                folders(form, result, input, path);
            } else {
                show(form, result.querySelector('[data-trial-result]').textContent);
            }
        } catch {
            show(form, feedback(form).dataset.lost, true);
        } finally {
            form.removeAttribute('data-db-busy');
            controls.forEach(control => control.disabled = false);
            document.dispatchEvent(new CustomEvent('custos:refresh'));
        }
    }

    document.addEventListener('click', event => {
        const target = event.target.closest('[data-db-call]');
        if (!target) return;
        call(target.form, target.closest('.workspace-db-path')?.querySelector('input'));
    });
})();
