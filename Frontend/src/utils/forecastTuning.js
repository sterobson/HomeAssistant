// How the battery planner's forecasts are tuned from how wrong they have been (GET battery-plan → `tuning`, published by the
// NetDaemon app, owner request 2026-12-02): the factors in force, the error behind them and the latest changes. Null when the
// app has not reported one (an older app, or before its first morning), so the page simply shows nothing.
//
// { enabled, tuned, useFactor, solarSunnyFactor, solarDullFactor, sunnyAboveKwh, useTarget, solarSunnyTarget, solarDullTarget,
//   days, useDays, solarDays, minimumDays, windowDays,
//   use, solar, solarSunny, solarDull: { days, biasPercent, dailyErrorKwh, hourlyErrorKwh, planAtOrAbovePercent },
//   changes: [{ at, reason }] }

const num = (value, fallback = 0) => (Number.isFinite(value) ? value : fallback)

function errors(raw) {
  const e = raw && typeof raw === 'object' ? raw : {}
  return {
    days: num(e.days),
    biasPercent: num(e.biasPercent),
    dailyErrorKwh: num(e.dailyErrorKwh),
    hourlyErrorKwh: num(e.hourlyErrorKwh),
    planAtOrAbovePercent: Number.isFinite(e.planAtOrAbovePercent) ? e.planAtOrAbovePercent : null
  }
}

/**
 * The tuning status from the raw battery-plan response (or from the tuning object itself), or null when there is none.
 * @returns {object | null}
 */
export function normaliseTuning(raw) {
  const t = raw && typeof raw === 'object' && raw.tuning && typeof raw.tuning === 'object' ? raw.tuning : null
  if (!t || !Number.isFinite(t.useFactor)) return null
  return {
    enabled: t.enabled !== false,
    tuned: t.tuned === true,
    solarEnabled: t.solarEnabled === true,
    useFactor: t.useFactor,
    solarSunnyFactor: num(t.solarSunnyFactor, 1),
    solarDullFactor: num(t.solarDullFactor, 1),
    sunnyAboveKwh: num(t.sunnyAboveKwh),
    useTarget: num(t.useTarget, t.useFactor),
    solarSunnyTarget: num(t.solarSunnyTarget, 1),
    solarDullTarget: num(t.solarDullTarget, 1),
    days: num(t.days),
    useDays: num(t.useDays),
    solarDays: num(t.solarDays),
    minimumDays: num(t.minimumDays, 14),
    windowDays: num(t.windowDays, 28),
    use: errors(t.use),
    solar: errors(t.solar),
    solarSunny: errors(t.solarSunny),
    solarDull: errors(t.solarDull),
    changes: Array.isArray(t.changes)
      ? t.changes.filter(c => c && typeof c.reason === 'string').map(c => ({ at: c.at ? new Date(c.at) : null, reason: c.reason }))
      : []
  }
}

/** A factor as the page writes it: "×1.05". */
export function factorText(value) {
  return `×${Number(value).toFixed(2)}`
}

/** "+4%" or "−7%", the way a percentage difference is written (a real minus sign). */
export function signedPercent(value) {
  const rounded = Math.round(value)
  if (rounded === 0) return '0%'
  return `${rounded > 0 ? '+' : '−'}${Math.abs(rounded)}%`
}

/**
 * The line under the forecast recap, e.g. "Planning use at ×1.05 and solar at ×0.94 (sunny days) / ×1.07 (dull days), from the
 * last 21 days." While there are too few days, or with tuning off, it says what the planner is using and why.
 * @param {object | null} tuning - from normaliseTuning
 */
export function tuningSummary(tuning) {
  if (!tuning) return ''
  const solar = !tuning.solarEnabled
    ? 'solar as forecast'
    : Math.abs(tuning.solarSunnyFactor - tuning.solarDullFactor) < 0.005
    ? `solar at ${factorText(tuning.solarSunnyFactor)}`
    : `solar at ${factorText(tuning.solarSunnyFactor)} on sunny days and ${factorText(tuning.solarDullFactor)} on dull ones`
  const using = `use at ${factorText(tuning.useFactor)} and ${solar}`

  if (!tuning.enabled) return `Forecast tuning is off. Planning ${using}, the fixed values.`
  if (!tuning.tuned) {
    const have = Math.max(tuning.useDays, tuning.solarDays)
    return `Planning ${using} while the forecast learns: ${have} of ${tuning.minimumDays} days measured.`
  }
  const days = Math.max(tuning.useDays, tuning.solarDays)
  return `Planning ${using}, from the last ${days} ${days === 1 ? 'day' : 'days'}.`
}

/**
 * The rows of the "how wrong was the forecast" table: what the unadjusted forecast got wrong over the measured days.
 * @returns {Array<{ key: string, label: string, days: number, bias: string, daily: string, balance: string }>}
 */
export function errorRows(tuning) {
  if (!tuning) return []
  const row = (key, label, e, balanced) => ({
    key,
    label,
    days: e.days,
    bias: e.days ? signedPercent(e.biasPercent) : '–',
    daily: e.days ? `${e.dailyErrorKwh.toFixed(1)} kWh` : '–',
    balance: balanced && e.days && e.planAtOrAbovePercent !== null ? `${Math.round(e.planAtOrAbovePercent)}%` : '–'
  })
  return [
    row('use', 'House use', tuning.use, true),
    row('solar', 'Solar', tuning.solar, false),
    row('sunny', 'Solar, sunny days', tuning.solarSunny, true),
    row('dull', 'Solar, dull days', tuning.solarDull, true)
  ]
}
