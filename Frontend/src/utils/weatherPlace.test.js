import { describe, it, expect } from 'vitest'
import { normaliseWeatherPlace, weatherPlaceLabel, weatherPlaceSentence } from './weatherPlace.js'

const from = weather => normaliseWeatherPlace({ weather })

describe('weather place', () => {
  it('names the town the forecast was for', () => {
    const weather = from({ used: true, place: 'Amsterdam', area: null })

    expect(weatherPlaceLabel(weather)).toBe('Weather: near Amsterdam')
    expect(weatherPlaceSentence(weather)).toBe('Predicted from the weather forecast near Amsterdam,')
  })

  it('gives the rounded location where no town is near', () => {
    const weather = from({ used: true, place: null, area: '56.9° N, 4.7° W' })

    expect(weatherPlaceLabel(weather)).toBe('Weather: 56.9° N, 4.7° W (no place name)')
    expect(weatherPlaceSentence(weather)).toBe('Predicted from the weather forecast for 56.9° N, 4.7° W (no place name),')
  })

  it('says when no weather was used', () => {
    // As the app and the Functions app serialise it
    const weather = from({ used: false, place: null, area: null })

    expect(weatherPlaceLabel(weather)).toBe('Weather: no forecast in use')
    expect(weatherPlaceSentence(weather)).toContain('no weather forecast')
    expect(weatherPlaceSentence(weather)).toContain('check the home location')
  })

  it('says the place is not reported for an older app', () => {
    for (const raw of [null, {}, { weather: null }, { weather: 'York' }, { weather: {} }]) {
      const weather = normaliseWeatherPlace(raw)

      expect(weather).toBeNull()
      expect(weatherPlaceLabel(weather)).toBe('Weather: place not reported')
      expect(weatherPlaceSentence(weather)).toBe('Predicted from the weather forecast (place not reported),')
    }
  })

  it('treats a used forecast with neither name nor area as not reported', () => {
    expect(weatherPlaceLabel(from({ used: true, place: '  ' }))).toBe('Weather: place not reported')
  })
})
