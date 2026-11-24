import { Badge } from '@/components/ui/badge'
import { routeKind, routeKindLabel } from '@/lib/route-departure'
import type { Route } from '@/lib/types'

export function RecordedRouteBadge({ route }: { route?: Route | null }) {
  return route ? <Badge className="shrink-0 px-2 text-[11px]">{routeKindLabel[routeKind(route)]}</Badge> : null
}

export function routeLibraryOption(route: Route, draft = false) {
  const name = route.name || route.id
  return { value: route.id, label: `${name}${draft ? '（草稿）' : ''} · ${routeKindLabel[routeKind(route)]}` }
}
