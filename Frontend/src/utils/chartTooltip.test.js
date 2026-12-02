import { describe, expect, it } from 'vitest'
import { chartTooltipContent, colourAlpha, colourOf, eventIntent } from './chartTooltip.js'

describe('eventIntent', () => {
  it('hovers on a mouse move, leaves on mouse out, pins on a click', () => {
    expect(eventIntent('mousemove', false)).toBe('hover')
    expect(eventIntent('mouseout', false)).toBe('leave')
    expect(eventIntent('click', false)).toBe('pin')
  })

  it('waits for the click that follows a tap: a finger down or moving could be a scroll', () => {
    expect(eventIntent('mousedown', true)).toBeNull()
    expect(eventIntent('mousemove', true)).toBeNull()
    expect(eventIntent('click', true)).toBe('pin')
    expect(eventIntent('mouseout', true)).toBe('leave')
  })

  it('ignores the other events', () => {
    expect(eventIntent('mousedown', false)).toBeNull()
    expect(eventIntent('mouseup', false)).toBeNull()
  })
})

describe('chartTooltipContent', () => {
  const model = overrides => ({
    options: { displayColors: true },
    title: ['12:00'],
    beforeBody: [],
    body: [{ before: [], lines: ['Import: 27.5p'], after: [] }],
    afterBody: [],
    footer: [],
    labelColors: [{ backgroundColor: '#e74c3c', borderColor: '#c0392b' }],
    ...overrides
  })

  it('takes the title and one row per line, with the dataset colour on its first line', () => {
    expect(chartTooltipContent(model())).toEqual({
      title: '12:00',
      rows: [{ text: 'Import: 27.5p', swatch: '#e74c3c' }]
    })
  })

  it('keeps every line of a long "Why?" body as a row, the colour on the first only', () => {
    const content = chartTooltipContent(model({
      body: [{ before: [], lines: ['Predicted battery %: 62%', 'Charging, 02:00–05:00', 'Why: a long reason that the tooltip wraps itself'], after: [] }]
    }))
    expect(content.rows.map(row => row.text)).toEqual([
      'Predicted battery %: 62%',
      'Charging, 02:00–05:00',
      'Why: a long reason that the tooltip wraps itself'
    ])
    expect(content.rows.map(row => row.swatch)).toEqual(['#e74c3c', undefined, undefined])
  })

  it('skips datasets whose label returned nothing, and empty lines', () => {
    const content = chartTooltipContent(model({
      body: [
        { before: [], lines: [], after: [] },
        { before: [], lines: ['Export: 12.0p'], after: [''] }
      ],
      labelColors: [{ backgroundColor: '#000' }, { backgroundColor: '#27ae60' }]
    }))
    expect(content.rows).toEqual([{ text: 'Export: 12.0p', swatch: '#27ae60' }])
  })

  it('has no swatches when the chart shows no colours', () => {
    const content = chartTooltipContent(model({ options: { displayColors: false } }))
    expect(content.rows).toEqual([{ text: 'Import: 27.5p' }])
  })

  it('puts the lines of afterLabel, the body and the footer in order', () => {
    const content = chartTooltipContent(model({
      beforeBody: ['before'],
      body: [{ before: [], lines: ['Net cost: £1.20'], after: ['Includes VPP earnings: £0.40', '(an estimate)'] }],
      afterBody: ['after'],
      footer: ['footer']
    }))
    expect(content.rows.map(row => row.text)).toEqual([
      'before', 'Net cost: £1.20', 'Includes VPP earnings: £0.40', '(an estimate)', 'after', 'footer'
    ])
  })

  it('joins several title lines', () => {
    expect(chartTooltipContent(model({ title: ['Wed 2 Dec', '12:00'] })).title).toBe('Wed 2 Dec 12:00')
  })
})

describe('swatch colours', () => {
  it('reads the alpha of the colours Chart.js produces', () => {
    expect(colourAlpha('rgba(66, 165, 245, 0.1)')).toBeCloseTo(0.1)
    expect(colourAlpha('rgb(66, 165, 245)')).toBe(1)
    expect(colourAlpha('transparent')).toBe(0)
    expect(colourAlpha('#e74c3c')).toBe(1)
    expect(colourAlpha('#e74c3c80')).toBeCloseTo(0.5, 1)
    expect(colourAlpha(undefined)).toBe(1)
  })

  it('uses the line colour when a line\'s fill is nearly clear, the fill for a bar', () => {
    expect(colourOf({ backgroundColor: 'rgba(231, 76, 60, 0.05)', borderColor: '#e74c3c' })).toBe('#e74c3c')
    expect(colourOf({ backgroundColor: 'rgba(241, 196, 15, 0.7)', borderColor: '#f1c40f' })).toBe('rgba(241, 196, 15, 0.7)')
    expect(colourOf({ backgroundColor: 'transparent', borderColor: '' })).toBe('transparent')
    expect(colourOf({})).toBeUndefined()
  })
})
