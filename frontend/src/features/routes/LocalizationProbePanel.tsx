import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { api } from '@/lib/api'
import type { LocalizationProbeStatus } from '@/lib/types'

const queryKey = ['csharp-localization-probe']
const labels: Record<LocalizationProbeStatus['phase'], string> = {
  idle: '待机',
  starting: '正在加载地图和截图组件…',
  scanning: '正在读取游戏画面',
  stopping: '正在停止…',
  stopped: '已停止',
  failed: '定位检测已结束',
}

const isActive = (state?: LocalizationProbeStatus) =>
  state?.phase === 'starting' || state?.phase === 'scanning' || state?.phase === 'stopping'

const hudLabels = { Airborne: '已识别飞行提示', NotDetected: '未识别飞行提示', UnsupportedFrame: '需要 1920×1080 游戏客户区' }

export function LocalizationProbePanel({ mapId, routeId }: { mapId: string; routeId?: string }) {
  const [cameraUp, setCameraUp] = useState(false)
  const client = useQueryClient()
  const status = useQuery({
    queryKey,
    queryFn: ({ signal }) => api.localizationProbe(signal),
    refetchInterval: query => isActive(query.state.data) ? 750 : false,
  })
  const command = useMutation({
    mutationFn: (command: { routeId: string; cameraUp: boolean } | 'stop') => command === 'stop'
      ? api.stopLocalizationProbe() : api.startLocalizationProbe(mapId, command.routeId, command.cameraUp),
    onSuccess: async (state) => {
      await client.cancelQueries({ queryKey })
      client.setQueryData(queryKey, state)
    },
    onError: () => client.invalidateQueries({ queryKey }),
  })
  const sample = status.data?.sample
  const error = command.error?.message ?? status.error?.message ?? status.data?.error

  return (
    <section className="mt-5 space-y-2 border-t pt-4" aria-label="游戏定位诊断">
      <h2 className="text-sm font-semibold">游戏定位诊断</h2>
      <p className="text-xs text-muted-foreground">让角色停在选中航线的起点附近，再开始读取画面。诊断只截图。</p>
      <label className="flex items-center gap-2 text-xs">
        <input type="checkbox" checked={isActive(status.data) ? status.data?.camera_up === true : cameraUp}
          disabled={isActive(status.data) || command.isPending} onChange={event => setCameraUp(event.target.checked)} />
        游戏小地图跟随镜头旋转
      </label>
      {isActive(status.data)
        ? <Button size="sm" variant="outline" disabled={command.isPending || status.data?.phase === 'stopping'}
          onClick={() => command.mutate('stop')}>停止检测</Button>
        : <Button size="sm" variant="outline" disabled={command.isPending || !routeId || !status.data}
          onClick={() => routeId && command.mutate({ routeId, cameraUp })}>检测游戏画面</Button>}
      {status.data && <p className="text-xs text-muted-foreground" role="status">{labels[status.data.phase]}</p>}
      {isActive(status.data) && status.data?.route_name && <p className="truncate text-xs">
        {status.data.map_name && `${status.data.map_name} · `}{status.data.route_name}
      </p>}
      {sample && (
        <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs tabular-nums">
          <dt>截图帧</dt><dd>{sample.frame_sequence} · {sample.source_age_ms.toFixed(0)} 毫秒</dd>
          <dt>角色坐标</dt><dd>{sample.x != null && sample.y != null
            ? `${sample.x.toFixed(1)}, ${sample.y.toFixed(1)}` : '未确认'}</dd>
          <dt>角色朝向</dt><dd>{sample.character_heading_degrees != null
            ? `${sample.character_heading_degrees.toFixed(1)}°` : '未确认'}</dd>
          {status.data?.camera_up && <>
            <dt>镜头朝向</dt><dd>{sample.camera_heading_degrees != null
              ? `${sample.camera_heading_degrees.toFixed(1)}°` : '未确认'}</dd>
          </>}
          <dt>飞行 HUD</dt><dd>{hudLabels[sample.flight_hud]}</dd>
        </dl>
      )}
      {error && <p className="text-xs text-destructive" role="alert">{error}</p>}
      {status.isError && <Button size="sm" variant="ghost" onClick={() => void status.refetch()}>重试读取状态</Button>}
    </section>
  )
}
