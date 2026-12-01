import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '../lib/api'
import { useAuth } from '../lib/auth'
import type { Me } from '../lib/types'
import { ErrorBox, Loading } from './ui'

type Candidate = { linked: boolean; canLink: boolean; why?: string; employee?: { id: string; employeeNumber: string; fullName: string; jobTitle?: string } }

/**
 * For a staff account (an administrator, payroll or HR) with no employee record linked: link the record that carries the
 * account's own email address, so My workspace (leave, dependants, payslips) works. The server decides who may.
 */
export function LinkMyEmployee() {
  const { adopt } = useAuth()
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['link-employee'], queryFn: () => api.get<Candidate>('/api/payroll/auth/link-employee') })
  const link = useMutation({
    mutationFn: () => api.post<{ token?: string; user?: Me; signInAgain?: boolean }>('/api/payroll/auth/link-employee'),
    onSuccess: r => {
      if (r.token && r.user) { adopt(r.token, r.user); qc.invalidateQueries() }
      else window.location.reload()
    },
  })
  return (
    <div className="card">
      <h2>Your employee record</h2>
      <p className="small">Your account isn't linked to an employee record yet, so you can't request leave, add dependants or see your payslips here.</p>
      <ErrorBox error={q.error ?? link.error} />
      {q.isLoading ? <Loading /> : q.data?.canLink && q.data.employee
        ? <div className="actions">
            <span>{q.data.employee.fullName} <span className="muted small">{q.data.employee.employeeNumber}{q.data.employee.jobTitle ? ` · ${q.data.employee.jobTitle}` : ''}</span></span>
            <button className="btn primary" disabled={link.isPending} onClick={() => link.mutate()}>This is me: link it</button>
          </div>
        : q.data && <p className="small muted">{q.data.why}</p>}
    </div>
  )
}
