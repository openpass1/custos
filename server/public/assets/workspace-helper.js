// JavaScript is optional. The server independently checks the exact source selection.
(() => {
    const form = document.querySelector('.workspace-scope-setup');
    if (!form) return;
    const engine = form.elements.database_engine;
    const port = form.elements.database_port;
    const names = form.elements.databases;
    const example = names.placeholder;
    const timing = form.querySelector('[data-scope-timing]');
    const switches = form.querySelectorAll('[data-server-db], [data-sqlite]');
    // Keep typed file paths separate from SQL names when comparing engines in the same form.
    const drafts = new Map();
    let previous = engine.value;
    const update = (changed) => {
        const enabled = engine.value !== '';
        const postgres = engine.value === 'postgresql';
        const sqlite = engine.value === 'sqlite';
        const server = enabled && !sqlite;
        if (changed) {
            drafts.set(previous, { port: port.value, names: names.value });
            previous = engine.value;
            const draft = drafts.get(previous);
            port.value = server ? (draft?.port || (postgres ? '5432' : '3306')) : '';
            names.value = draft?.names || '';
        }
        for (const element of switches) element.hidden = element.hasAttribute('data-server-db') ? sqlite : !sqlite;
        port.required = server;
        port.readOnly = server && !postgres;
        port.disabled = !server;
        names.required = enabled;
        names.disabled = !enabled;
        names.placeholder = sqlite ? names.dataset.sqliteExample : (server ? example : '');
        names.classList.toggle('mono', sqlite);
        timing.hidden = !server;
    };
    engine.addEventListener('change', () => update(true));
    update(false);
})();
