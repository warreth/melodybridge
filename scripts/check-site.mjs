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
  'compose.yml',
  'compose-stack.yml',
  'assets/style.css',
  'assets/melody-tokens.css',
  'assets/site.js',
  'assets/screens/dashboard.webp',
]

for (const file of required) {
  if (!existsSync(join(root, file))) fail(`missing site/${file}`)
}

const cname = readFileSync(join(root, 'CNAME'), 'utf8').trim()
if (cname !== 'melodybridge.app') fail(`CNAME must be melodybridge.app, got ${cname || '(empty)'}`)

const compose = readFileSync('compose.yml', 'utf8')
const published = readFileSync(join(root, 'compose.yml'), 'utf8')
if (compose !== published) fail('site/compose.yml is not identical to compose.yml')

const appTokens = readFileSync('MelodyBridge.Server/wwwroot/css/melody-tokens.css', 'utf8')
const siteTokens = readFileSync(join(root, 'assets/melody-tokens.css'), 'utf8')
if (appTokens !== siteTokens) fail('site/assets/melody-tokens.css is not identical to the app token file')

for (const file of ['compose.yml', 'site/compose.yml']) {
  const text = readFileSync(file, 'utf8')
  if (!text.includes('TZ=Europe/Brussels')) fail(`${file} must set TZ=Europe/Brussels`)
  if (!text.includes('./data/music:/music')) fail(`${file} must use the local ./data bind mounts`)
}

const stack = readFileSync(join(root, 'compose-stack.yml'), 'utf8')
if (!stack.includes('MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT=true'))
  fail('site/compose-stack.yml must enable the credential export flag')
if (!stack.includes('TZ=Europe/Brussels')) fail('site/compose-stack.yml must set TZ=Europe/Brussels')
if (!stack.includes('./data/brain:/app/data')) fail('site/compose-stack.yml must keep local ./data bind mounts')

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
const filler = [
  'seamless', 'elevate', 'unlock', 'effortless', 'supercharge',
  'game-changer', 'revolutionize', 'cutting-edge', 'crafted with', 'tailored',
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
