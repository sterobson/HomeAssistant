// The Axle VPP token, entered on the battery page and sent down to the house's NetDaemon app.
//
// Every API endpoint is keyed only by the house ID, and SignalR broadcasts reach anyone with it, so the token
// never leaves the page in plain text: it is encrypted here to the app's own RSA public key (RSA-OAEP, SHA-256),
// and only the app holds the private key. The app decrypts with .NET's
// RSA.Decrypt(bytes, RSAEncryptionPadding.OaepSHA256). Never log the token or keep it anywhere.

export function base64ToArrayBuffer(base64) {
  const binary = atob(base64)
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i)
  }
  return bytes.buffer
}

export function arrayBufferToBase64(buffer) {
  const bytes = buffer instanceof Uint8Array ? buffer : new Uint8Array(buffer)
  let binary = ''
  for (let i = 0; i < bytes.length; i++) {
    binary += String.fromCharCode(bytes[i])
  }
  return btoa(binary)
}

// Thrown with a message fit to show the owner.
export class AxleTokenError extends Error {}

// Encrypts the token (trimmed) to the app's public key, given as base64 SPKI (DER). Returns base64 ciphertext,
// the `encryptedToken` the axle-token endpoint takes.
export async function encryptAxleToken(publicKeyBase64, token) {
  const trimmed = (token ?? '').trim()
  if (!trimmed) {
    throw new AxleTokenError('Enter a token first.')
  }
  if (!publicKeyBase64) {
    throw new AxleTokenError("The app on this house hasn't reported in yet, so a token can't be sent to it.")
  }

  const subtle = globalThis.crypto?.subtle
  if (!subtle) {
    // Web Crypto is only available on HTTPS (or localhost).
    throw new AxleTokenError("This browser can't encrypt the token here. Open the site over HTTPS and try again.")
  }

  let key
  try {
    key = await subtle.importKey(
      'spki',
      base64ToArrayBuffer(publicKeyBase64),
      { name: 'RSA-OAEP', hash: 'SHA-256' },
      false,
      ['encrypt']
    )
  } catch {
    throw new AxleTokenError("The app's public key couldn't be read, so the token wasn't sent.")
  }

  const plain = new TextEncoder().encode(trimmed)
  // RSA-OAEP with SHA-256 fits at most (key bytes - 66): 190 bytes for a 2048-bit key.
  const maxBytes = Math.floor((key.algorithm?.modulusLength ?? 0) / 8) - 66
  if (maxBytes > 0 && plain.length > maxBytes) {
    throw new AxleTokenError(`That token is too long to send (${plain.length} bytes; the app's key takes at most ${maxBytes}).`)
  }

  let cipher
  try {
    cipher = await subtle.encrypt({ name: 'RSA-OAEP' }, key, plain)
  } catch {
    throw new AxleTokenError("The token couldn't be encrypted, so it wasn't sent.")
  }
  return arrayBufferToBase64(cipher)
}

function pad(n) {
  return String(n).padStart(2, '0')
}

function sameLocalDay(a, b) {
  return a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate()
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

// "14:20" today, "28 Nov 14:20" on another day. `formatClock` turns "HH:mm" into the user's time format.
export function formatAxleTime(iso, now = new Date(), formatClock = (hhmm) => hhmm) {
  if (!iso) return ''
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return ''
  const clock = formatClock(`${pad(d.getHours())}:${pad(d.getMinutes())}`)
  return sameLocalDay(d, now) ? clock : `${d.getDate()} ${MONTHS[d.getMonth()]} ${clock}`
}

// What the Axle section says about the app, from GET axle-status (null = the endpoint isn't deployed yet or
// couldn't be read). Each line is { text, tone } with tone 'ok', 'error', 'warning' or 'muted'.
export function axleStatusLines(status, { now = new Date(), formatClock } = {}) {
  if (!status) {
    return [{ text: "The server doesn't support setting an Axle token yet.", tone: 'muted' }]
  }

  const when = (iso) => formatAxleTime(iso, now, formatClock)
  const lines = []

  if (!status.publicKey) {
    lines.push({
      text: "The app on this house hasn't reported in yet, so a token can't be sent to it. It needs the latest app version and to be online.",
      tone: 'warning'
    })
  }

  if (status.pendingToken) {
    lines.push({ text: 'Waiting for the app to pick up the new token…', tone: 'muted' })
  }

  if (status.tokenSource === 'web') {
    lines.push({ text: 'Token set from this website', tone: 'muted' })
  } else if (status.tokenSource === 'settings') {
    lines.push({ text: "Token set in the app's config file", tone: 'muted' })
  } else if (status.publicKey && !status.pendingToken) {
    // Without a public key the app has never reported, so "none" says nothing about it.
    lines.push({ text: 'No token set', tone: 'muted' })
  }

  // A poll result is about the token the app had then; once a new one is pending it may be stale, but it is
  // still the latest thing the app has said, so it stays.
  if (status.tokenSource !== 'none' && status.lastPollAt) {
    if (status.lastPollOk === true) {
      lines.push({ text: `Reading Axle events: last checked ${when(status.lastPollAt)}`, tone: 'ok' })
    } else if (status.lastPollOk === false) {
      const why = status.lastError ? `: ${status.lastError}` : ''
      lines.push({ text: `Could not read Axle${why} (last tried ${when(status.lastPollAt)})`, tone: 'error' })
    }
  }

  if (status.reportedAt) {
    lines.push({ text: `App last reported ${when(status.reportedAt)}`, tone: 'muted' })
  }

  return lines
}
