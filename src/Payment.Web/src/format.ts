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
