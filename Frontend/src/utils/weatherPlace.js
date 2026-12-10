// Where the weather behind the battery's predictions was for (the battery-plan response's `weather`, worked out by the
// house app: a town name, or the location to the nearest 0.1° where no town is near). Shown so that a wrong home location
// in Home Assistant is obvious at a glance.

/** { used, place, area } from the response, or null when the app has not reported it (an older app or Functions). */
export function normaliseWeatherPlace(raw) {
  const weather = raw && typeof raw === 'object' ? raw.weather : null
  if (!weather || typeof weather !== 'object' || typeof weather.used !== 'boolean') return null
  const text = value => (typeof value === 'string' && value.trim() ? value.trim() : null)
  return { used: weather.used, place: text(weather.place), area: text(weather.area) }
}

/** The short line beside the battery page's buttons and the home page's "This week" title: "Weather: near York". */
export function weatherPlaceLabel(weather) {
  if (weather && !weather.used) return 'Weather: no forecast in use'
  if (weather?.place) return `Weather: near ${weather.place}`
  if (weather?.area) return `Weather: ${weather.area} (no place name)`
  return 'Weather: place not reported'
}

/** The start of the 7-day outlook's note, up to the list of what else the prediction is made from. */
export function weatherPlaceSentence(weather) {
  if (weather && !weather.used) {
    return 'Predicted with no weather forecast, so solar is the last week\'s average (check the home location in Home Assistant if this stays). Also from'
  }
  if (weather?.place) return `Predicted from the weather forecast near ${weather.place},`
  if (weather?.area) return `Predicted from the weather forecast for ${weather.area} (no place name),`
  return 'Predicted from the weather forecast (place not reported),'
}
