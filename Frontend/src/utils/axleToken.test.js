import { describe, expect, it, beforeAll } from 'vitest'
import { privateDecrypt, constants, createPrivateKey } from 'node:crypto'
import {
  AxleTokenError,
  arrayBufferToBase64,
  axleStatusLines,
  base64ToArrayBuffer,
  encryptAxleToken,
  formatAxleTime
} from './axleToken.js'

const subtle = globalThis.crypto.subtle

let keyPair
let publicKeyBase64

beforeAll(async () => {
  keyPair = await subtle.generateKey(
    { name: 'RSA-OAEP', modulusLength: 2048, publicExponent: new Uint8Array([1, 0, 1]), hash: 'SHA-256' },
    true,
    ['encrypt', 'decrypt']
  )
  publicKeyBase64 = arrayBufferToBase64(await subtle.exportKey('spki', keyPair.publicKey))
})

describe('base64 helpers', () => {
  it('round-trip every byte value', () => {
    const bytes = new Uint8Array(256)
    for (let i = 0; i < 256; i++) bytes[i] = i
    const back = new Uint8Array(base64ToArrayBuffer(arrayBufferToBase64(bytes.buffer)))
    expect(Array.from(back)).toEqual(Array.from(bytes))
  })

  it('match the standard encoding', () => {
    expect(arrayBufferToBase64(new TextEncoder().encode('hello').buffer)).toBe('aGVsbG8=')
    expect(new TextDecoder().decode(base64ToArrayBuffer('aGVsbG8='))).toBe('hello')
  })

  it('accept a Uint8Array as well as an ArrayBuffer', () => {
    expect(arrayBufferToBase64(new Uint8Array([0xff, 0x00]))).toBe('/wA=')
  })

  it('handle empty input', () => {
    expect(arrayBufferToBase64(new ArrayBuffer(0))).toBe('')
    expect(base64ToArrayBuffer('').byteLength).toBe(0)
  })
})

