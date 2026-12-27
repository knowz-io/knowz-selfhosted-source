import { useLayoutEffect, useRef } from 'react'

interface Tab {
  key: string
  label: string
  icon?: React.ComponentType<{ size?: number }>
}

interface TabContainerProps {
  tabs: Tab[]
  activeTab: string
  onTabChange: (key: string) => void
}

export default function TabContainer({ tabs, activeTab, onTabChange }: TabContainerProps) {
  const strip = useRef<HTMLDivElement>(null)
  const selected = useRef<HTMLButtonElement>(null)

  useLayoutEffect(() => {
    const bar = strip.current
    const tab = selected.current
    if (!bar || !tab) return
    const end = tab.offsetLeft + tab.offsetWidth + 6
    if (tab.offsetLeft < bar.scrollLeft) bar.scrollLeft = Math.max(0, tab.offsetLeft - 6)
    else if (end > bar.scrollLeft + bar.clientWidth) bar.scrollLeft = end - bar.clientWidth
  }, [activeTab, tabs])

  return (
    <div ref={strip} className="sh-toolbar relative overflow-x-auto p-1.5">
      <div className="flex w-max min-w-full flex-nowrap gap-2">
      {tabs.map(({ key, label, icon: Icon }) => (
        <button
          key={key}
          ref={activeTab === key ? selected : null}
          aria-pressed={activeTab === key}
          onClick={() => onTabChange(key)}
          className={`inline-flex items-center gap-2 rounded-2xl px-4 py-2.5 text-sm font-medium transition-all duration-150 ${
            activeTab === key
              ? 'bg-card text-foreground shadow-card ring-1 ring-border/70'
              : 'text-muted-foreground hover:bg-background/70 hover:text-foreground'
          }`}
        >
          {Icon && <Icon size={16} />}
          {label}
        </button>
      ))}
      </div>
    </div>
  )
}
