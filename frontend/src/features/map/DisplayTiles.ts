import L from 'leaflet'
import { api } from '@/lib/api'
import type { TilesMeta } from '@/lib/types'

/** 独立底图生命周期。已显示层始终参与Leaflet原生zoom变换，新层就绪前不撤旧图。 */
export class DisplayTiles {
  private shown?: L.TileLayer
  private pending?: L.TileLayer
  private revision = ''
  private source = ''
  private retry?: ReturnType<typeof setTimeout>
  private failures = 0
  private disposed = false

  constructor(private map: L.Map, private mid: string, private bounds: L.LatLngBounds) {}

  update(meta: TilesMeta) {
    if (this.disposed) return
    if (!meta.available) {
      if (meta.state === 'changed' || meta.state === 'unavailable' ||
          (meta.fingerprint && this.source && meta.fingerprint !== this.source)) {
        clearTimeout(this.retry)
        this.pending?.off().remove()
        this.shown?.off().remove()
        this.pending = this.shown = undefined
        this.revision = ''
      }
      return
    }
    const revision = meta.display_revision ?? meta.revision ?? ''
    if (revision === this.revision) return
    clearTimeout(this.retry)
    this.failures = 0
    this.revision = revision
    this.pending?.off().remove()
    this.pending = undefined
    const source = meta.fingerprint ?? revision.split(':')[0]
    if (this.source && source !== this.source) {
      this.shown?.remove()
      this.shown = undefined
    }
    this.source = source
    this.load(meta, revision)
  }

  private load(meta: TilesMeta, revision: string) {
    const layer = L.tileLayer(api.tileUrl(this.mid, revision), {
      tileSize: 512,
      minNativeZoom: meta.min_z ?? 0,
      maxNativeZoom: meta.max_z ?? 0,
      bounds: this.bounds,
      noWrap: true,
      // 一圈保留而非四圈，航行跨区时内存与请求数有界。
      keepBuffer: 1,
      updateWhenIdle: true,
      updateWhenZooming: false,
      pane: 'baseImagePane',
    })
    this.pending = layer
    let failed = false
    layer.on('tileerror', () => { failed = true })
    layer.once('load', () => {
      if (this.pending !== layer) return
      if (failed) {
        layer.off().remove()
        // 首次瞬断也可恢复；每revision最多两次重试，不随React render无限请求。
        if (++this.failures <= 2) this.retry = setTimeout(() => {
          if (!this.disposed && this.revision === revision) this.load(meta, revision)
        }, 750 * this.failures)
      } else {
        this.shown?.off().remove()
        this.shown = layer
      }
      this.pending = undefined
    })
    layer.addTo(this.map)
  }

  remove() {
    this.disposed = true
    clearTimeout(this.retry)
    this.pending?.off().remove()
    this.shown?.off().remove()
    this.pending = this.shown = undefined
  }
}