describe('encryptAxleToken', () => {
  it('round-trips through the private key with WebCrypto', async () => {
    const encrypted = await encryptAxleToken(publicKeyBase64, '  axle-secret-token  ')
    const plain = await subtle.decrypt({ name: 'RSA-OAEP' }, keyPair.privateKey, base64ToArrayBuffer(encrypted))
    expect(new TextDecoder().decode(plain)).toBe('axle-secret-token')
  })

  it("decrypts with OpenSSL's OAEP SHA-256, as .NET's RSAEncryptionPadding.OaepSHA256 does", async () => {
    const pkcs8 = Buffer.from(await subtle.exportKey('pkcs8', keyPair.privateKey))
    const privateKey = createPrivateKey({ key: pkcs8, format: 'der', type: 'pkcs8' })
    const encrypted = await encryptAxleToken(publicKeyBase64, 'eyJhbGciOi.payload.sig')
    const plain = privateDecrypt(
      { key: privateKey, padding: constants.RSA_PKCS1_OAEP_PADDING, oaepHash: 'sha256' },
      Buffer.from(encrypted, 'base64')
    )
    expect(plain.toString('utf8')).toBe('eyJhbGciOi.payload.sig')
  })

  it('gives different ciphertext each time (OAEP is randomised)', async () => {
    const a = await encryptAxleToken(publicKeyBase64, 'same')
    const b = await encryptAxleToken(publicKeyBase64, 'same')
    expect(a).not.toBe(b)
  })

  it('refuses an empty or whitespace token', async () => {
    await expect(encryptAxleToken(publicKeyBase64, '')).rejects.toBeInstanceOf(AxleTokenError)
    await expect(encryptAxleToken(publicKeyBase64, '   \n\t')).rejects.toBeInstanceOf(AxleTokenError)
    await expect(encryptAxleToken(publicKeyBase64, null)).rejects.toBeInstanceOf(AxleTokenError)
  })

  it('refuses without a public key', async () => {
    await expect(encryptAxleToken(null, 'token')).rejects.toBeInstanceOf(AxleTokenError)
  })

  it('says so when the public key is not a valid SPKI key', async () => {
    await expect(encryptAxleToken('bm90IGEga2V5', 'token')).rejects.toThrow(/public key couldn't be read/)
  })

  it('accepts the longest token a 2048-bit key fits and refuses one byte more, readably', async () => {
    await expect(encryptAxleToken(publicKeyBase64, 'x'.repeat(190))).resolves.toBeTypeOf('string')
    await expect(encryptAxleToken(publicKeyBase64, 'x'.repeat(191))).rejects.toThrow(/too long to send \(191 bytes; .* at most 190\)/)
  })
})

describe('formatAxleTime', () => {
  const now = new Date(2026, 11, 1, 15, 0)

  it('shows only the time today', () => {
    expect(formatAxleTime(new Date(2026, 11, 1, 14, 20).toISOString(), now)).toBe('14:20')
  })

  it('adds the date on another day', () => {
    expect(formatAxleTime(new Date(2026, 10, 28, 9, 5).toISOString(), now)).toBe('28 Nov 09:05')
  })

  it("uses the user's clock format", () => {
    const twelve = (hhmm) => `${hhmm}!`
    expect(formatAxleTime(new Date(2026, 11, 1, 14, 20).toISOString(), now, twelve)).toBe('14:20!')
  })

  it('is empty for nothing or nonsense', () => {
    expect(formatAxleTime(null, now)).toBe('')
    expect(formatAxleTime('not a date', now)).toBe('')
  })
})

describe('axleStatusLines', () => {
  const now = new Date(2026, 11, 1, 15, 0)
  const at = (h, m) => new Date(2026, 11, 1, h, m).toISOString()
  const base = {
    publicKey: 'KEY',
    tokenSource: 'none',
    tokenSetAt: null,
    lastPollAt: null,
    lastPollOk: null,
    lastError: null,
    reportedAt: null,
    pendingToken: false
  }
  const texts = (status) => axleStatusLines(status, { now }).map(l => l.text)

  it('says the server has no support yet when there is no status (404)', () => {
    expect(texts(null)).toEqual(["The server doesn't support setting an Axle token yet."])
  })

  it("explains that the app hasn't reported in when there is no public key", () => {
    const lines = texts({ ...base, publicKey: null })
    expect(lines).toEqual([
      "The app on this house hasn't reported in yet, so a token can't be sent to it. It needs the latest app version and to be online."
    ])
  })

  it('says no token is set once the app has reported without one', () => {
    expect(texts({ ...base, reportedAt: at(14, 0) })).toEqual(['No token set', 'App last reported 14:00'])
  })

  it('reports a good poll with the token from this website', () => {
    expect(texts({ ...base, tokenSource: 'web', lastPollAt: at(14, 20), lastPollOk: true }))
      .toEqual(['Token set from this website', 'Reading Axle events: last checked 14:20'])
  })

  it("reports a failed poll with the app's error, token from its config file", () => {
    const lines = axleStatusLines(
      { ...base, tokenSource: 'settings', lastPollAt: at(14, 20), lastPollOk: false, lastError: '401 Unauthorized' },
      { now }
    )
    expect(lines.map(l => l.text)).toEqual([
      "Token set in the app's config file",
      'Could not read Axle: 401 Unauthorized (last tried 14:20)'
    ])
    expect(lines[1].tone).toBe('error')
  })

  it('reports a failed poll without an error message', () => {
    expect(texts({ ...base, tokenSource: 'web', lastPollAt: at(14, 20), lastPollOk: false }))
      .toEqual(['Token set from this website', 'Could not read Axle (last tried 14:20)'])
  })

  it('says nothing about polling when the app has not tried yet (lastPollOk null)', () => {
    expect(texts({ ...base, tokenSource: 'web', lastPollAt: at(14, 20), lastPollOk: null }))
      .toEqual(['Token set from this website'])
  })

  it('shows a pending token first and keeps the last poll result', () => {
    expect(texts({ ...base, tokenSource: 'settings', pendingToken: true, lastPollAt: at(13, 0), lastPollOk: false, lastError: 'bad token' }))
      .toEqual([
        'Waiting for the app to pick up the new token…',
        "Token set in the app's config file",
        'Could not read Axle: bad token (last tried 13:00)'
      ])
  })

  it('does not say "No token set" while a first token is pending', () => {
    expect(texts({ ...base, pendingToken: true })).toEqual(['Waiting for the app to pick up the new token…'])
  })

  it('ignores an old poll once the token has been removed', () => {
    expect(texts({ ...base, lastPollAt: at(14, 20), lastPollOk: true })).toEqual(['No token set'])
  })

  it('dates a poll from an earlier day', () => {
    expect(texts({ ...base, tokenSource: 'web', lastPollAt: new Date(2026, 10, 28, 9, 5).toISOString(), lastPollOk: true }))
      .toEqual(['Token set from this website', 'Reading Axle events: last checked 28 Nov 09:05'])
  })
})
