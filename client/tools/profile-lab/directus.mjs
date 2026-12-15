// Runs on Node 22 in the official Directus image. Use only its native CLI and HTTP API.
import { spawn, execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';

const seed = process.argv[2] === 'seed';
const digest = value => createHash('sha256').update(value).digest('hex');
const marker = digest(process.env.LAB_TOKEN);
const password = 'Lab-A1!' + digest('admin:' + process.env.LAB_TOKEN);
const email = 'admin@example.com';
const content = Buffer.from('CUSTOS Directus test\n' + marker + '\n');
const origin = 'http://127.0.0.1:8055';
const config = process.env.CONFIG_PATH;
const uploads = '/work/site/uploads';
const collection = 'custos_reports';
const filename = 'evidence.txt';
const items = '/items/' + collection;
let access;

function check(ok, label) {
    if (!ok) throw new Error('Directus check failed: ' + label);
}

// Drop the Docker image's SQLite defaults. Directus itself reads its JSON file,
// including all connection fields. Never bootstrap or generate files on restore.
delete process.env.DB_CLIENT;
delete process.env.DB_FILENAME;
delete process.env.LAB_TOKEN;
if (seed) {
    mkdirSync(uploads);
    writeFileSync(config, JSON.stringify({
        SECRET: randomBytes(32).toString('hex'),
        HOST: '127.0.0.1', PORT: 8055, PUBLIC_URL: origin,
        DB_CLIENT: 'mysql', DB_HOST: '127.0.0.1', DB_PORT: 14306,
        DB_DATABASE: 'custoslab', DB_USER: 'custoslab', DB_PASSWORD: 'Lab-Db-1-local',
        STORAGE_LOCATIONS: 'local', STORAGE_LOCAL_DRIVER: 'local', STORAGE_LOCAL_ROOT: uploads,
        TELEMETRY: false, LOG_LEVEL: 'error',
    }, null, 2) + '\n', { flag: 'wx', mode: 0o600 });
    execFileSync(process.execPath, ['cli.js', 'bootstrap'], {
        stdio: 'inherit', timeout: 180000, killSignal: 'SIGKILL',
        env: { ...process.env, ADMIN_EMAIL: email, ADMIN_PASSWORD: password },
    });
}

const server = spawn(process.execPath, ['cli.js', 'start'], { stdio: 'inherit' });
const stopped = once(server, 'exit');
async function ready() {
    for (let attempt = 0; attempt < 120; attempt++) {
        check(server.exitCode === null && server.signalCode === null, 'server stopped during startup');
        const res = await fetch(origin + '/server/ping', { signal: AbortSignal.timeout(2000) }).catch(() => null);
        if (res?.ok && (await res.text()).trim() === 'pong') return;
        await sleep(500);
    }
    throw new Error('Directus startup timed out');
}

async function request(path, data, anonymous = false) {
    const headers = {};
    if (access && !anonymous) headers.Authorization = 'Bearer ' + access;
    let body = data;
    if (data && !(data instanceof FormData)) {
        headers['Content-Type'] = 'application/json';
        body = JSON.stringify(data);
    }
    const method = data ? 'POST' : 'GET';
    const res = await fetch(origin + path, { method, headers, body, redirect: 'error', signal: AbortSignal.timeout(30000) });
    const label = method + ' ' + path + ' HTTP ' + res.status;
    if (anonymous) {
        check([401, 403].includes(res.status), 'anonymous ' + label);
        return;
    }
    check(res.ok, label);
    if (path.startsWith('/assets/')) return Buffer.from(await res.arrayBuffer());
    return (await res.json()).data;
}

try {
    await ready();
    access = (await request('/auth/login', { email, password })).access_token;
    check(access, 'administrator login');
    if (seed) {
        await request('/collections', {
            collection, schema: {}, meta: {},
            fields: [
                { field: 'title', type: 'string', schema: {}, meta: { interface: 'input' } },
                { field: 'attachment', type: 'uuid', schema: {}, meta: { special: ['file'], interface: 'file' } },
            ],
        });
        await request('/relations', {
            collection, field: 'attachment', related_collection: 'directus_files', schema: { on_delete: 'SET NULL' },
        });
        const upload = new FormData();
        upload.append('file', new Blob([content], { type: 'text/plain' }), filename);
        const file = await request('/files', upload);
        check(file?.id, 'multipart upload');
        await request(items, { title: marker, attachment: file.id });
    }

    const rows = await request(items + '?fields=title,attachment.id,attachment.filename_download,attachment.filename_disk');
    check(rows.length === 1 && rows[0].title === marker, 'run-specific report');
    const file = rows[0].attachment;
    check(file?.filename_download === filename && /^[0-9a-f-]{36}$/.test(file.id), 'file relation');
    check(/^[0-9a-f-]{36}\.txt$/.test(file.filename_disk), 'local storage key');
    const asset = '/assets/' + file.id;
    check(digest(await request(asset)) === digest(content), 'asset SHA-256');
    check(digest(readFileSync(uploads + '/' + file.filename_disk)) === digest(content), 'stored SHA-256');
    await request(items, undefined, true);
    await request(asset, undefined, true);
    console.log('Directus ' + process.argv[2] + ' OK · login, report, linked file, SHA-256, anonymous access denied');
} finally {
    if (server.exitCode === null && server.signalCode === null) {
        server.kill('SIGTERM');
        const timer = setTimeout(() => server.kill('SIGKILL'), 15000);
        const [code, signal] = await stopped;
        clearTimeout(timer);
        check(code === 0 || signal === 'SIGTERM', 'clean shutdown');
    }
}
