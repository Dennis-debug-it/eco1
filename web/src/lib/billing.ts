import { useQuery } from '@tanstack/react-query'
import { api } from './api'

export type PlanView = {
  id: string; code: string; name: string; description?: string; currency: string; monthlyBaseFee: number; includedEmployees: number; pricePerAdditionalEmployee: number
  maxEmployees?: number | null; maxLegalEntities?: number | null; maxUsers?: number | null; features: string[]; isPublic: boolean; isActive: boolean; sortOrder: number
  quarterlyDiscountPercent?: number | null; annualDiscountPercent?: number | null
  usagePrices?: UsagePrice[]
}

export type UsagePrice = { meter: string; label?: string; included: number; unitSize: number; pricePerUnit: number }
export const usageMeters: Record<string, string> = { api_calls: 'Public API calls', sms: 'SMS messages', whatsapp: 'WhatsApp messages', storage_gb: 'File storage (GB)' }

/** "Public API calls: 100,000 a month included, then KES 50 per 1,000", one per priced meter; '' when usage isn't charged. */
export function usageLine(p: PlanView) {
  const money = (v: number) => new Intl.NumberFormat('en-KE', { style: 'currency', currency: p.currency, maximumFractionDigits: 2 }).format(v)
  const n = (v: number) => new Intl.NumberFormat('en-KE').format(v)
  return (p.usagePrices ?? []).filter(u => u.pricePerUnit > 0).map(u =>
    `${usageMeters[u.meter] ?? u.label ?? u.meter}: ${n(u.included)} a month included, then ${money(u.pricePerUnit)} ${u.unitSize === 1 ? 'each' : `per ${n(u.unitSize)}`}`).join(' · ')
}

export type BillingStatus = {
  saas: boolean; managed: boolean; status?: 'Trialing' | 'Active' | 'PastDue' | 'Suspended' | 'Cancelled'; planCode?: string; planName?: string; features: string[]
  readOnly: boolean; trialEndsOn?: string; trialDaysLeft?: number; activated: boolean; cancelAtPeriodEnd: boolean; suspensionReason?: string
  usage?: { employees: number; maxEmployees?: number | null; legalEntities: number; maxLegalEntities?: number | null; users?: number; maxUsers?: number | null }
  maintenance?: { message?: string; since?: string } | null
  /** Feature flags on for this organisation (gradual rollouts). */
  flags?: string[]
}

/** Plan features (PlanFeatures on the server). Everything else is in every plan. */
export const Feature = {
  Recruitment: 'recruitment', Performance: 'performance', Learning: 'learning', Cases: 'cases', PeopleRecords: 'people_records', Api: 'api',
} as const

export const featureLabel: Record<string, string> = {
  recruitment: 'Recruitment', performance: 'Performance', learning: 'Learning & development', cases: 'Employee relations cases',
  people_records: 'Positions, benefits & assets', api: 'API & webhooks',
}

/** Feature flags (FeatureFlagCatalog on the server). */
export const Flag = { MpesaPrompt: 'mpesa-prompt' } as const

/** Whether a gradually rolled-out feature is on for the signed-in organisation. */
export function useFlag(flag: string) {
  return useBillingStatus().data?.flags?.includes(flag) ?? false
}

/** Subscription status for the signed-in organisation. Operator-managed organisations and licensed installs report managed: true. */
export function useBillingStatus(enabled = true) {
  return useQuery({ queryKey: ['billing-status'], queryFn: () => api.get<BillingStatus>('/api/payroll/billing/status'), enabled, staleTime: 60_000 })
}

/** True when the organisation's plan includes the feature (always true when not billed through a plan, or while loading). */
export function usePlanFeature(feature: string, enabled = true) {
  const q = useBillingStatus(enabled)
  return !q.data || q.data.managed || q.data.features.includes(feature)
}

/** "KES 7,500 / month incl. 25 employees, then KES 200 each" */
export function priceLine(p: PlanView) {
  const money = (v: number) => new Intl.NumberFormat('en-KE', { style: 'currency', currency: p.currency, maximumFractionDigits: 0 }).format(v)
  const base = `${money(p.monthlyBaseFee)} / month`
  if (p.pricePerAdditionalEmployee <= 0) return p.monthlyBaseFee > 0 ? base : 'Custom pricing'
  return `${base} incl. ${p.includedEmployees} employees, then ${money(p.pricePerAdditionalEmployee)} each`
}

export function limitsLine(p: PlanView) {
  const emp = p.maxEmployees ? `Up to ${p.maxEmployees} employees` : 'Unlimited employees'
  const le = p.maxLegalEntities ? `${p.maxLegalEntities} ${p.maxLegalEntities === 1 ? 'company' : 'companies'}` : 'unlimited companies'
  const users = p.maxUsers ? `, ${p.maxUsers} staff accounts` : ''
  return `${emp}, ${le}${users}`
}

export type Interval = 'Monthly' | 'Quarterly' | 'Annual'
export const intervalLabel: Record<Interval, string> = { Monthly: 'Monthly', Quarterly: 'Quarterly', Annual: 'Annual' }

/** How the plan can be billed: monthly always; quarterly and annual when the plan sets a discount for them (0 included). */
export function intervalsOf(p: PlanView): Interval[] {
  return ['Monthly', ...(p.quarterlyDiscountPercent != null ? ['Quarterly' as const] : []), ...(p.annualDiscountPercent != null ? ['Annual' as const] : [])]
}

/** "Quarterly: 10% off the base fee · Annual: 15% off", or '' when the plan is monthly only. */
export function termLine(p: PlanView) {
  const part = (label: string, pct?: number | null) => pct == null ? null : `${label}: ${pct ? `${pct}% off the base fee` : 'base fee in advance'}`
  return [part('Quarterly', p.quarterlyDiscountPercent), part('Annual', p.annualDiscountPercent)].filter(Boolean).join(' · ')
}

/** What paying a term up front means, for forms. */
export const intervalExplainer = 'Quarterly and annual billing invoice the base fee for the whole term in advance, at the plan\'s discount. Employees above the included number are still invoiced monthly in arrears.'
