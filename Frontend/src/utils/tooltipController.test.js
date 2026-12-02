import { describe, expect, it, vi } from 'vitest'
import { createTooltipController, isOutsideTap } from './tooltipController.js'

const content = text => ({ title: 'Title', rows: [{ text }] })
const anchor = { x: 10, y: 20 }
const open = (controller, owner, extra = {}) => controller.show({ owner, content: content(owner), anchor, ...extra })

describe('one at a time', () => {
  it('shows a new tooltip in place of the old one, whoever opened it', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1')
    open(controller, 'strip:1')
    expect(controller.getState().owner).toBe('strip:1')
    open(controller, 'chart:2', { pinned: true })
    expect(controller.getState().owner).toBe('chart:2')
  })

  it('refuses a show with no owner, content or anchor', () => {
    const controller = createTooltipController()
    expect(controller.show({ content: content('a'), anchor })).toBe(false)
    expect(controller.show({ owner: 'a', anchor })).toBe(false)
    expect(controller.show({ owner: 'a', content: content('a') })).toBe(false)
    expect(controller.getState().open).toBe(false)
  })

  it('lets only the owner hide a hover', () => {
    const controller = createTooltipController()
    open(controller, 'strip:1')
    expect(controller.hide('chart:1')).toBe(false)
    expect(controller.getState().open).toBe(true)
    expect(controller.hide('strip:1')).toBe(true)
    expect(controller.getState().open).toBe(false)
  })
})

describe('pinning', () => {
  it('keeps a pinned tooltip when anything hovers', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1', { pinned: true })
    expect(open(controller, 'chart:1')).toBe(false)
    expect(open(controller, 'chart:2')).toBe(false)
    expect(controller.hide('chart:1')).toBe(false)
    expect(controller.getState().owner).toBe('chart:1')
    expect(controller.getState().pinned).toBe(true)
  })

  it('moves a pinned tooltip to another point on a click or tap', () => {
    const controller = createTooltipController()
    controller.show({ owner: 'chart:1', content: content('first'), anchor, pinned: true })
    controller.show({ owner: 'chart:1', content: content('second'), anchor: { x: 50, y: 60 }, pinned: true })
    expect(controller.getState().content.rows[0].text).toBe('second')
    expect(controller.getState().anchor).toEqual({ x: 50, y: 60 })
  })

  it('pins a hover on a click, and then ignores hovering', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1')
    expect(controller.pin('chart:1')).toBe(true)
    expect(controller.pin('chart:1')).toBe(false)
    expect(open(controller, 'chart:1')).toBe(false)
  })

  it('does not pin another owner\'s tooltip', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1')
    expect(controller.pin('chart:2')).toBe(false)
    expect(controller.getState().pinned).toBe(false)
  })
})

describe('closing', () => {
  it('closes a pinned tooltip with close() (button, Escape, outside tap)', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1', { pinned: true })
    expect(controller.close()).toBe(true)
    expect(controller.getState().open).toBe(false)
    expect(controller.close()).toBe(false)
  })

  it('closes only the named owner\'s when given one', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1', { pinned: true })
    expect(controller.close('strip:1')).toBe(false)
    expect(controller.getState().open).toBe(true)
    expect(controller.close('chart:1')).toBe(true)
  })

  it('releases a pinned tooltip when its owner goes away', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1', { pinned: true })
    expect(controller.release('chart:2')).toBe(false)
    expect(controller.release('chart:1')).toBe(true)
    expect(controller.getState().open).toBe(false)
  })

  it('can open again after closing', () => {
    const controller = createTooltipController()
    open(controller, 'chart:1', { pinned: true })
    controller.close()
    expect(open(controller, 'chart:2')).toBe(true)
  })

  it('tells close listeners which owner closed', () => {
    const controller = createTooltipController()
    const closed = vi.fn()
    controller.onClose(closed)
    open(controller, 'chart:1', { pinned: true })
    controller.close()
    expect(closed).toHaveBeenCalledWith('chart:1')
  })
})

describe('notifications', () => {
  it('only publishes when something changed', () => {
    const controller = createTooltipController()
    const seen = vi.fn()
    controller.subscribe(seen)
    open(controller, 'chart:1')
    open(controller, 'chart:1')
    expect(seen).toHaveBeenCalledTimes(1)
    controller.show({ owner: 'chart:1', content: content('other'), anchor })
    expect(seen).toHaveBeenCalledTimes(2)
  })

  it('stops notifying after unsubscribe', () => {
    const controller = createTooltipController()
    const seen = vi.fn()
    const unsubscribe = controller.subscribe(seen)
    unsubscribe()
    open(controller, 'chart:1')
    expect(seen).not.toHaveBeenCalled()
  })
})

describe('isOutsideTap', () => {
  const contains = inner => ({ contains: node => node === inner })
  it('is outside unless it lands in the tooltip or its owner', () => {
    const inPanel = {}
    const inOwner = {}
    const elsewhere = {}
    expect(isOutsideTap(inPanel, contains(inPanel), contains(inOwner))).toBe(false)
    expect(isOutsideTap(inOwner, contains(inPanel), contains(inOwner))).toBe(false)
    expect(isOutsideTap(elsewhere, contains(inPanel), contains(inOwner))).toBe(true)
    expect(isOutsideTap(elsewhere, null, null)).toBe(true)
    expect(isOutsideTap(null, contains(inPanel), contains(inOwner))).toBe(true)
  })
})
