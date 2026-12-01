const usd = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' })

// Business time zone (spec §6): Jacksonville, FL.
const dateTime = new Intl.DateTimeFormat('en-US', {
  timeZone: 'America/New_York',
  dateStyle: 'medium',
  timeStyle: 'medium',
})

export function formatMoney(amount: number): string {
  return usd.format(amount)
}

export function formatDateTime(iso: string): string {
  return dateTime.format(new Date(iso))
}

// A business date (YYYY-MM-DD) has no time of day: format it as that calendar date, never shifted by a zone.
const calendarDate = new Intl.DateTimeFormat('en-US', {
  timeZone: 'UTC',
  weekday: 'short',
  year: 'numeric',
  month: 'short',
  day: 'numeric',
})

export function formatDate(date: string): string {
  return calendarDate.format(new Date(`${date}T00:00:00Z`))
}
