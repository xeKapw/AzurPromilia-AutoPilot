import { Badge } from '@/components/ui/badge'
import { isRecordedRoute, routeKind, routeKindLabel, shortRouteId } from '@/lib/route-departure'
import type { Route } from '@/lib/types'

export { isRecordedRoute, shortRouteId }

const kindStyle: Record<ReturnType<typeof routeKind>, { tone: 'neutral' | 'warning'; className: string }> = {
  waypoint: { tone: 'neutral', className: 'border border-border/70 bg-muted/60 text-muted-foreground' },
  input_track: { tone: 'warning', className: 'border border-warning/25' },
  derived_feedback: { tone: 'warning', className: 'border border-warning/25' },
  recorded_path: { tone: 'warning', className: 'border border-warning/25' },
}

export function RecordedRouteBadge({ route }: { route?: Route | null }) {
  if (!route) return null
  const kind = routeKind(route)
  const style = kindStyle[kind]
  return <Badge tone={style.tone} className={`shrink-0 px-2 text-[11px] ${style.className}`}>{routeKindLabel[kind]}</Badge>
}

export function routeLibraryOption(route: Route, draft = false) {
  const name = route.name || route.id
  return { value: route.id, label: `${name}${draft ? '（草稿）' : ''} · ${routeKindLabel[routeKind(route)]}` }
}
