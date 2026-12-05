#!/usr/bin/env node
// Checks the static site in site/ without a build step:
//   - required files are present
//   - local links and assets resolve
//   - compose.yml matches the root production compose file
//   - sitemap URLs point at real pages
//   - no em-dashes, en-dashes or common filler words slipped in
//
// Usage: node scripts/check-site.mjs
// Exits 1 and prints each problem.

import { readFileSync, readdirSync, statSync, existsSync } from 'node:fs'
import { join, dirname, resolve, relative, extname } from 'node:path'

const root = resolve('site')
const problems = []
const fail = (message) => problems.push(message)

const required = [
  'index.html',
  'guide.html',
  'api.html',
  'CNAME',
  '.nojekyll',
  'robots.txt',
  'sitemap.xml',
  'favicon.svg',
  'apple-touch-icon.png',
  'melody-tokens.css',
  'melody-site.css',
  'install-modal.js',
  'compose.yml',
  'compose-beta.yml',
  'compose-stack.yml',
  'compose-stack-beta.yml',
  'assets/bridge-icon.svg',
  'assets/brain-icon.svg',
  'assets/screens/dashboard.webp',
]

for (const file of required) {
  if (!existsSync(join(root, file))) fail(`missing site/${file}`)
}

const cname = readFileSync(join(root, 'CNAME'), 'utf8').trim()
if (cname !== 'melodybridge.app') fail(`CNAME must be melodybridge.app, got ${cname || '(empty)'}`)

const compose = readFileSync('compose.yml', 'utf8')
for (const copy of ['docker-compose.yml', 'site/compose.yml']) {
  if (readFileSync(copy, 'utf8') !== compose) fail(`${copy} must be identical to compose.yml`)
}

const appTokens = readFileSync('MelodyBridge.Server/wwwroot/css/melody-tokens.css', 'utf8')
const siteTokens = readFileSync(join(root, 'melody-tokens.css'), 'utf8')
if (appTokens !== siteTokens) fail('site/melody-tokens.css is not identical to the app token file')

for (const file of ['compose.yml', join(root, 'compose-beta.yml')]) {
  const text = readFileSync(file, 'utf8')
  if (!text.includes('TZ=Europe/Brussels')) fail(`${file} must set TZ=Europe/Brussels`)
  if (!text.includes('./data/music:/music')) fail(`${file} must use the local ./data bind mounts`)
}
if (!readFileSync(join(root, 'compose-beta.yml'), 'utf8').includes('melodybridge:beta'))
  fail('site/compose-beta.yml must use the beta image tag')

for (const file of ['compose-stack.yml', 'compose-stack-beta.yml']) {
  const text = readFileSync(join(root, file), 'utf8')
  if (!text.includes('MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT=true'))
    fail(`${file} must enable the credential export flag`)
  if (!text.includes('TZ=Europe/Brussels')) fail(`${file} must set TZ=Europe/Brussels`)
  if (!text.includes('./melodybridge/data/music:/music')) fail(`${file} must keep the local ./melodybridge bind mounts`)
  if (!text.includes('./melodybrain/data:/app/data')) fail(`${file} must keep the local ./melodybrain bind mounts`)
  if (!text.includes('PUID=') || !text.includes('PGID=')) fail(`${file} must pass PUID and PGID`)
  if (!text.includes('MELODYBRIDGE_API_KEY')) fail(`${file} must pass a shared API key`)
}

function walk(dir, out = []) {
  for (const entry of readdirSync(dir)) {
    const full = join(dir, entry)
    if (statSync(full).isDirectory()) walk(full, out)
    else out.push(full)
  }
  return out
}

const files = walk(root)
const textFiles = files.filter((file) =>
  ['.html', '.css', '.js', '.txt', '.xml', '.yml'].includes(extname(file)))
const htmlFiles = files.filter((file) => extname(file) === '.html')

let linkCount = 0
for (const file of htmlFiles) {
  const html = readFileSync(file, 'utf8')
  const links = [...html.matchAll(/(?:href|src)="([^"]+)"/g)].map((match) => match[1])
  for (const link of links) {
    if (!link || link.startsWith('#') || link.startsWith('http://') ||
        link.startsWith('https://') || link.startsWith('mailto:') ||
        link.startsWith('data:') || link.startsWith('//')) continue

    const targetPath = link.split('#')[0].split('?')[0]
    if (!targetPath) continue
    const target = targetPath.startsWith('/')
      ? join(root, targetPath.replace(/^\/+/, ''))
      : resolve(dirname(file), targetPath)
    linkCount += 1
    if (!existsSync(target)) {
      fail(`${relative(root, file)}: broken link ${link}`)
      continue
    }
    const hash = link.split('#')[1]
    if (hash && target.endsWith('.html')) {
      const targetHtml = readFileSync(target, 'utf8')
      if (!new RegExp(`id="${hash.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}"`).test(targetHtml)) {
        fail(`${relative(root, file)}: missing anchor ${link}`)
      }
    }
  }
}

const sitemap = readFileSync(join(root, 'sitemap.xml'), 'utf8')
for (const match of sitemap.matchAll(/<loc>https:\/\/melodybridge\.app([^<]*)<\/loc>/g)) {
  const path = match[1] === '/' ? 'index.html' : match[1].replace(/^\/+/, '')
  if (!existsSync(join(root, path))) fail(`sitemap points at missing page ${match[1]}`)
}

const dash = /[\u2013\u2014]/
// Built from parts so a grep for the plain word only finds real copy.
const filler = [
  'sea' + 'mless', 'ele' + 'vate', 'un' + 'lock', 'effort' + 'less',
  'super' + 'charge', 'game-' + 'changer', 'revolutio' + 'nize',
  'cutting-' + 'edge', 'cra' + 'fted ' + 'with', 'tail' + 'ored',
]

for (const file of textFiles) {
  const text = readFileSync(file, 'utf8')
  const lines = text.split('\n')
  lines.forEach((line, index) => {
    if (dash.test(line)) fail(`${relative(root, file)}:${index + 1}: em or en dash`)
    const lower = line.toLowerCase()
    for (const word of filler) {
      if (lower.includes(word)) fail(`${relative(root, file)}:${index + 1}: filler word "${word}"`)
    }
  })
}

if (problems.length) {
  console.error(`site check failed (${problems.length}):`)
  for (const problem of problems) console.error('  ' + problem)
  process.exit(1)
}

console.log(`site check passed: ${htmlFiles.length} pages, ${linkCount} local links, ${files.length} files`)
