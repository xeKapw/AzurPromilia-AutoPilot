import type { CSSProperties, ReactNode } from 'react'
import { Compass, Crosshair } from 'lucide-react'
import { useGeometry } from '@/lib/queries'
import { useUi } from '@/stores/ui'
import { coordinateLabel } from './coordinate-guides'
import { landmarkPalette, type LandmarkKind } from './landmarks'

function LandmarkSample({ kind, color }: { kind: LandmarkKind; color?: string }) {
  const palette = landmarkPalette(kind, color)
  const style = Object.fromEntries(
    Object.entries(palette).map(([key, value]) => ['--landmark-' + key, value]),
  ) as CSSProperties
  return (
    <span aria-hidden="true" className="map-landmark-symbol" style={style}>
      <span className="map-landmark-white">
        <span className="map-landmark-core" />
      </span>
    </span>
  )
}
function LegendRow({ sample, title, children }: { sample: ReactNode; title: string; children: ReactNode }) {
  return (
    <div className="flex gap-3 py-2">
      <span className="mt-0.5 grid h-6 w-8 shrink-0 place-items-center" aria-hidden="true">
        {sample}
      </span>
      <div className="min-w-0">
        <h4 className="text-xs font-medium">{title}</h4>
        <p className="mt-1 text-[11px] leading-relaxed text-muted-foreground">{children}</p>
      </div>
    </div>
  )
}
export function MapLegend({ colors, rainbow }: { colors: Record<string, string>; rainbow: string[] }) {
  const mid = useUi((state) => state.mapId)
  const geometry = useGeometry(mid)
  const size = geometry.data?.world_size
  const line = (color: string, dashed = false) => (
    <span
      className="block w-7 border-t-2"
      style={{ borderColor: color, borderTopStyle: dashed ? 'dashed' : 'solid' }}
    />
  )
  return (
    <div className="px-2.5 pb-2">
      <h3 className="mt-3 text-xs font-semibold">坐标参考</h3>
      <p className="mt-2 text-xs leading-relaxed text-muted-foreground">
        世界原点在底图中心，X向右、Y向上。网格随缩放调整间距，标注是世界坐标单位，不是米；原点不代表当前定位或玩家位置。
      </p>
      {size && (
        <p className="mt-2 font-mono text-[11px] tabular-nums">
          X：{coordinateLabel(-size[0] / 2)} ～ {coordinateLabel(size[0] / 2)}
          <br />
          Y：{coordinateLabel(-size[1] / 2)} ～ {coordinateLabel(size[1] / 2)}
        </p>
      )}
      <p className="mt-2 text-[11px] leading-relaxed text-muted-foreground">
        以上为底图完整范围，不是可通行边界；网格不参与路线规划或访问判定。
      </p>
      <div className="mt-3 divide-y border-t">
        <LegendRow title="世界原点" sample={<Crosshair className="size-5 text-muted-foreground" />}>
          十字和0,0文字仅作坐标参考，可与网格分别开关。
        </LegendRow>
        <LegendRow title="传送点目录" sample={<LandmarkSample kind="teleport" color={colors.tp} />}>
          蓝圈、白环、蓝芯、深色边。单击或键盘Enter查看目录详情，不是实测落点。
        </LegendRow>
        <LegendRow title="Boss目录" sample={<LandmarkSample kind="boss" />}>
          红圈、白环、红芯、深色边。表示地图目录中的Boss位置，不表示发现了当前Boss。
        </LegendRow>
        <LegendRow title="TP缓存与方向" sample={<Compass className="size-5 text-muted-foreground" />}>
          独立诊断层有合格来源才画缓存落点/方向；不把目录点当实测，也不声称TP永远固定。
        </LegendRow>
        <LegendRow
          title="计划与陆行段"
          sample={
            <span className="grid gap-1.5">
              {line(colors.planned ?? '#63b6ff')}
              {line(colors.planned ?? '#63b6ff', true)}
            </span>
          }
        >
          蓝色实线为飞行到达段，虚线为陆行到达段。计划不等于已执行。
        </LegendRow>
        <LegendRow
          title="估计轨迹与实测点"
          sample={
            <span className="grid gap-1.5">
              {line(colors.estimated ?? '#ff5964')}
              <span className="mx-auto size-1.5 rounded-full" style={{ background: '#4bd2ac' }} />
            </span>
          }
        >
          红线只连接连续估计段，绿色实测点独立显示，不连成完整飞行轨迹。
        </LegendRow>
        <LegendRow
          title="覆盖与边界"
          sample={
            <span
              className="h-4 w-7 rounded-sm border"
              style={{ borderColor: colors.bounds, background: colors.coverage, opacity: 0.5 }}
            />
          }
        >
          覆盖仅为几何示意，不能保证实测访问或地形通行；历史半径缺失时不画历史覆盖带。
        </LegendRow>
        <LegendRow
          title="发现与奇波蛋"
          sample={
            <span
              className="map-discovery"
              style={{
                borderColor: colors.sightings,
                boxShadow: rainbow
                  .slice(0, 3)
                  .map((c, i) => `0 0 0 ${i + 1}px ${c}`)
                  .join(','),
              }}
            >
              !
            </span>
          }
        >
          彩虹为本周期发现，虚线为疑似，灰色为历史；白金蛋框为长期记录。组数不等于个体数。
        </LegendRow>
        <LegendRow title="栖息地与按需头像"
          sample={<span className="size-2 rounded-full" style={{ background: colors.spawns }} />}>
          默认圆点；在图层中搜索勾选奇波，才将对应点换为头像。点详情列出所有候选物种和来源概率；同时最多3只不等于最多3种候选。
        </LegendRow>
        <LegendRow title="蛋与特殊奇波发现"
          sample={<span className="text-lg">◇</span>}>
          检测且可定位后显示本地蛋/特殊奇波图标；特殊奇波唯一绑定栖息地时替换原圆点或头像。蛋巢穴目录默认不画点，可在发现面板查询；未知位置不画在玩家位置。
        </LegendRow>
      </div>
      <p className="mt-3 border-t pt-3 text-[11px] leading-relaxed text-muted-foreground">
        滚轮缩放、拖动平移。航线编辑须显式开启；浏览点位不会自动改写航线。名称密集时自动收起冲突项，选中点优先；完整名称仍可悬停点位或搜索查看。
      </p>
    </div>
  )
}
