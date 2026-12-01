import { Navigate, NavLink, Route, Routes, useLocation } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api } from './lib/api'
import { OperatorRoles, P, PP, useAuth } from './lib/auth'
import { FilePreviewHost, Loading } from './components/ui'
import LoginPage from './pages/Login'
import MfaEnrol from './components/MfaEnrol'
import ChangePassword from './components/ChangePassword'
import DashboardPage from './pages/Dashboard'
import EmployeesPage from './pages/Employees'
import EmployeeDetailPage from './pages/EmployeeDetail'
import OrganisationPage from './pages/Organisation'
import CompensationPage from './pages/Compensation'
import PayrollRunsPage from './pages/PayrollRuns'
import PayrollRunDetailPage from './pages/PayrollRunDetail'
import StatutoryPage from './pages/Statutory'
import LeavePage from './pages/Leave'
import SelfServicePage from './pages/SelfService'
import ReportsPage from './pages/Reports'
import SettingsPage from './pages/Settings'
import PerformancePage from './pages/Performance'
import LearningPage from './pages/Learning'
import ExitsPage from './pages/Exits'
import RecruitmentPage from './pages/Recruitment'
import VacanciesPage from './pages/Vacancies'
import PeopleRecordsPage from './pages/PeopleRecords'
import CasesPage from './pages/Cases'
import ExpensesPage from './pages/Expenses'
import HrAnalyticsPage from './pages/HrAnalytics'
import DataProtectionPage from './pages/DataProtection'
import BillingPage from './pages/Billing'
import CareersPage from './pages/Careers'
import OrganogramPage from './pages/Organogram'
import OfferResponsePage from './pages/OfferResponse'
import OperatorOverviewPage from './pages/operator/Overview'
import OrganisationsPage from './pages/operator/Organisations'
import OrganisationProfilePage from './pages/operator/OrganisationProfile'
import SubscriptionsPage from './pages/operator/Subscriptions'
import OperatorsPage from './pages/operator/Operators'
import UsersLicencesPage from './pages/operator/UsersLicences'
import ConfigurationPage from './pages/operator/Configuration'
import SecurityAuditPage from './pages/operator/SecurityAudit'
import MonitoringPage from './pages/operator/Monitoring'
import ReferenceDataPage from './pages/operator/ReferenceData'
import { roleLabel } from './pages/operator/shared'
import { PendingSupportAlert, SupportBanner } from './components/SupportAccess'
import { AnnouncementBanners, WhatsNewPage } from './components/Announcements'
import AnnouncementsPage from './pages/operator/Announcements'
import UsagePage from './pages/operator/Usage'
import TicketsPage, { TicketPage } from './pages/operator/Tickets'
import HelpSupportPage from './pages/HelpSupport'
import DataManagementPage from './pages/operator/DataManagement'
import EmailDeliveryPage from './pages/operator/EmailDelivery'
import EmailSettingsPage from './pages/EmailSettings'
import PlatformExpensesPage from './pages/operator/Expenses'
import ProfitLossPage from './pages/operator/ProfitLoss'
import DocumentDesignerPage from './pages/operator/DocumentDesigner'
import LettersPage from './pages/operator/Letters'
import LeadsPage from './pages/operator/Leads'
import LeadDetailPage from './pages/operator/LeadDetail'
import QuotationsPage from './pages/operator/Quotations'
import RolloutsPage from './pages/operator/Rollouts'
import EmailTemplatesPage from './pages/operator/EmailTemplates'
import { NavGroups, type NavGroup } from './components/NavGroups'
import { BrandMark, useOrganisationLogo } from './components/OrganisationBrand'
import MigrationPage, { type MigrationStatus } from './pages/Migration'
import IntegrationsPage from './pages/Integrations'
import SignupPage, { VerifyEmailPage } from './pages/Signup'
import { ForgotPasswordPage, ResetPasswordPage } from './pages/PasswordReset'
import { useHrMe } from './lib/lookups'
import { useAutoHideMenu } from './lib/menu'
import { Feature, useBillingStatus, type BillingStatus } from './lib/billing'

