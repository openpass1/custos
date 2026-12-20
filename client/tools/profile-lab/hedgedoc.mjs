import { spawn } from 'node:child_process'
import { createHash, randomBytes } from 'node:crypto'
import { mkdirSync, readFileSync, statSync, writeFileSync } from 'node:fs'
import { crc32, deflateSync } from 'node:zlib'
import { once } from 'node:events'
import { setTimeout as sleep } from 'node:timers/promises'

function check(ok, message) {
  if (!ok) throw new Error(message)
}

const phase = process.argv[2]
const config = process.env.CMD_CONFIG_FILE
const uploads = '/work/site/uploads'
const base = 'http://127.0.0.1:3000'
const alias = 'custos-manual'
const sha256 = value => createHash('sha256').update(value).digest('hex')
const marker = sha256(process.env.LAB_TOKEN)
const markdown = url => '# CUSTOS\n\n' + marker + '\n\n![proof](' + url + ')\n'
const localImage = /^http:\/\/127\.0\.0\.1:3000\/uploads\/[a-f0-9-]{36}\.png$/

// Generate a one-pixel PNG whose text chunk identifies this specific run.
function chunk(type, data) {
  const out = Buffer.alloc(12 + data.length)
  out.writeUInt32BE(data.length)
  out.write(type, 4)
  data.copy(out, 8)
  out.writeUInt32BE(crc32(out.subarray(4, -4)), out.length - 4)
  return out
}
const image = Buffer.concat([
  Buffer.from('89504e470d0a1a0a', 'hex'),
  chunk('IHDR', Buffer.from('00000001000000010802000000', 'hex')),
  chunk('tEXt', Buffer.from('Run\0' + marker)),
  chunk('IDAT', deflateSync(Buffer.from([0, 42, 75, 120]))),
  chunk('IEND', Buffer.alloc(0))
])

check(JSON.parse(readFileSync('package.json')).version === '1.12.3', 'Unexpected HedgeDoc version')
if (phase === 'seed') {
  mkdirSync(uploads)
  const production = {
    host: '127.0.0.1', domain: '127.0.0.1', port: 3000, urlAddPort: true,
    allowAnonymous: true, allowFreeURL: true, requireFreeURLAuthentication: false,
    enableUploads: 'all', imageUploadType: 'filesystem', uploadsPath: uploads,
    sessionSecret: randomBytes(64).toString('hex'), loglevel: 'warn',
    db: {
      dialect: 'mariadb', host: '127.0.0.1', port: 14306,
      database: 'custoslab', username: 'custoslab', password: 'Lab-Db-1-local'
    }
  }
  writeFileSync(config, JSON.stringify({ production }), { flag: 'wx', mode: 0o600 })
}
check(statSync(config).isFile() && statSync(uploads).isDirectory(), 'Missing site data')

const request = (path, options = {}) => fetch(base + path, {
  redirect: 'manual', signal: AbortSignal.timeout(15000), ...options
})
const server = spawn(process.execPath, ['app.js'], { stdio: ['ignore', 'inherit', 'inherit'] })
const stopped = once(server, 'exit')
try {
  let ready = false
  for (let i = 0; i < 180 && !ready; ++i) {
    check(server.exitCode === null && server.signalCode === null, 'HedgeDoc exited during startup')
    await sleep(500)
    const health = await request('/_health', { signal: AbortSignal.timeout(2000) }).catch(() => null)
    ready = health?.ok && (await health.json()).ready === true
  }
  check(ready, 'HedgeDoc startup timed out')

  if (phase === 'seed') {
    const body = new FormData()
    body.append('image', new Blob([image], { type: 'image/png' }), 'proof.png')
    const uploaded = await request('/uploadimage', { method: 'POST', body })
    check(uploaded.ok, 'Image upload failed ' + uploaded.status)
    const { link } = await uploaded.json()
    check(localImage.test(link), 'Unexpected upload URL')
    const created = await request('/new/' + alias, {
      method: 'POST', headers: { 'Content-Type': 'text/markdown' }, body: markdown(link)
    })
    check(created.status === 302, 'Note creation failed ' + created.status)
  }

  const response = await request('/' + alias + '/download')
  check(response.ok, 'Note download failed ' + response.status)
  const note = await response.text()
  const link = note.match(/!\[proof\]\(([^)]+)\)/)?.[1]
  check(localImage.test(link) && note === markdown(link), 'Wrong note or attachment URL')
  const path = new URL(link).pathname
  const attachment = await request(path)
  check(attachment.ok && sha256(Buffer.from(await attachment.arrayBuffer())) === sha256(image),
    'Wrong attachment returned by HedgeDoc')
  check(sha256(readFileSync('/work/site' + path)) === sha256(image), 'Wrong local attachment')
  console.log('HedgeDoc ' + phase + ' passed, note and local attachment SHA-256 verified')
} finally {
  server.kill('SIGTERM')
  const timeout = setTimeout(() => server.kill('SIGKILL'), 30000)
  const [code] = await stopped
  clearTimeout(timeout)
  check(code === 0, 'Unclean HedgeDoc shutdown')
}
