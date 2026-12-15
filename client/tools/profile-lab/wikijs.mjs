// Stock Wiki.js setup, GraphQL and multipart upload. The application writes the
// Markdown and attachment in content/ through its Local File System provider.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once } from 'node:events';
import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { createInterface } from 'node:readline';
import { setTimeout as sleep } from 'node:timers/promises';

const seed = process.argv[2] === 'seed';
const digest = value => createHash('sha256').update(value).digest('hex');
const marker = digest(process.env.LAB_TOKEN);
const password = 'Lab-A1!' + digest('admin:' + process.env.LAB_TOKEN);
delete process.env.LAB_TOKEN;
const email = 'admin@example.com';
const origin = 'http://127.0.0.1:3000';
const content = '/work/site/content';
const file = 'evidence.bin';
const payload = Buffer.from('CUSTOS Wiki.js\n' + marker + '\n');
const markdown = '## ' + marker + '\n\n[Attachment](/' + file + ')';
let jwt;

function check(ok, label) {
    if (!ok) throw new Error('Wiki.js check failed: ' + label);
}

function checkDisk() {
    const root = readdirSync('/work/site', { withFileTypes: true });
    check(root.length === 2 && root.some(d => d.name === 'config.yml' && d.isFile()) &&
        root.some(d => d.name === 'content' && d.isDirectory()), 'site layout');
    const files = readdirSync(content, { withFileTypes: true });
    check(files.length === 2 && files.every(d => d.isFile()), 'only regular content files');
    check(readFileSync(content + '/custos-report.md', 'utf8').includes(markdown), 'Markdown on disk');
    check(digest(readFileSync(content + '/' + file)) === digest(payload), 'attachment on disk');
}

// The pinned image normally sets neither override. Keep the YAML file authoritative.
check(!process.env.DATABASE_URL && !process.env.DB_PASS_FILE, 'no connection overrides');
if (seed) {
    writeFileSync(process.env.CONFIG_FILE, `port: 3000
bindIP: 127.0.0.1
offline: true
logLevel: warn
db:
  type: mariadb
  host: 127.0.0.1
  port: 14306
  db: custoslab
  user: custoslab
  pass: 'Lab-Db-1-local'
  ssl: false
`, { flag: 'wx', mode: 0o600 });
} else {
    // Do this before the first request can recreate any files from the database.
    checkDisk();
}

const server = spawn(process.execPath, ['server'], { stdio: ['ignore', 'pipe', 'pipe'] });
const stopped = once(server, 'exit');
// In the pinned release /healthz can respond before authentication and storage
// finish initialization. The offline scheduler starts after both are active.
let initialized = false;
for (const input of [server.stdout, server.stderr]) {
    createInterface({ input }).on('line', line => {
        if (line.includes('Skipping job syncGraphUpdates because offline mode is enabled.')) initialized = true;
    });
}

async function ready(setup) {
    for (let attempt = 0; attempt < 180; attempt++) {
        check(server.exitCode === null && server.signalCode === null, 'server exited during startup');
        const res = await fetch(origin + '/healthz', { signal: AbortSignal.timeout(2000) }).catch(() => null);
        if (res) {
            const body = await res.text();
            if (res.ok && setup && res.headers.get('content-type')?.includes('text/html')) return;
            if (res.ok && !setup && initialized && res.headers.get('content-type')?.includes('application/json')
                && JSON.parse(body).ok === true) return;
        }
        await sleep(500);
    }
    throw new Error('Wiki.js startup timed out: ' + (setup ? 'setup wizard' : 'application'));
}

async function request(path, data) {
    const headers = {};
    if (jwt) headers.Authorization = 'Bearer ' + jwt;
    let body = data;
    if (data && !(data instanceof FormData)) {
        headers['Content-Type'] = 'application/json';
        body = JSON.stringify(data);
    }
    const res = await fetch(origin + path, { method: data ? 'POST' : 'GET', headers, body,
        redirect: 'error', signal: AbortSignal.timeout(60000) });
    check(res.ok, path + ' HTTP ' + res.status);
    return res;
}

async function graph(query, variables = {}) {
    const result = await (await request('/graphql', { query, variables })).json();
    check(!result.errors && result.data, query.split(' ', 2)[1] + ' GraphQL');
    return result.data;
}

async function createContent() {
    const target = {
        key: 'disk', isEnabled: true, mode: 'push', syncInterval: 'P0D',
        config: [
            { key: 'path', value: JSON.stringify({ v: content }) },
            { key: 'createDailyBackups', value: JSON.stringify({ v: false }) },
        ],
    };
    const storage = await graph(`mutation Configure($targets: [StorageTargetInput]!) {
        storage { updateTargets(targets: $targets) { responseResult { succeeded } } }
    }`, { targets: [target] });
    check(storage.storage.updateTargets.responseResult.succeeded, 'enable local storage');

    const form = new FormData();
    form.append('mediaUpload', JSON.stringify({ folderId: 0 }));
    form.append('mediaUpload', new Blob([payload], { type: 'application/octet-stream' }), file);
    check((await (await request('/u', form)).text()) === 'ok', 'upload');
    const page = await graph(`mutation Create($body: String!) {
        pages { create(content: $body, path: "custos-report", title: "CUSTOS report",
            locale: "en", editor: "markdown", description: "Recovery fixture",
            isPublished: true, isPrivate: false, tags: []) { responseResult { succeeded } } }
    }`, { body: markdown });
    check(page.pages.create.responseResult.succeeded, 'create page');
}

try {
    if (seed) {
        await ready(true);
        const setup = await request('/finalize', {
            adminEmail: email, adminPassword: password, siteUrl: origin, telemetry: false,
        });
        check((await setup.json()).ok, 'setup');
    }
    await ready(false);
    const auth = await graph(`mutation Login($username: String!, $password: String!) {
        authentication { login(username: $username, password: $password, strategy: "local") {
            responseResult { succeeded } jwt
        } }
    }`, { username: email, password });
    const login = auth.authentication.login;
    check(login.responseResult.succeeded && login.jwt, 'administrator login');
    jwt = login.jwt;
    if (seed) await createContent();

    const result = await graph(`query Read {
        pages { singleByPath(path: "custos-report", locale: "en") { title content } }
        assets { list(folderId: 0, kind: ALL) { filename fileSize } }
        storage { status { key status } }
    }`);
    const page = result.pages.singleByPath;
    check(page.title === 'CUSTOS report' && page.content === markdown, 'page content and attachment link');
    check(result.assets.list.some(item => item.filename === file && item.fileSize === payload.length), 'asset record');
    check(result.storage.status.some(item => item.key === 'disk' && item.status === 'operational'), 'storage status');
    checkDisk();
    check(digest(Buffer.from(await (await request('/' + file)).arrayBuffer())) === digest(payload), 'HTTP attachment');
    console.log('Wiki.js ' + process.argv[2] + ' OK · login, page, local storage, attachment and SHA-256');
} finally {
    if (server.exitCode === null && server.signalCode === null) {
        server.kill('SIGTERM');
        const timer = setTimeout(() => server.kill('SIGKILL'), 15000);
        const [code] = await stopped;
        clearTimeout(timer);
        check(code === 0, 'clean shutdown');
    }
}
