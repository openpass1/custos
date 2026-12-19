'use strict';

// The short-lived key is unique to this provider login. The code has no form name.
// A missing Web Crypto implementation or blocked script leaves the form disabled.
(() => {
    const selector = 'form.workspace-cloud-finish';
    let active;
    let timer;
    const enable = () => {
        // Live updates leave a form alone while it is being edited. Clear it on expiry anyway.
        const notice = document.querySelector('[data-cloud-seconds]');
        if (notice === active) return;
        active = notice;
        clearTimeout(timer);
        if (!notice) return;
        timer = setTimeout(() => {
            notice.hidden = false;
            const operation = notice.closest('[data-workspace-action]');
            operation.querySelector('[data-cloud-link]')?.remove();
            for (const form of operation.querySelectorAll('form:not([action$="/cloudlist"])')) {
                for (const input of form.querySelectorAll('input[type=password]')) input.value = '';
                form.querySelector('button').disabled = true;
                form.hidden = true;
                form.dataset.expired = '1';
            }
        }, Number(notice.dataset.cloudSeconds) * 1000);
        if (!window.isSecureContext || !window.crypto?.subtle) return;
        for (const form of document.querySelectorAll(selector)) {
            if (form.dataset.sending) continue;
            form.querySelector('[data-cloud-key]').disabled = false;
            form.querySelector('button').disabled = false;
            form.querySelector('[data-cloud-error]').hidden = true;
        }
    };
    document.addEventListener('submit', async event => {
        const form = event.target;
        if (!form.matches(selector)) return;
        event.preventDefault();
        if (form.dataset.sending || form.dataset.expired) return;
        form.dataset.sending = '1';
        const code = form.querySelector('[data-cloud-key]');
        const button = form.querySelector('button');
        const plain = new TextEncoder().encode(code.value.trim());
        code.value = '';
        code.disabled = button.disabled = true;
        try {
            const der = Uint8Array.from(atob(code.dataset.cloudKey), c => c.charCodeAt(0));
            const key = await crypto.subtle.importKey('spki', der, { name: 'RSA-OAEP', hash: 'SHA-256' }, false, ['encrypt']);
            const sealed = await crypto.subtle.encrypt({ name: 'RSA-OAEP' }, key, plain);
            if (!form.isConnected || form.dataset.expired || sealed.byteLength !== 384) return;
            const envelope = document.createElement('input');
            envelope.type = 'hidden';
            envelope.name = 'envelope';
            envelope.value = btoa(String.fromCharCode(...new Uint8Array(sealed)));
            form.appendChild(envelope);
            HTMLFormElement.prototype.submit.call(form);
        } catch {
            form.querySelector('[data-cloud-error]').hidden = false;
            form.querySelector('[name="current"]').value = '';
        } finally {
            plain.fill(0);
        }
    });
    document.addEventListener('custos:parts', enable);
    enable();
})();
