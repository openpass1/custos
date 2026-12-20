// Run from the site root. Only Ghost reads and writes its schema and posts.
import {spawn} from 'node:child_process';
import {createHash} from 'node:crypto';
import {once} from 'node:events';
import {copyFileSync, cpSync, readFileSync, readdirSync, writeFileSync} from 'node:fs';
import {setTimeout as sleep} from 'node:timers/promises';

const seed = process.argv[2] === 'seed';
const digest = value => createHash('sha256').update(value).digest('hex');
const marker = digest(process.env.LAB_TOKEN);
const password = 'Lab-A1!' + digest('owner:' + process.env.LAB_TOKEN);
delete process.env.LAB_TOKEN;
const email = 'owner@example.com';
const text = Buffer.from('Ghost attachment\n' + marker + '\n');
const origin = 'http://127.0.0.1:2368';
const admin = '/ghost/api/admin/';
const release = '/var/lib/ghost/current';
const slug = 'custos-recovery';
let cookie;

function check(ok, label) {
    if (!ok) throw new Error('Ghost check failed: ' + label);
}

check(JSON.parse(readFileSync(release + '/package.json')).version === '5.130.6', 'unexpected release');
if (seed) {
    // Materialize the image's stock themes as regular files, never as links.
    check(!readdirSync('.').length, 'source directory is not empty');
    cpSync('/var/lib/ghost/content.orig', 'content', {recursive: true, dereference: true});
    writeFileSync('config.production.json', JSON.stringify({
        url: origin,
        server: {host: '127.0.0.1', port: 2368},
        database: {
            client: 'mysql',
            connection: {
                host: '127.0.0.1', port: 14306, user: 'custoslab',
                database: 'custoslab', password: 'Lab-Db-1-local'
            }
        },
        paths: {contentPath: '/work/site/content'},
        logging: {level: 'error', transports: ['stdout']},
        // Offline disposable fixture with no mail delivery.
        security: {staffDeviceVerification: false},
        sendWelcomeEmail: false,
        privacy: {useUpdateCheck: false, useGravatar: false}
    }, null, 2) + '\n', {flag: 'wx', mode: 0o600});
}

function checkLayout() {
    check(readdirSync('.').sort().join(',') === 'config.production.json,content', 'unexpected site layout');
    check(readdirSync('.', {recursive: true, withFileTypes: true}).every(e => e.isDirectory() || e.isFile()),
        'only regular files and directories are portable');
}
checkLayout();

async function ready() {
    for (let attempt = 0; attempt < 150; attempt++) {
        check(server.exitCode === null && server.signalCode === null, 'server exited during startup');
        const res = await fetch(origin + admin + 'authentication/setup/', {
            redirect: 'error', signal: AbortSignal.timeout(2000)
        }).catch(() => null);
        if (res?.ok) {
            check((await res.json()).setup[0].status === !seed, 'expected a fresh setup only on the source');
            return;
        }
        await sleep(500);
    }
    throw new Error('Ghost startup timed out');
}

async function request(path, data) {
    const headers = {Origin: origin, 'Accept-Version': 'v5.0'};
    if (cookie && path.startsWith(admin)) headers.Cookie = cookie;
    const method = data ? 'POST' : 'GET';
    let body = data;
    if (data && !(data instanceof FormData)) {
        headers['Content-Type'] = 'application/json';
        body = JSON.stringify(data);
    }
    const res = await fetch(origin + path, {headers, method, body, redirect: 'error', signal: AbortSignal.timeout(30000)});
    check(res.ok, method + ' ' + path + ' HTTP ' + res.status);
    return res;
}

async function api(path, data) {
    return (await request(admin + path, data)).json();
}

// Ghost resolves its package from current/ beneath the working directory.
// Replace the disposable image's default config with the exact source/restored
// bytes. The data directory stays on the mounted volume.
copyFileSync('config.production.json', '/var/lib/ghost/config.production.json');
const server = spawn(process.execPath, [release + '/index.js'], {stdio: 'inherit', cwd: '/var/lib/ghost'});
const stopped = once(server, 'exit');
try {
    await ready();
    if (seed) {
        await api('authentication/setup/', {
            setup: [{name: 'Lab Editor', blogTitle: 'CUSTOS recovery', email, password}]
        });
    }
    const session = await request(admin + 'session/', {username: email, password});
    await session.text(); // Wait for the session write before the next request.
    cookie = session.headers.getSetCookie().find(value => value.startsWith('ghost-admin-api-session='))?.split(';')[0];
    check(cookie, 'owner session');

    if (seed) {
        const upload = new FormData();
        upload.append('file', new Blob([text], {type: 'text/plain'}), 'evidence.txt');
        const [file] = (await api('files/upload/', upload)).files;
        check(file.url.startsWith(origin + '/content/files/'), 'local file upload');
        await api('posts/?source=html', {
            posts: [{
                title: 'Recovery ' + marker, slug, status: 'published',
                html: '<p>post-' + marker + '</p><p><a href="' + file.url + '">Evidence</a></p>'
            }]
        });
    }

    // Rediscover the post and link from Ghost on both servers. No receipt is
    // stored outside the database and content directory.
    const [post] = (await api('posts/slug/' + slug + '/?formats=html')).posts;
    check(post?.status === 'published' && post.title === 'Recovery ' + marker, 'published post');
    const link = post.html.match(/href="([^"]*\/content\/files\/[0-9/]*evidence\.txt)"/)?.[1];
    check(link && post.html.includes('post-' + marker), 'post body and file relation');
    const url = new URL(link, origin);
    check(url.origin === origin && /^\/content\/files\/[0-9/]*evidence\.txt$/.test(url.pathname), 'local file URL');
    const page = await (await request('/' + slug + '/')).text();
    check(page.includes('post-' + marker) && page.includes(url.pathname), 'public page');
    const bytes = Buffer.from(await (await request(url.pathname)).arrayBuffer());
    check(digest(bytes) === digest(text) && digest(readFileSync('.' + url.pathname)) === digest(text), 'attachment SHA-256');
} finally {
    if (server.exitCode === null && server.signalCode === null) {
        server.kill('SIGTERM');
        const timer = setTimeout(() => server.kill('SIGKILL'), 15000);
        const [code, signal] = await stopped;
        clearTimeout(timer);
        check(code === 0 || signal === 'SIGTERM', 'clean shutdown');
    }
}
checkLayout();
console.log('Ghost ' + process.argv[2] + ' OK · owner session, published post, public page and linked file SHA-256');
