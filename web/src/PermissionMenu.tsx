import { useEffect, useId, useRef, useState } from 'react'
import { Check, ChevronDown, KeyRound, Sparkles, TriangleAlert } from 'lucide-react'
import type { Mode } from './bridge'

const modes = [
  { value: 'AskEveryTime', label: 'Manual permissions', description: "Ask when approval settings don't apply", icon: KeyRound },
  { value: 'Assisted', label: 'Assisted permissions', description: 'Evaluates risk before running tools', icon: Sparkles },
  { value: 'ApproveAll', label: 'Allow all', description: 'Runs tool calls without asking', icon: TriangleAlert },
] as const

export function PermissionMenu({ mode, disabled, onSelect }: {
  mode: Mode; disabled: boolean; onSelect: (mode: Mode) => void
}) {
  const [open, setOpen] = useState(false)
  const [availableHeight, setAvailableHeight] = useState(300)
  const root = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const items = useRef<(HTMLButtonElement | null)[]>([])
  const initialFocus = useRef(0)
  const id = useId()
  const selectedIndex = modes.findIndex(item => item.value === mode)
  const selected = modes[selectedIndex]
  const Icon = selected.icon
  if (disabled && open) setOpen(false)

  useEffect(() => {
    if (!open || disabled) return
    items.current[initialFocus.current]?.focus()
    const measure = () => setAvailableHeight(Math.max(0, (root.current?.getBoundingClientRect().top ?? 308) - 8))
    measure()
    window.addEventListener('resize', measure)
    const dismiss = (event: PointerEvent) => {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    return () => { window.removeEventListener('resize', measure); document.removeEventListener('pointerdown', dismiss) }
  }, [open, disabled])

  function close() { setOpen(false); trigger.current?.focus() }

  return <div className="permission-menu" ref={root} onKeyDown={event => {
    if (event.key === 'Escape' && open) { event.preventDefault(); event.stopPropagation(); close() }
    if (event.key === 'Tab' && open) close()
    if (!open) return
    const current = items.current.findIndex(item => item === document.activeElement)
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? modes.length - 1
      : event.key === 'ArrowDown' ? (current + 1) % modes.length
        : event.key === 'ArrowUp' ? (current - 1 + modes.length) % modes.length : null
    if (next !== null) { event.preventDefault(); items.current[next]?.focus() }
  }}>
    <button ref={trigger} type="button" className={`permission-trigger permission-${mode}`} aria-label="Permissions"
      aria-haspopup="menu" aria-expanded={open && !disabled} aria-controls={id} disabled={disabled}
      onClick={() => { initialFocus.current = selectedIndex; setOpen(!open) }}
      onKeyDown={event => {
        if (!open && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) {
          event.preventDefault(); event.stopPropagation()
          initialFocus.current = event.key === 'ArrowDown' ? 0 : modes.length - 1
          setOpen(true)
        }
      }}>
      <Icon size={14} /><span>{selected.label}</span><ChevronDown size={13} />
    </button>
    {open && !disabled && <div id={id} className="permission-menu-panel" role="menu" aria-label="Permissions" style={{ maxHeight: availableHeight }}>
      <div className="permission-menu-heading">Permissions</div>
      {modes.map(({ value, label, description, icon: ItemIcon }, index) => <button key={value} type="button"
        ref={item => { items.current[index] = item }} role="menuitemradio" aria-label={label} aria-checked={value === mode}
        aria-describedby={`${id}-${value}`} tabIndex={-1} onClick={() => {
          if (disabled) return
          close()
          if (value !== mode) onSelect(value)
        }}>
        <ItemIcon size={16} /><span className="permission-choice"><span className="permission-choice-title">{label}
          {value === 'Assisted' && <span className="permission-recommended">Recommended</span>}</span>
          <small id={`${id}-${value}`}>{description}</small></span>
        <Check size={14} className="permission-check" style={{ visibility: value === mode ? 'visible' : 'hidden' }} />
      </button>)}
      <p className="permission-menu-note">Debugger output sharing is controlled separately.</p>
    </div>}
  </div>
}
