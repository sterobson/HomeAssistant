// Battery health on the battery page (2026-12-02): turns the summary the Functions app works out (see
// Backend/App/Shared/Energy/BatteryHealthSummarizer.cs) into the sentence, bar and chart the section shows. All the sums are
// done on the server, in one place; this only words and lays out what it sends. Nothing here knows any particular battery's size.

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
const FULL_MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']

/** "2026-03" or "2026-03-14" → "Mar", or "Jan 2027" for a January (so a chart that crosses a year shows which). */
export function monthLabel(value, withYear = false) {
  const [year, month] = String(value).split('-').map(Number)
  if (!year || !month) return ''
  return withYear || month === 1 ? `${MONTHS[month - 1]} ${year}` : MONTHS[month - 1]
}

/** "2026-03-14" → "March". */
export function monthName(value) {
  const month = Number(String(value).split('-')[1])
  return month ? FULL_MONTHS[month - 1] : ''
}

/** "2026-03-14" → "14 Mar 2026". */
export function dayLabel(value) {
  const [year, month, day] = String(value).split('-').map(Number)
  return year && month && day ? `${day} ${MONTHS[month - 1]} ${year}` : ''
}

export function formatKwh(value, digits = 1) {
  return Number.isFinite(value) ? `${value.toFixed(digits)} kWh` : '–'
}

export function formatPercent(value, digits = 0) {
  return Number.isFinite(value) ? `${value.toFixed(digits)}%` : '–'
}

/** Whole numbers with a thin grouping: 4732.5 → "4,733". */
export function formatWhole(value) {
  return Number.isFinite(value) ? Math.round(value).toLocaleString('en-GB') : '–'
}

/** A throughput in MWh when it is big, else kWh: 4732 → "4.7 MWh", 800 → "800 kWh". */
export function formatThroughput(kwh) {
  if (!Number.isFinite(kwh)) return '–'
  return kwh >= 1000 ? `${(kwh / 1000).toFixed(1)} MWh` : `${Math.round(kwh)} kWh`
}

/**
 * What the capacity estimate has done between the first and last stretch of samples, in words that fit after a semicolon.
 * @param {object} change - summary.capacity.change
 */
export function trendSentence(change) {
  if (!change || !change.known) return 'too early to see a trend'
  const since = monthName(change.earlyFrom)
  const moves = []
  if (change.chargeSignificant) moves.push(`charging readings ${change.chargeChangePercent < 0 ? 'down' : 'up'} ${Math.abs(change.chargeChangePercent).toFixed(1)}%`)
  if (change.dischargeSignificant) moves.push(`discharging readings ${change.dischargeChangePercent < 0 ? 'down' : 'up'} ${Math.abs(change.dischargeChangePercent).toFixed(1)}%`)
  if (moves.length === 0) return `no clear change since ${since}`
  return `${moves.join(' and ')} since ${since}`
}

/**
 * The plain sentence at the top of the section, for example "About 98% of the usable capacity you entered (19.7 kWh), from
 * 579 large charge swings; no clear change since March". Honest about what it cannot say: with too few swings it says so.
 * @param {object|null} summary - the Functions app's summary
 */
export function healthSentence(summary) {
  if (!summary) return 'No battery health figures yet. The house app works them out each night.'
  const capacity = summary.capacity || {}
  const swings = capacity.sampleCount || 0

  if (!capacity.storedKwh) {
    if (swings === 0) {
      return 'No large, steady charge swings yet, so there is no capacity estimate. A swing needs at least 30% of charge moving at a steady rate.'
    }
    const charging = capacity.charge ? capacity.charge.count : 0
    const discharging = capacity.discharge ? capacity.discharge.count : 0
    return `Not enough swings for a capacity estimate yet: ${charging} charging and ${discharging} discharging, and each needs at least 5.`
  }

  const usable = summary.usableCapacityKwh
  let against = 'the configured capacity'
  if (summary.usableCapacityEntered && usable) against = `the usable capacity you entered (${formatKwh(usable)})`
  else if (usable) against = `the capacity in battery setup (${formatKwh(usable)})`
  const share = capacity.percentOfUsable != null ? `About ${Math.round(capacity.percentOfUsable)}% of ${against}` : `About ${formatKwh(capacity.storedKwh.median)}`
  return `${share}, from ${formatWhole(swings)} large charge swings; ${trendSentence(capacity.change)}`
}

/** "{n} full cycles" with a decimal while it is small. */
export function cyclesText(cycles) {
  if (!Number.isFinite(cycles)) return '–'
  return cycles < 10 ? cycles.toFixed(1) : formatWhole(cycles)
}

/**
 * The throughput against the warranty limit, or null when the house has set no limit (the section then says how to set one).
 * `note` says where the figure comes from, and when it is a sum of stored days, that the battery may be older than them.
 */
