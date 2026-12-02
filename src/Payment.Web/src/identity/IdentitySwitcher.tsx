import { useEffect } from 'react'
import { useIdentityStore } from './identityStore'
import { useIdentities } from './useIdentities'

/**
 * Chooses the partner/operator the dashboard acts as. Two browser windows with different
 * operators are the basis of the phase 7 conflict scenarios.
 */
export function IdentitySwitcher() {
  const { data: partners } = useIdentities()
  const identity = useIdentityStore((s) => s.identity)
  const setIdentity = useIdentityStore((s) => s.setIdentity)

  // First visit, or the remembered identity no longer exists: pick the first available one.
  useEffect(() => {
    if (!partners?.length) return
    const partner = partners.find((p) => p.code === identity?.partner)
    const valid = partner?.operators.some((o) => o.code === identity?.operator)
    if (!valid) {
      const fallback = partner ?? partners[0]
      const operator = fallback.operators[0]
      if (operator) setIdentity({ partner: fallback.code, operator: operator.code })
    }
  }, [partners, identity, setIdentity])

  if (!partners || !identity) return null
  const current = partners.find((p) => p.code === identity.partner)

  return (
    <div className="identity-switcher">
      <label>
        Partner
        <select
          value={identity.partner}
          onChange={(e) => {
            const partner = partners.find((p) => p.code === e.target.value)
            const operator = partner?.operators[0]
            if (partner && operator) setIdentity({ partner: partner.code, operator: operator.code })
          }}
        >
          {partners.map((p) => (
            <option key={p.code} value={p.code}>
              {p.name}
            </option>
          ))}
        </select>
      </label>
      <label>
        Operator
        <select
          value={identity.operator}
          onChange={(e) => setIdentity({ partner: identity.partner, operator: e.target.value })}
        >
          {current?.operators.map((o) => (
            <option key={o.code} value={o.code}>
              {o.name}
            </option>
          ))}
        </select>
      </label>
    </div>
  )
}