export default function App() {
  const { user, loading, logout, can } = useAuth()
  const location = useLocation()
  const menu = useAutoHideMenu(location.pathname)
  const ready = !!user && !user.mustChangePassword && (!user.mfaRequired || user.mfaSatisfied)
  const hrMe = useHrMe(ready)
  const billing = useBillingStatus(ready)
  // The organisation's own logo heads its workspace; operators keep the Ecosys mark.
  const orgLogo = useOrganisationLogo(ready && !user!.roles.every(r => OperatorRoles.includes(r)), user?.tenantId)
  // Everyone who works on payroll should see that nothing can be paid yet, not only whoever started the migration.
  const migration = useQuery({ queryKey: ['migration'], queryFn: () => api.get<MigrationStatus>('/api/payroll/migration'), enabled: ready && !!user?.permissions.includes('employees.read') })
  // Public pages that work whether or not anyone is signed in on this browser:
  // a candidate's offer link, and the careers page (candidates never sign in).
  // A reset link must work even if someone else is still signed in on this browser.
  if (location.pathname === '/reset-password') return <ResetPasswordPage />
  if (location.pathname.startsWith('/offer/')) return <Routes><Route path="/offer/:token" element={<OfferResponsePage />} /></Routes>
  if (location.pathname.startsWith('/careers/')) return (
    <Routes>
      <Route path="/careers/:slug" element={<CareersPage />} />
      <Route path="/careers/:slug/jobs/:jobId" element={<CareersPage />} />
      <Route path="*" element={<CareersPage />} />
    </Routes>
  )
  if (loading) return <Loading what="Signing in" />
  if (!user) return (
    <Routes>
      <Route path="/signup" element={<SignupPage />} />
      <Route path="/verify-email" element={<VerifyEmailPage />} />
      <Route path="/forgot-password" element={<ForgotPasswordPage />} />
      <Route path="*" element={<LoginPage />} />
    </Routes>
  )
  if (user.mustChangePassword) return <ChangePassword gate />
  if (user.mfaRequired && !user.mfaSatisfied) return user.mfaEnabled
    ? <div className="login"><div className="card"><h2>Sign in again</h2><p className="small">Your session was started without a verification code. Sign out and sign in again with a verification code.</p><button className="btn primary" onClick={logout}>Sign out</button></div></div>
    : <MfaEnrol gate />

  const employeeOnly = user.roles.length === 1 && user.roles[0] === 'Employee'
  // Operators work in the platform organisation, which holds no payroll: they get the console's own menu.
  const operatorOnly = user.roles.length > 0 && user.roles.every(r => OperatorRoles.includes(r))
  const b = billing.data
  const inPlan = (f: string) => !b || b.managed || b.features.includes(f)
  const manager = (hrMe.data?.directReports ?? 0) > 0
  const staff = !!user.employeeId
  const count = (n?: number) => (n ? ` (${n})` : '')
  // Menu items follow permissions; the API enforces them either way.
  // The operator console's menu: similar pages grouped under one icon each.
  const operatorGroups: NavGroup[] = [
    { id: 'overview', label: 'Overview', icon: 'home', items: [{ to: '/operator', label: 'Overview', show: can(PP.TenantsRead) }] },
    { id: 'customers', label: 'Customers', icon: 'building', items: [
      { to: '/operator/organisations', label: 'Organisations', show: can(PP.TenantsRead) },
      { to: '/operator/users', label: 'Users & licences', show: can(PP.TenantsRead) },
      { to: '/operator/usage', label: 'Usage & analytics', show: can(PP.TenantsRead) },
    ] },
    { id: 'finance', label: 'Finance', icon: 'receipt', items: [
      { to: '/operator/subscriptions', label: 'Plans, subscriptions & invoices', show: can(PP.BillingRead) },
      { to: '/operator/finance/expenses', label: 'Expenses', show: can(PP.BillingRead) },
      { to: '/operator/finance/pnl', label: 'Profit & loss', show: can(PP.BillingRead) },
    ] },
    { id: 'sales', label: 'Sales', icon: 'handshake', items: [
      { to: '/operator/crm/leads', label: 'Leads & pipeline', show: can(PP.CrmManage) },
      { to: '/operator/crm/quotations', label: 'Quotations', show: can(PP.QuotesManage) },
      { to: '/operator/letters', label: 'Letters', show: can(PP.CrmManage) },
    ] },
    { id: 'support', label: 'Support', icon: 'lifebuoy', items: [
      { to: '/operator/tickets', label: 'Support tickets', show: can(PP.TicketsManage) },
      { to: '/operator/announcements', label: 'Announcements', show: can(PP.AnnouncementsManage) },
    ] },
    { id: 'system', label: 'System', icon: 'activity', items: [
      { to: '/operator/monitoring', label: 'Monitoring', show: can(PP.MonitorRead) },
      { to: '/operator/security', label: 'Security & audit', show: can(PP.AuditRead) },
      { to: '/operator/data', label: 'Backup & data', show: can(PP.DataManage) || can(PP.DataDelete) },
    ] },
    { id: 'settings', label: 'Settings', icon: 'settings', items: [
      { to: '/operator/configuration', label: 'Platform configuration', show: can(PP.ConfigManage) },
      { to: '/operator/email', label: 'Email delivery', show: can(PP.ConfigManage) },
      { to: '/operator/email-templates', label: 'Email templates', show: can(PP.ConfigManage) },
      { to: '/operator/documents', label: 'Document designer', show: can(PP.ConfigManage) },
      { to: '/operator/rollouts', label: 'Feature rollouts', show: can(PP.ConfigManage) },
      { to: '/operator/reference', label: 'Reference data', show: can(PP.ConfigManage) },
      { to: '/operator/operators', label: 'Operator accounts', show: can(PP.OperatorsManage) },
      { to: '/settings', label: 'My account & security', show: true },
    ] },
  ]
  // The customer menu: similar pages grouped under one icon each.
  const customerGroups: NavGroup[] = [
    { id: 'dashboard', label: 'Dashboard', icon: 'home', items: [{ to: '/', label: 'Dashboard', show: can(P.ReportsRead) }] },
    { id: 'me', label: 'My workspace', icon: 'user', items: [
      // Staff accounts not yet linked to their employee record see it too, so they can link it from there.
      { to: '/self-service', label: 'My workspace', show: staff || (!employeeOnly && !user.support) },
      { to: '/vacancies', label: 'Vacancies', show: staff && inPlan(Feature.Recruitment) },
    ] },
    { id: 'people', label: 'People', icon: 'users', items: [
      { to: '/employees', label: 'Employees', show: can(P.EmployeesRead) },
      { to: '/organisation', label: 'Organisation', show: can(P.OrganisationManage) || can(P.EmployeesRead) },
      { to: '/organogram', label: 'Organogram', show: can(P.EmployeesRead) },
      { to: '/people-records', label: 'People records', show: can(P.HrDocuments) || (inPlan(Feature.PeopleRecords) && (can(P.HrBenefits) || can(P.HrAssets) || can(P.EmployeesRead))) },
      // Hiring managers see their own vacancies and interviews to score, without the recruitment permission.
      { to: '/recruitment', label: can(P.HrRecruitment) ? 'Recruitment' : `My hiring${count(hrMe.data?.interviewsToScore)}`, show: inPlan(Feature.Recruitment) && (can(P.HrRecruitment) || (hrMe.data?.hiring ?? 0) > 0 || (hrMe.data?.interviewsToScore ?? 0) > 0) },
      { to: '/exits', label: 'Exits & final dues', show: can(P.HrSeparations) || can(P.PayrollPrepare) || can(P.PayrollApprove) },
    ] },
    { id: 'hr', label: 'Time, leave & HR', icon: 'briefcase', items: [
      { to: '/leave', label: `Leave${count(hrMe.data?.pendingLeave)}`, show: can(P.LeaveApprove) || manager || staff },
      { to: '/performance', label: `Performance${count(hrMe.data?.reviewsToComplete)}`, show: (can(P.HrPerformance) || manager || can(P.SalaryRead)) && inPlan(Feature.Performance) },
      { to: '/learning', label: `Learning${count(hrMe.data?.pendingNominations)}`, show: (can(P.HrLearning) || manager || staff) && inPlan(Feature.Learning) },
      { to: '/expenses', label: `Expenses${count(hrMe.data?.pendingExpenses)}`, show: can(P.ExpensesFinance) || staff },
      { to: '/cases', label: 'Cases', show: can(P.HrCases) && inPlan(Feature.Cases) },
      { to: '/hr-analytics', label: 'HR analytics', show: can(P.ReportsRead) },
    ] },
    { id: 'payroll', label: 'Payroll', icon: 'wallet', items: [
      { to: '/compensation', label: 'Compensation', show: can(P.CompensationManage) || can(P.SalaryRead) },
      { to: '/payroll', label: 'Payroll processing', show: can(P.SalaryRead) },
      { to: '/statutory', label: 'Statutory compliance', show: can(P.StatutoryManage) || can(P.StatutoryApprove) || can(P.SalaryRead) },
      { to: '/reports', label: 'Reports & audit', show: can(P.ReportsRead) || can(P.AuditRead) },
    ] },
    { id: 'settings', label: 'Settings', icon: 'settings', items: [
      { to: '/settings', label: 'Settings & security', show: true },
      { to: '/email-settings', label: 'Email sender', show: can(P.OrganisationManage) },
      { to: '/data-protection', label: 'Data protection', show: can(P.OrganisationManage) },
      { to: '/integrations', label: 'Integrations & API', show: can(P.IntegrationsManage) },
      { to: '/migration', label: 'Data migration', show: can(P.EmployeesWrite) || can(P.OrganisationManage) },
      { to: '/billing', label: 'Billing', show: !!b?.saas && !b.managed && can(P.BillingManage) },
    ] },
    { id: 'help', label: 'Help', icon: 'help', items: [
      { to: '/help', label: 'Help & support', show: !employeeOnly && !user.support },
      { to: '/whats-new', label: "What's new", show: true },
    ] },
  ]

  return (
    <div className={`shell${menu.docked ? '' : ' menu-hidden'}${menu.open ? ' menu-open' : ''}`}>
      {!menu.docked && menu.wide && !menu.open && <div className="menu-edge" aria-hidden onMouseEnter={menu.edgeEnter} onMouseLeave={menu.edgeLeave} />}
      {!menu.docked && menu.open && <div className="menu-backdrop" aria-hidden onClick={menu.close} onMouseEnter={() => { if (menu.byHover) menu.close() }} />}
      <aside className="sidebar" id="main-menu" inert={!menu.docked && !menu.open} onMouseLeave={() => { if (menu.wide && !menu.docked) menu.close() }}>
        <div className="brand">
          <BrandMark logo={orgLogo} organisation={user.tenantName} />
          {menu.wide && <PinButton pinned={menu.pinned} onToggle={() => menu.setPinned(!menu.pinned)} />}
        </div>
        <NavGroups groups={operatorOnly ? operatorGroups : customerGroups} exact={['/', '/operator']} />
        <div className="user">
          <b>{user.displayName}</b>
          {user.roles.map(r => roleLabel[r] ?? r).join(', ')}
          <div className="actions" style={{ marginTop: 8 }}>
            <button className="btn sm" onClick={logout}>Sign out</button>
          </div>
        </div>
      </aside>
      <main className="main">
        {!menu.docked && <header className="topbar">
          <button className="menu-btn" aria-label="Menu" aria-expanded={menu.open} aria-controls="main-menu" onClick={menu.toggle}><span aria-hidden>☰</span></button>
          <div className="brand"><BrandMark logo={orgLogo} organisation={user.tenantName} /></div>
        </header>}
        {user.support && <SupportBanner support={user.support} />}
        {!user.support && can(P.SupportApprove) && <PendingSupportAlert />}
        {!operatorOnly && <AnnouncementBanners />}
        {b?.maintenance && <div className="alert warn" role="status"><b>Maintenance in progress.</b> {b.maintenance.message} You can still view and export your records; changes are paused until it ends.</div>}
        {b && <SubscriptionBanner status={b} admin={can(P.BillingManage)} />}
        {migration.data?.inMigration && <div className="alert info" role="status">Migration mode: payroll can be calculated and compared with the old system, but not approved, paid or filed until go-live is signed. <NavLink to="/migration">Data migration</NavLink></div>}
        <Routes>
          <Route path="/" element={employeeOnly ? <Navigate to="/self-service" replace /> : operatorOnly ? <Navigate to="/operator" replace /> : <DashboardPage />} />
          <Route path="/billing" element={<BillingPage />} />
          <Route path="/organogram" element={<OrganogramPage />} />
          <Route path="/operator" element={<OperatorOverviewPage />} />
          <Route path="/operator/organisations" element={<OrganisationsPage />} />
          <Route path="/operator/organisations/:id" element={<OrganisationProfilePage />} />
          <Route path="/operator/subscriptions" element={<SubscriptionsPage />} />
          <Route path="/operator/operators" element={<OperatorsPage />} />
          <Route path="/operator/users" element={<UsersLicencesPage />} />
          <Route path="/operator/configuration" element={<ConfigurationPage />} />
          <Route path="/operator/security" element={<SecurityAuditPage />} />
          <Route path="/operator/monitoring" element={<MonitoringPage />} />
          <Route path="/operator/reference" element={<ReferenceDataPage />} />
          <Route path="/operator/announcements" element={<AnnouncementsPage />} />
          <Route path="/operator/usage" element={<UsagePage />} />
          <Route path="/operator/tickets" element={<TicketsPage />} />
          <Route path="/operator/tickets/:id" element={<TicketPage />} />
          <Route path="/help" element={<HelpSupportPage />} />
          <Route path="/operator/data" element={<DataManagementPage />} />
          <Route path="/operator/email" element={<EmailDeliveryPage />} />
          <Route path="/operator/email-templates" element={<EmailTemplatesPage />} />
          <Route path="/operator/finance/expenses" element={<PlatformExpensesPage />} />
          <Route path="/operator/finance/pnl" element={<ProfitLossPage />} />
          <Route path="/operator/documents" element={<DocumentDesignerPage />} />
          <Route path="/operator/letters" element={<LettersPage />} />
          <Route path="/operator/rollouts" element={<RolloutsPage />} />
          <Route path="/operator/crm/leads" element={<LeadsPage />} />
          <Route path="/operator/crm/leads/:id" element={<LeadDetailPage />} />
          <Route path="/operator/crm/quotations" element={<QuotationsPage />} />
          <Route path="/whats-new" element={<WhatsNewPage />} />
          <Route path="/email-settings" element={<EmailSettingsPage />} />
          <Route path="/self-service" element={<SelfServicePage />} />
          <Route path="/vacancies" element={<VacanciesPage />} />
          <Route path="/employees" element={<EmployeesPage />} />
          <Route path="/employees/:id" element={<EmployeeDetailPage />} />
          <Route path="/organisation" element={<OrganisationPage />} />
          <Route path="/leave" element={<LeavePage />} />
          <Route path="/compensation" element={<CompensationPage />} />
          <Route path="/payroll" element={<PayrollRunsPage />} />
          <Route path="/payroll/:id" element={<PayrollRunDetailPage />} />
          <Route path="/statutory" element={<StatutoryPage />} />
          <Route path="/reports" element={<ReportsPage />} />
          <Route path="/settings" element={<SettingsPage />} />
          <Route path="/performance" element={<PerformancePage />} />
          <Route path="/learning" element={<LearningPage />} />
          <Route path="/exits" element={<ExitsPage />} />
          <Route path="/recruitment" element={<RecruitmentPage />} />
          <Route path="/people-records" element={<PeopleRecordsPage />} />
          <Route path="/cases" element={<CasesPage />} />
          <Route path="/expenses" element={<ExpensesPage />} />
          <Route path="/hr-analytics" element={<HrAnalyticsPage />} />
          <Route path="/data-protection" element={<DataProtectionPage />} />
          <Route path="/migration" element={<MigrationPage />} />
          <Route path="/integrations" element={<IntegrationsPage />} />
          <Route path="*" element={<Navigate to="/" replace />} />
        </Routes>
      </main>
      <FilePreviewHost />
    </div>
  )
}

