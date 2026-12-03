#!/usr/bin/env node
/**
 * Signs endpoints/endpoints.json into the envelope the app verifies:
 *
 *   { schema, algorithm, keyId, payload, signature }
 *
 * The payload is the unsigned file as base64, so the signature covers the
 * exact bytes and the app never has to re-serialize JSON before checking
 * it. The private key comes from ENDPOINTS_SIGNING_KEY in CI, or from
 * private/endpoints/signing-key.pem locally.
 *
 * Usage:
 *   node scripts/sign-endpoints.mjs [--key path/to/key.pem]
 */
import { readFileSync, writeFileSync } from 'node:fs'
import { createPrivateKey, sign } from 'node:crypto'
import { resolve } from 'node:path'

const root = resolve(import.meta.dirname, '..')
const payloadPath = resolve(root, 'endpoints/endpoints.json')
const signedPath = resolve(root, 'endpoints/endpoints.signed.json')

const argIndex = process.argv.indexOf('--key')
const keyArg = argIndex >= 0 ? process.argv[argIndex + 1] : null
const defaultKeyPath = resolve(root, 'private/endpoints/signing-key.pem')

function readKey() {
  const fromEnv = process.env.ENDPOINTS_SIGNING_KEY?.trim()
  if (fromEnv) {
    // A path in the environment is convenient locally; the PEM itself is
    // how the GitHub secret arrives.
    if (!fromEnv.includes('BEGIN') && !fromEnv.includes('\\n')) {
      return readFileSync(resolve(root, fromEnv), 'utf8')
    }
    return fromEnv.replaceAll('\\n', '\n')
  }

  const path = keyArg ? resolve(root, keyArg) : defaultKeyPath
  try {
    return readFileSync(path, 'utf8')
  } catch {
    console.error(`No signing key found at ${path}.`)
    console.error('Set ENDPOINTS_SIGNING_KEY or pass --key path/to/key.pem.')
    process.exit(1)
  }
}

const key = createPrivateKey(readKey())
if (key.asymmetricKeyType !== 'ec') {
  console.error(`Expected an EC private key, got ${key.asymmetricKeyType}.`)
  process.exit(1)
}

const payload = readFileSync(payloadPath)
const signature = sign('sha256', payload, {
  key,
  dsaEncoding: 'der',
})

const envelope = {
  schema: 1,
  algorithm: 'ECDSA-P256-SHA256',
  keyId: 'melodybridge-endpoints-1',
  payload: payload.toString('base64'),
  signature: signature.toString('base64'),
}

writeFileSync(signedPath, JSON.stringify(envelope, null, 2) + '\n')
console.log(`Signed ${payload.length} bytes -> ${signedPath}`)
