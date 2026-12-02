// Manual browser check helper: receives the files the frontend "downloads" and saves them only into a new
// folder inside tests/output, instead of the browser's Downloads folder. Listens on 127.0.0.1:5199 only.
// Usage (started by browser.sh): node capture-server.mjs <new folder inside tests/output>
// In the browser page, the download link click is redirected here; see tests/README.md for the snippet.
import http from 'node:http'
import fs from 'node:fs'
import path from 'node:path'
import { OUTPUT, SafetyError, resolveInside } from './lib/safety.mjs'

let dir
try {
  dir = resolveInside(OUTPUT, process.argv[2] ?? '')
  if (fs.existsSync(dir)) throw new SafetyError('REFUSED: the capture folder must be new')
  fs.mkdirSync(dir)
} catch (error) {
  console.error(error.message); process.exit(2)
}
let count = 0

http.createServer((req, res) => {
  res.setHeader('Access-Control-Allow-Origin', 'http://localhost:5173')
  res.setHeader('Access-Control-Allow-Methods', 'POST')
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type, X-Content-Type-Seen')
  if (req.method === 'OPTIONS') { res.end(); return }
  const url = new URL(req.url, 'http://127.0.0.1')
  if (req.method !== 'POST' || url.pathname !== '/save') { res.statusCode = 404; res.end(); return }
  // Only safe characters, so the name can never leave the folder.
  const name = (url.searchParams.get('name') ?? 'file').replace(/[^A-Za-z0-9._-]/g, '_').replace(/^\.+/, '_').slice(0, 120)
  const chunks = []
  req.on('data', c => chunks.push(c))
  req.on('end', () => {
    try {
      count++
      const file = resolveInside(OUTPUT, path.join(dir, `${String(count).padStart(2, '0')}-${name}`))
      const body = Buffer.concat(chunks)
      fs.writeFileSync(file, body, { flag: 'wx' })
      fs.appendFileSync(path.join(dir, '_log.txt'), `${path.basename(file)}\t${req.headers['x-content-type-seen'] ?? ''}\t${body.length}\n`)
      res.end(path.basename(file))
    } catch (error) {
      res.statusCode = 400; res.end(error.message)
    }
  })
}).listen(5199, '127.0.0.1', () => console.log('capture server on http://127.0.0.1:5199, saving into ' + dir))