/** Trial countdown, overdue and read-only notices. Everyone sees read-only (it explains blocked changes); only billing admins see trial and payment nags. */
function SubscriptionBanner({ status: b, admin }: { status: BillingStatus; admin: boolean }) {
  if (!b.saas || b.managed) return null
  const link = admin ? <> <NavLink to="/billing">Go to billing</NavLink></> : null
  if (b.readOnly) return <div className="alert danger" role="status">This organisation's account is read-only{b.status === 'Cancelled' ? ' because the subscription was cancelled' : b.suspensionReason ? `: ${b.suspensionReason.toLowerCase()}` : ''}. You can view and export records but not make changes.{admin ? link : ' Ask your administrator to reactivate it.'}</div>
  if (!admin) return null
  if (b.status === 'PastDue') return <div className="alert warn" role="status">An invoice is overdue. Pay it to avoid the account becoming read-only.{link}</div>
  if (b.status === 'Trialing' && !b.activated && (b.trialDaysLeft ?? 99) <= 7) return <div className="alert info" role="status">Your free trial ends in {b.trialDaysLeft} day{b.trialDaysLeft === 1 ? '' : 's'}. Add billing details to keep going.{link}</div>
  if (b.cancelAtPeriodEnd) return <div className="alert warn" role="status">Your subscription is set to end at the close of this billing period.{link}</div>
  return null
}

/** Pins the menu open (stops it auto-hiding), or unpins it so it slides away until you point at the left edge or press ☰. */
function PinButton({ pinned, onToggle }: { pinned: boolean; onToggle: () => void }) {
  const label = pinned ? 'Unpin menu: hide it until I point at the left edge' : 'Pin menu: keep it open'
  return (
    <button type="button" className={`pin-btn${pinned ? ' pinned' : ''}`} onClick={onToggle} aria-pressed={pinned} aria-label={label} title={label}>
      <svg viewBox="0 0 24 24" width="16" height="16" aria-hidden fill={pinned ? 'currentColor' : 'none'} stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
        <path d="M9 4h6l-1 6 3 3v2H7v-2l3-3-1-6z" />
        <path d="M12 15v6" fill="none" />
      </svg>
    </button>
  )
}
