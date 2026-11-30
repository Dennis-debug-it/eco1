import { useEffect } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '../lib/api'

const key = ['organisation-logo']

/** The organisation's letterhead logo as an object URL, or null when it has none. Loaded once per session. */
export function useOrganisationLogo(enabled: boolean, tenantId?: string) {
  const q = useQuery({
    queryKey: [...key, tenantId], enabled, staleTime: Infinity, retry: false,
    queryFn: async () => {
      const { blob } = await api.fetchFile('/api/payroll/organisation/logo')
      return blob.size > 0 && blob.type.startsWith('image/') ? URL.createObjectURL(blob) : null
    },
  })
  useEffect(() => () => { if (q.data) URL.revokeObjectURL(q.data) }, [q.data])
  return q.data ?? null
}

/** Call after a letterhead logo changes, so the workspace header shows the new one. */
export function useRefreshOrganisationLogo() {
  const qc = useQueryClient()
  return () => qc.invalidateQueries({ queryKey: key })
}

/**
 * The menu's heading: the organisation's logo and name when it has a logo ("Ecosys Payroll" underneath), otherwise
 * the Ecosys mark with the organisation's name underneath, as before.
 */
export function BrandMark({ logo, organisation }: { logo: string | null; organisation: string }) {
  if (logo) return <><img className="org-logo" src={logo} alt="" /><div className="org-name">{organisation}<small>Ecosys Payroll</small></div></>
  return <><div className="logo" aria-hidden>E</div><div>Ecosys Payroll<small>{organisation}</small></div></>
}
