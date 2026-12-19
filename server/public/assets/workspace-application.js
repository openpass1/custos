// Edited forms survive live refresh. Stop offering an expired selection even while an operator is typing.
// The panel and the agent independently enforce validity and single use.
'use strict';
(() => {
    let active = null;
    let timer;
    function watch() {
        const notice = document.querySelector('[data-app-seconds]');
        if (notice === active) return;
        active = notice;
        clearTimeout(timer);
        if (!notice) return;
        const operation = notice.closest('[data-workspace-action]');
        timer = setTimeout(() => {
            notice.hidden = false;
            for (const form of operation.querySelectorAll('form[action$="/appplan"], form[action$="/appsave"]')) {
                form.querySelector('button[type=submit]').disabled = true;
                const password = form.elements.namedItem('current');
                if (password) {
                    password.value = '';
                    password.disabled = true;
                }
            }
        }, Number(notice.dataset.appSeconds) * 1000);
    }
    document.addEventListener('input', event => {
        const field = event.target;
        if (!active || !field.matches('form[action$="/appplan"] input[name="name"]')) return;
        const value = field.value;
        const valid = value === value.trim() && new TextEncoder().encode(value).length <= 160;
        field.setCustomValidity(valid ? '' : active.dataset.nameError);
    });
    document.addEventListener('custos:parts', watch);
    watch();
})();
