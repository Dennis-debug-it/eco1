import { useEffect, useState, type ReactNode } from 'react'
import { NavLink, useLocation } from 'react-router-dom'

export type NavItem = { to: string; label: string; show: boolean }
export type NavGroup = { id: string; label: string; icon: IconName; items: NavItem[] }

const storeKey = 'ecosys.navGroupsOpen'

/** Path match for a menu item: the page itself or anything under it (an organisation's profile, a lead). */
const matches = (pathname: string, to: string, exact: boolean) => exact ? pathname === to : pathname === to || pathname.startsWith(to + '/')

/**
 * A menu of collapsible groups, each with an icon. A group with one item is a plain link. The group holding the open
 * page is always expanded; which other groups are open is remembered in this browser.
 */
export function NavGroups({ groups, exact = [] }: { groups: NavGroup[]; exact?: string[] }) {
  const { pathname } = useLocation()
  const visible = groups.map(g => ({ ...g, items: g.items.filter(i => i.show) })).filter(g => g.items.length > 0)
  const isActive = (i: NavItem) => matches(pathname, i.to, exact.includes(i.to))
  const current = visible.find(g => g.items.some(isActive))?.id
  const [open, setOpen] = useState<Record<string, boolean>>(() => {
    try { return JSON.parse(localStorage.getItem(storeKey) ?? '{}') as Record<string, boolean> } catch { return {} }
  })
  useEffect(() => { try { localStorage.setItem(storeKey, JSON.stringify(open)) } catch { /* storage unavailable */ } }, [open])
  // Opening a page in a collapsed group expands it, so the menu always shows where you are.
  useEffect(() => { if (current && open[current] === false) setOpen(o => ({ ...o, [current]: true })) }, [current]) // eslint-disable-line react-hooks/exhaustive-deps

  return (
    <nav className="nav grouped" aria-label="Main">
      {visible.map(g => {
        if (g.items.length === 1 && g.items[0].label === g.label) {
          const i = g.items[0]
          return <NavLink key={g.id} to={i.to} end={exact.includes(i.to)} className={({ isActive: a }) => `top${a ? ' active' : ''}`}><Icon name={g.icon} />{i.label}</NavLink>
        }
        const expanded = open[g.id] ?? (g.id === current)
        const panel = `nav-group-${g.id}`
        return (
          <div key={g.id} className={`group${g.id === current ? ' current' : ''}`}>
            <button type="button" className="group-head" aria-expanded={expanded} aria-controls={panel} onClick={() => setOpen({ ...open, [g.id]: !expanded })}>
              <Icon name={g.icon} /><span>{g.label}</span><Chevron open={expanded} />
            </button>
            {expanded && <div id={panel} className="group-items">
              {g.items.map(i => <NavLink key={i.to} to={i.to} end={exact.includes(i.to)} className={() => (isActive(i) ? 'active' : '')}>{i.label}</NavLink>)}
            </div>}
          </div>
        )
      })}
    </nav>
  )
}

export type IconName = 'home' | 'building' | 'handshake' | 'lifebuoy' | 'activity' | 'settings' | 'user' | 'users' | 'briefcase' | 'wallet' | 'help' | 'receipt'

const paths: Record<IconName, ReactNode> = {
  home: <><path d="M3 10.5 12 3l9 7.5" /><path d="M5 9.5V21h5v-6h4v6h5V9.5" /></>,
  building: <><rect x="4" y="3" width="16" height="18" rx="1" /><path d="M8 7h2M14 7h2M8 11h2M14 11h2M8 15h2M14 15h2M10 21v-3h4v3" /></>,
  handshake: <><path d="M3 12l4-4 5 2 5-2 4 4" /><path d="M7 8v6l4 4a1.5 1.5 0 0 0 2-2l3 1a1.5 1.5 0 0 0 1-2.5L17 8" /><path d="M11 18l-1.5-1.5M9 16l-1.5-1.5" /></>,
  lifebuoy: <><circle cx="12" cy="12" r="9" /><circle cx="12" cy="12" r="4" /><path d="M5.6 5.6l3.6 3.6M14.8 14.8l3.6 3.6M18.4 5.6l-3.6 3.6M9.2 14.8l-3.6 3.6" /></>,
  activity: <><path d="M3 12h4l3-8 4 16 3-8h4" /></>,
  user: <><circle cx="12" cy="8" r="4" /><path d="M4 21a8 8 0 0 1 16 0" /></>,
  users: <><circle cx="9" cy="8" r="3.5" /><path d="M2.5 20a6.5 6.5 0 0 1 13 0" /><path d="M16 4.5a3.5 3.5 0 0 1 0 7M18 14a6.5 6.5 0 0 1 3.5 6" /></>,
  briefcase: <><rect x="3" y="7" width="18" height="13" rx="2" /><path d="M8 7V5a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2M3 13h18" /></>,
  wallet: <><path d="M4 7h15a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h12" /><path d="M16 13.5h2" /></>,
  help: <><circle cx="12" cy="12" r="9" /><path d="M9.5 9.5a2.5 2.5 0 1 1 3.5 2.3c-.7.3-1 .9-1 1.7M12 17h.01" /></>,
  receipt: <><path d="M6 3h12v18l-3-2-3 2-3-2-3 2z" /><path d="M9 8h6M9 12h6M9 16h3" /></>,
  settings: <><circle cx="12" cy="12" r="3" /><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.8l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-1.8-.3 1.7 1.7 0 0 0-1 1.5V21a2 2 0 1 1-4 0v-.1a1.7 1.7 0 0 0-1.1-1.5 1.7 1.7 0 0 0-1.8.3l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1a1.7 1.7 0 0 0 .3-1.8 1.7 1.7 0 0 0-1.5-1H3a2 2 0 1 1 0-4h.1a1.7 1.7 0 0 0 1.5-1.1 1.7 1.7 0 0 0-.3-1.8l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1a1.7 1.7 0 0 0 1.8.3H9a1.7 1.7 0 0 0 1-1.5V3a2 2 0 1 1 4 0v.1a1.7 1.7 0 0 0 1 1.5 1.7 1.7 0 0 0 1.8-.3l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1a1.7 1.7 0 0 0-.3 1.8V9a1.7 1.7 0 0 0 1.5 1H21a2 2 0 1 1 0 4h-.1a1.7 1.7 0 0 0-1.5 1z" /></>,
}

export function Icon({ name }: { name: IconName }) {
  return <svg className="nav-icon" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden>{paths[name]}</svg>
}

function Chevron({ open }: { open: boolean }) {
  return <svg className={`chev${open ? ' open' : ''}`} viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden><path d="M9 6l6 6-6 6" /></svg>
}
