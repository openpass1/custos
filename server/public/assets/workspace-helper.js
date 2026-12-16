// JavaScript is optional. The server independently checks the exact source selection.
(() => {
    const form = document.querySelector('.workspace-scope-setup');
    if (!form) return;
    const engine = form.elements.database_engine;
    const port = form.elements.database_port;
    const names = form.elements.databases;
    const timing = form.querySelector('[data-scope-timing]');
    const update = (changed) => {
        const enabled = engine.value !== '';
        const postgres = engine.value === 'postgresql';
        if (changed) port.value = enabled ? (postgres ? '5432' : '3306') : '';
        port.required = names.required = enabled;
        port.readOnly = enabled && !postgres;
        port.disabled = names.disabled = !enabled && (changed || (!port.value && !names.value));
        timing.hidden = !enabled;
    };
    engine.addEventListener('change', () => update(true));
    update(false);
})();