export function warrantyBar(summary) {
  if (!summary || !(summary.warrantyThroughputKwh > 0)) return null
  const percent = Math.max(0, Math.min(100, summary.warrantyPercent ?? 0))
  const fromCounter = summary.throughputSource === 'inverter-counter'
  return {
    percent,
    label: `${formatThroughput(summary.throughputKwh)} of ${formatThroughput(summary.warrantyThroughputKwh)}`,
    shareLabel: `${summary.warrantyPercent != null ? summary.warrantyPercent.toFixed(1) : '0'}%`,
    note: fromCounter
      ? 'From the inverter’s own lifetime counter.'
      : `Counted from ${dayLabel(summary.throughputSince)}, from the house app’s stored figures. The battery may be older than that, and days made from hourly history read low, so this is a floor.`
  }
}

/** One efficiency figure as the section shows it, or null. */
export function efficiencyView(efficiency) {
  if (!efficiency) return null
  const approximate = efficiency.approximateDays > 0
  return {
    percent: formatPercent(efficiency.percent, 1),
    detail: `${efficiency.days} days to ${dayLabel(efficiency.to)}: ${formatWhole(efficiency.dischargedKwh)} kWh out for ${formatWhole(efficiency.chargedKwh)} kWh in`,
    approximate: approximate ? `${efficiency.approximateDays} of those days come from hourly history, which reads about a point low.` : ''
  }
}

/** The sentence under the capacity chart about each direction on its own. */
export function directionSentence(label, stats) {
  if (!stats) return `${label}: no swings yet.`
  return `${label}: ${stats.median.toFixed(1)} kWh per 100% (middle half ${stats.p25.toFixed(1)} to ${stats.p75.toFixed(1)}, from ${formatWhole(stats.count)} swings).`
}

/** Round tick values covering [min, max], a few of them. */
export function niceTicks(min, max, target = 5) {
  if (!(max > min)) return [Math.round(min)]
  const rough = (max - min) / target
  const magnitude = 10 ** Math.floor(Math.log10(rough))
  const step = [1, 2, 5, 10].map((m) => m * magnitude).find((s) => s >= rough) || magnitude * 10
  const ticks = []
  for (let t = Math.ceil(min / step) * step; t <= max + 1e-9; t += step) ticks.push(Math.round(t * 1000) / 1000)
  return ticks
}

/**
 * The capacity trend as a chart: one column per month, with the stored-energy estimate and its middle-half range, and the
 * charging and discharging readings behind it. Months with too few samples have gaps, not zeros.
 * @param {object} summary - the Functions app's summary
 * @returns {{ months: Array, yMin: number, yMax: number, ticks: number[], baseline: number|null }}
 */
export function trendChart(summary) {
  const allPeriods = (summary && summary.capacity && summary.capacity.trend) || []
  // A month with too few swings at either end has nothing to draw, so the chart starts and ends where there is data (a gap in the
  // middle stays a gap)
  const hasData = (p) => Boolean(p.stored || p.charge || p.discharge)
  const first = allPeriods.findIndex(hasData)
  const last = allPeriods.length - 1 - [...allPeriods].reverse().findIndex(hasData)
  const trend = first === -1 ? [] : allPeriods.slice(first, last + 1)
  // The year is only on a label when the chart crosses a year (its first month, and every January)
  const spansYears = trend.some((period) => period.month.slice(0, 4) !== trend[0].month.slice(0, 4))
  const months = trend.map((period, index) => ({
    month: period.month,
    label: monthLabel(period.month, index === 0 && spansYears),
    stored: period.stored || null,
    charge: period.charge || null,
    discharge: period.discharge || null,
    chargeCount: period.chargeCount,
    dischargeCount: period.dischargeCount
  }))
  const baseline = summary && summary.usableCapacityKwh > 0 ? summary.usableCapacityKwh : null

  const values = []
  for (const m of months) {
    for (const spread of [m.stored, m.charge, m.discharge]) {
      if (spread) values.push(spread.low, spread.high, spread.median)
    }
  }
  if (baseline) values.push(baseline)
  if (values.length === 0) return { months, yMin: 0, yMax: 1, ticks: [], baseline }

  const low = Math.min(...values)
  const high = Math.max(...values)
  const pad = Math.max(0.5, (high - low) * 0.08)
  const ticks = niceTicks(Math.floor(low - pad), Math.ceil(high + pad))
  return { months, yMin: Math.min(ticks[0], low - pad), yMax: Math.max(ticks[ticks.length - 1], high + pad), ticks, baseline }
}

/** Where the data comes from, for the line at the foot of the section. */
export function dataNote(summary) {
  if (!summary) return ''
  const days = `${formatWhole(summary.dayCount)} days, ${dayLabel(summary.firstDay)} to ${dayLabel(summary.lastDay)}`
  const parts = []
  if (summary.recorderDays > 0) parts.push(`${formatWhole(summary.recorderDays)} from Home Assistant’s own readings`)
  if (summary.historyDays > 0) parts.push(`${formatWhole(summary.historyDays)} from stored hourly history`)
  return `${days}: ${parts.join(' and ')}.`
}
