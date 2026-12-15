import { spawn } from 'node:child_process'
import { createHash } from 'node:crypto'
import { once } from 'node:events'
import { readFileSync, readdirSync } from 'node:fs'
import { createServer } from 'node:http'
import { setTimeout as sleep } from 'node:timers/promises'
import { io } from 'socket.io-client'

function check(ok, message) {
  if (!ok) throw new Error(message)
}

const phase = process.argv[2]
const seed = phase === 'seed'
const base = 'http://127.0.0.1:3001'
const sha256 = value => createHash('sha256').update(value).digest('hex')
const token = sha256(process.env.LAB_TOKEN)
const username = 'custoslab'
const password = 'Lab!' + token.slice(0, 24) + '8'
const name = 'HTTP ' + token.slice(0, 16)
const slug = 'custos'
const title = 'Status ' + token.slice(16, 32)
const path = '/check/' + token.slice(32)
const target = 'http://127.0.0.1:3002' + path
const reason = 'CUSTOS ' + token.slice(0, 32)
const logo = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=', 'base64')

check(JSON.parse(readFileSync('package.json')).version === '2.5.7', 'Unexpected Uptime Kuma version')
process.umask(0o077)
// Route the startup update check to a closed local port. Only the source gets
// DB parameters. Kuma itself writes db-config.json, including the string port.
const env = { ...process.env, HTTPS_PROXY: 'http://127.0.0.1:1', NO_PROXY: '127.0.0.1,localhost' }
delete env.LAB_TOKEN
delete env.UPTIME_KUMA_IS_CONTAINER // do not start an auxiliary nscd
check(!Object.keys(env).some(key => key.startsWith('UPTIME_KUMA_DB_')), 'Unexpected database override')
if (seed) {
  Object.assign(env, {
    UPTIME_KUMA_DB_TYPE: 'mariadb', UPTIME_KUMA_DB_HOSTNAME: '127.0.0.1',
    UPTIME_KUMA_DB_PORT: '14306', UPTIME_KUMA_DB_NAME: 'custoslab',
    UPTIME_KUMA_DB_USERNAME: 'custoslab', UPTIME_KUMA_DB_PASSWORD: 'Lab-Db-1-local'
  })
}

const socket = io(base, {
  autoConnect: false, reconnection: false, transports: ['websocket'], extraHeaders: { Origin: base }
})
async function call(event, ...args) {
  const result = await socket.timeout(15000).emitWithAck(event, ...args)
  check(result?.ok, 'Kuma operation failed ' + event)
  return result
}
async function get(route) {
  const response = await fetch(base + route, { redirect: 'error', signal: AbortSignal.timeout(10000) })
  check(response.ok, 'Kuma HTTP request failed ' + response.status)
  return response
}

// Only the source has a probe target. The original heartbeat is read from the
// server, not from its live socket stream, which fires before the SQL commit.
async function history(id) {
  for (let i = 0; i < (seed ? 80 : 1); ++i) {
    const { data } = await call('getMonitorBeats', id, 24)
    if (data.length) {
      const [beat] = data
      check(data.length === 1 && beat.status === 1 && beat.time && beat.msg === '200 - ' + reason,
        'Expected exactly one successful check against this run’s local target')
      return beat
    }
    await sleep(250)
  }
  throw new Error('No recorded heartbeat')
}
const proof = beat => sha256(JSON.stringify([beat.time, beat.status, beat.ping, beat.msg]))
async function createFixture() {
  const probe = createServer((req, res) => {
    if (req.method === 'GET' && req.url === path) res.writeHead(200, reason)
    else res.writeHead(404)
    res.end()
  })
  probe.listen(3002, '127.0.0.1')
  await once(probe, 'listening')
  try {
    const { monitorID } = await call('add', {
      name, type: 'http', url: target, method: 'GET', interval: 300, retryInterval: 300,
      timeout: 5, maxretries: 0, maxredirects: 0, accepted_statuscodes: ['200'],
      notificationIDList: {}, conditions: [], kafkaProducerBrokers: [],
      kafkaProducerSaslOptions: {}, rabbitmqNodes: []
    })
    const beat = await history(monitorID)
    await call('pauseMonitor', monitorID)
    await call('addStatusPage', title, slug)
    const { config } = await call('getStatusPage', slug)
    config.analyticsType = null
    config.domainNameList = []
    config.description = proof(beat)
    await call('saveStatusPage', slug, config, 'data:image/png;base64,' + logo.toString('base64'),
      [{ name: 'Local', monitorList: [{ id: monitorID }] }])
  } finally {
    probe.close()
  }
}

async function verifyFixture() {
  const { config, publicGroupList } = await (await get('/api/status-page/' + slug)).json()
  const listed = publicGroupList[0]?.monitorList[0]
  check(config.title === title && publicGroupList.length === 1 && publicGroupList[0].monitorList.length === 1 &&
    listed?.name === name, 'Status page lost its monitor')
  const { monitor } = await call('getMonitor', listed.id)
  check(monitor.name === name && monitor.type === 'http' && monitor.url === target && monitor.active === false,
    'Wrong monitor or pause state')
  const beat = await history(listed.id)
  check(proof(beat) === config.description, 'Heartbeat differs from the original')
  const { heartbeatList } = await (await get('/api/status-page/heartbeat/' + slug)).json()
  const rows = heartbeatList[listed.id]
  check(rows?.length === 1 && rows[0].status === 1 && rows[0].time === beat.time,
    'Public history differs from the authenticated history')
  check(/^\/upload\/logo\d+\.png\?t=\d+$/.test(config.icon), 'Expected local logo')
  const served = Buffer.from(await (await get(config.icon)).arrayBuffer())
  const stored = readFileSync('/work/site' + new URL(config.icon, base).pathname)
  check(sha256(logo) === sha256(served) && sha256(logo) === sha256(stored), 'Logo SHA-256 mismatch')
  for (const dir of ['docker-tls', 'screenshots']) {
    check(readdirSync('/work/site/' + dir).length === 0, 'Unexpected files outside profile scope')
  }
}

const server = spawn(process.execPath, ['server/server.js'], { env, stdio: ['ignore', 'inherit', 'inherit'] })
const stopped = once(server, 'exit')
try {
  let ready = false
  for (let i = 0; i < 180 && !ready; ++i) {
    check(server.exitCode === null && server.signalCode === null, 'Kuma exited during startup')
    await sleep(500)
    const response = await get('/setup-database-info').catch(() => null)
    ready = response && (await response.json()).needSetup === false
  }
  check(ready, 'Kuma database setup did not finish')
  const login = once(socket, 'loginRequired', { signal: AbortSignal.timeout(15000) })
  socket.connect()
  await login
  if (seed) await call('setup', username, password)
  let info
  socket.once('info', value => { info = value })
  await call('login', { username, password })
  check(info?.version === '2.5.7' && info.dbType === 'mariadb', 'Unexpected Kuma version or database backend')
  if (seed) await createFixture()
  await verifyFixture()
  console.log('Uptime Kuma ' + phase + ' passed, authenticated monitor, original heartbeat, public history and logo SHA-256')
} finally {
  socket.disconnect()
  server.kill('SIGTERM')
  const timeout = setTimeout(() => server.kill('SIGKILL'), 40000)
  const [code] = await stopped
  clearTimeout(timeout)
  check(code === 0, 'Unclean Uptime Kuma shutdown')
}
