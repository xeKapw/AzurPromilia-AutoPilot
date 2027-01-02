import React, { useState as use, useEffect, useRef } from 'react'
import CommunityReview, { CommunityUpload } from './CommunityReview'
import CommunityCatalog from './CommunityCatalog'
import { RouteLabels, RouteTag, routeType } from './RouteLabels'
import { createRoot } from 'react-dom/client'
import {
  RefreshCw,
  House,
  Egg,
  Package,
  LayoutGrid,
  ListOrdered,
  MapPin,
  BookMarked,
  Waypoints,
  Boxes,
  Puzzle,
  Play,
  Settings,
  Activity,
  PanelLeftClose,
  PanelLeftOpen,
  Palette,
  Sun,
  Moon,
  Search,
  Map,
  Rows3,
  Grid2X2,
  Download,
  CloudUpload,
  Heart,
  UserRound,
  Star,
  Check,
  X,
  ChevronRight,
  Plus,
  Minus,
  Maximize,
  Folder,
  Route,
  Clock3,
  ArrowDownToLine,
  Layers,
  MousePointer2,
  ArrowLeft,
  ThumbsUp,
  MessageSquare,
  BookOpen,
  Eye,
  SlidersHorizontal,
  ScanLine,
  FolderOpen,
  Copy,
  ShieldCheck,
} from 'lucide-react'
const maps = { 'sprout-valley': '新芽山谷', felis: '弗利斯城邦' }
function Atlas({ mapId, points, large = false, zoomable = large }) {
  const [zoom, setZ] = use(1),
    [pan, move] = use([0, 0]),
    drag = useRef()
  useEffect(() => {
    setZ(1)
    move([0, 0])
  }, [mapId, points])
  const paths = [points.map(([x, y]) => [x / (0.256348 * 8.192), y / (0.256348 * 8.192)])]
  const pts = paths.flat(),
    xs = pts.map((p) => p[0]),
    ys = pts.map((p) => p[1])
  const l = Math.min(...xs),
    t = Math.min(...ys),
    w = Math.max(...xs) - l,
    h = Math.max(...ys) - t
  const frame = useRef(),
    [ratio, setRatio] = use(large ? 1.5 : 2.3)
  useEffect(() => {
    const ro = new ResizeObserver(([{ contentRect: b }]) => {
      if (b.height && b.width) setRatio(b.width / b.height)
    })
    ro.observe(frame.current)
    return () => ro.disconnect()
  }, [])
  const bottom = 0
  const width = Math.min(
      1000,
      1000 * ratio,
      Math.max(w * 1.26, (h * ratio * 1.24) / (1 - bottom), large ? 150 : 127) / zoom,
    ),
    height = width / ratio
  const x = Math.max(0, Math.min(1000 - width, l + w / 2 - width / 2 + pan[0])),
    y = Math.max(0, Math.min(1000 - height, t + h / 2 - (height * (1 - bottom)) / 2 + pan[1]))
  const change = (f) => setZ((z) => Math.min(5, Math.max(0.48, z * f)))
  return (
    <div
      ref={frame}
      className={'atlas ' + (zoomable ? 'pan' : '')}
      onWheel={zoomable ? (e) => change(e.deltaY < 0 ? 1.14 : 0.88) : null}
    >
      <svg
        viewBox={[x, y, width, height].join(' ')}
        preserveAspectRatio="xMidYMid slice"
        onPointerDown={(e) => {
          if (!zoomable) return
          drag.current = [e.clientX, e.clientY, ...pan]
          e.currentTarget.setPointerCapture(e.pointerId)
        }}
        onPointerMove={(e) => {
          if (!drag.current) return
          const [a, b, u, v] = drag.current,
            f = width / e.currentTarget.clientWidth
          move([u + (a - e.clientX) * f, v + (b - e.clientY) * f])
        }}
        onPointerUp={() => (drag.current = null)}
        onPointerCancel={() => (drag.current = null)}
      >
        <image href={'./' + mapId + '.webp'} width="1000" height="1000" />
        {paths.map((ps, j) => (
          <g key={j}>
            {['#123953ba', j ? '#ffd470' : '#3cd7ff'].map((c, i) => (
              <polyline
                key={c}
                points={ps.join(' ')}
                fill="none"
                strokeLinejoin="round"
                strokeLinecap="round"
                stroke={c}
                style={{ strokeWidth: width * (large ? [0.007, 0.004] : [0.014, 0.008])[i] }}
              />
            ))}
            {ps.map(([a, b], i) => {
              const end = i === ps.length - 1,
                first = i === 0
              if (!end && !first && i % Math.ceil(ps.length / (large ? 25 : 11))) return null
              return (
                <circle
                  key={i}
                  cx={a}
                  cy={b}
                  r={width * (first || end ? (large ? 0.011 : 0.018) : large ? 0.004 : 0.007)}
                  style={{ strokeWidth: width * (large ? 0.002 : 0.004) }}
                  stroke={end || first ? 'white' : '#167bb7'}
                  fill={first ? '#23bb86' : end ? '#ff9053' : 'white'}
                />
              )
            })}
          </g>
        ))}
      </svg>
      {zoomable && (
        <div className="zoom">
          {[
            [Plus, () => change(1.3), '放大'],
            [Minus, () => change(0.77), '缩小'],
            [
              Maximize,
              () => {
                setZ(1)
                move([0, 0])
              },
              '重置视图',
            ],
          ].map(([I, fn, label]) => (
            <button className="icon-button" title={label} key={label} onClick={fn}>
              <I size={16} />
            </button>
          ))}
        </div>
      )}
    </div>
  )
}

const host = window.chrome?.webview
const packTypes = { playlist: '工作流', strategy: '策略包', visual: '识别包', map: '地图包', route: '线路包' }
const tabs = ['线路', '插件', '我的收藏', '我的发布']
const controls = ['资源管理', '评论管理', '诊断包']
const toggle = (arr, k) => (arr.includes(k) ? arr.filter((x) => x !== k) : arr.concat(k))
const btn = (label, I, fn, active = false) => (
  <button
    key={label}
    className="icon-button"
    title={label}
    aria-label={label}
    aria-pressed={active}
    onClick={fn}
  >
    <I size={16} />
  </button>
)
const date = (t) => new Date(t * 1000).toLocaleDateString('zh-CN')
const num = (n) => n.toLocaleString('zh-CN')
const meta = (a) =>
  a.pack
    ? a.type + ' · v' + a.version
    : [...new Set(a.lines.map((l) => maps[l.map]))].join(' / ') +
      ' · ' +
      a.lines.reduce((sum, line) => sum + line.count, 0) + ' 个节点'
function normalize(a) {
  const lines = a.lines || []
  return {
    ...a,
    featured: !!a.featured,
    hidden: !!a.hidden,
    lines,
    time: date(a.updated),
    folder: a.kind === 'folder',
    type: packTypes[a.pack] || [...new Set(lines.map((l) => l.type))].join(' / '),
  }
}
async function api(path, method = 'GET', data) {
  const headers = { 'X-APAP-Next': '1' }
  let body = data
  if (data !== undefined && !(data instanceof FormData)) {
    headers['Content-Type'] = 'application/json'
    body = JSON.stringify(data)
  }
  const response = await fetch(path.startsWith('/api/') ? path : '/api/next' + path, {
    method,
    headers,
    body,
    cache: 'no-store',
    signal: AbortSignal.timeout(60000),
  })
  const result = await response.json().catch(() => null)
  if (!response.ok || !result)
    throw new Error(
      typeof result?.detail === 'string'
        ? result.detail
        : response.status === 422
          ? '请检查填写的内容'
          : '工坊请求失败，请刷新后重试（' + response.status + '）',
    )
  return result
}
function Preview({ route }) {
  const points = React.useMemo(() => route.points.map((p) => [p.x, p.y]), [route])
  return <Atlas mapId={route.mapId} points={points} large />
}
function pic(a) {
  if (!a.pack) return <Atlas mapId={a.lines[0].map} points={a.preview} />
  const Icon =
    { playlist: Waypoints, strategy: SlidersHorizontal, visual: ScanLine, map: Map, route: Route }[a.pack] ||
    Puzzle
  return (
    <div className={'art c' + Object.keys(packTypes).indexOf(a.pack)}>
      <Icon size={48} />
    </div>
  )
}
function App() {
  const [preview, allowPreview] = use(false)
  const [canSubmit, setCanSubmit] = use(false)
  const [channel, setChannel] = use('routes')
  const [revision, setRevision] = use(0)
  const [submission, submitted] = use(0)
  const [destination, afterLogin] = use(null)
  const [nativeCatalog, setNativeCatalog] = use(false)
  const [pluginHost, setPluginHost] = use('')
  const [nativePicker, setNativePicker] = use(false)
  const [items, set] = use([]),
    [list, layout] = use(localStorage.hubView === 'list'),
    [tab, section] = use(0),
    [map, region] = use(''),
    [type, kind] = use('全部'),
    [foldersOnly, filterFolders] = use(false),
    [q, query] = use(''),
    [sort, order] = use(0),
    [only, feature] = use(false)
  const [user, account] = use(null),
    [busy, wait] = use(false),
    [error, fail] = use(''),
    [loading, load] = use(true),
    [register, signup] = use(false)
  const [selected, choose] = use(''),
    [modal, show] = use(''),
    [msg, notify] = use(''),
    [checked, tick] = use([]),
    [title, rename] = use(''),
    [notes, describe] = use(''),
    [comment, write] = use(''),
    [part, focus] = use(0),
    [area, manage] = use(0),
    [folder, group] = use(false),
    [target, edit] = use(null),
    [diags, status] = use([]),
    [sub, page] = use(0)
  const [adminPosts, allComments] = use([])
  const [routes, lines] = use([]),
    [posts, thread] = use([]),
    [diag, inspect] = use(null)
  const timer = useRef(),
    seq = useRef(0),
    file = useRef(),
    pack = useRef(),
    append = useRef(false),
    lock = useRef(false)
  const admin = user?.admin,
    r = items.find((a) => a.id === selected)
  function toast(s) {
    notify(s)
    clearTimeout(timer.current)
    timer.current = setTimeout(() => notify(''), 5000)
  }
  async function run(fn) {
    if (lock.current) return
    wait(true)
    lock.current = true
    try {
      await fn()
    } catch (e) {
      toast(e.message)
    } finally {
      lock.current = false
      wait(false)
    }
  }
  async function reload(center = tab === 4, zone = area, refreshPlugins = true) {
    const id = ++seq.current
    load(true)
    fail('')
    try {
      const result = await api('/resources?manage=' + center)
      if (id !== seq.current) return
      if (center && zone === 1) {
        const posts = await api('/comments')
        if (id !== seq.current) return
        allComments(posts)
      }
      if (center && zone === 2) {
        const diagnostics = await api('/api/admin/diagnostics')
        if (id !== seq.current) return
        status(diagnostics.items)
      }
      if (refreshPlugins) setRevision(n => n + 1)
      allowPreview(result.community)
      setCanSubmit(result.canSubmitPlugin)
      account(result.user)
      set(result.items.map(normalize))
      return result.user
    } catch (e) {
      if (id === seq.current) fail(e.message)
    } finally {
      if (id === seq.current) load(false)
    }
  }
  function go(i, next, zone = 0) {
    if ((i === 2 || i === 3) && !user) {
      afterLogin(i)
      show('account')
      return
    }
    const keepPlugins = (i === 2 || i === 3) && plugins
    setChannel(next ?? (i === 1 || keepPlugins ? 'plugins' : 'routes'))
    section(i)
    feature(false)
    query('')
    kind('全部')
    filterFolders(false)
    region('')
    order(i === 3 ? 2 : 0)
    show('')
    manage(zone)
    thread([])
    allComments([])
    status([])
    reload(i === 4, zone, i === tab && next == null)
  }
  function add(incoming, more) {
    if (!Array.isArray(incoming) || !incoming.length || incoming.length + (more ? routes.length : 0) > 40) {
      toast('每次可分享 1 至 40 条线路')
      return
    }
    if (
      incoming.some(
        (l) => typeof l?.name !== 'string' || !Array.isArray(l.points) || !Object.hasOwn(maps, l.mapId),
      )
    ) {
      toast('请选择 NEXT 线路 JSON')
      return
    }
    if (!more) {
      edit(null)
      rename(incoming.length === 1 ? incoming[0].name : '')
      describe('')
      group(incoming.length > 1)
    }
    const start = more ? routes.length : 0
    lines(more ? routes.concat(incoming) : incoming)
    tick([...(more ? checked : []), ...incoming.map((_, i) => start + i)])
    show('publish')
  }
  useEffect(() => {
    function receive({ data }) {
      if (data.type === 'theme') {
        const root = document.documentElement.dataset
        root.theme = data.theme
        root.palette = data.palette
        setNativeCatalog(data.pluginCatalog === true)
        setPluginHost(data.pluginHost || '0.2.11')
        setNativePicker(data.pluginPicker === true)
      }
      if (data.type === 'publish') {
        add(data.routes, append.current)
        append.current = false
      }
      if (data.type === 'result') {
        show('')
        toast(data.text)
        reload()
      }
      if (data.type === 'cancel') append.current = false
    }
    function esc(e) {
      if (e.key === 'Escape') close()
    }
    window.addEventListener('keydown', esc)
    host?.addEventListener('message', receive)
    return () => {
      window.removeEventListener('keydown', esc)
      host?.removeEventListener('message', receive)
    }
  })
  useEffect(() => {
    if (!host)
      document.documentElement.dataset.theme = matchMedia('(prefers-color-scheme: dark)').matches
        ? 'dark'
        : 'light'
    reload(false)
    host?.postMessage({ type: 'ready' })
  }, [])
  useEffect(() => {
    localStorage.hubView = list ? 'list' : 'cards'
  }, [list])
  const personal = tab === 2 || tab === 3
  const library = items.filter(a => !a.hidden && (!personal || (tab === 2 ? a.saved : a.mine)))
  const hasPacks = library.some(a => a.pack)
  const packs = (personal || tab === 1) && ((!preview && tab === 1) || (channel === 'packs' && hasPacks))
  const plugins = preview && !packs && (tab === 1 || (personal && channel === 'plugins') || (tab === 4 && area === 3))
  const source = library.filter(a => !!a.pack === packs)
  const clear = () => query('')
  function switchChannel(value) {
    setChannel(value)
    clear()
    feature(false)
    kind('全部')
    filterFolders(false)
    region('')
  }
  const matches = (a) =>
    [a.title, a.author, a.type, meta(a), a.description, ...a.lines.map((l) => l.name)]
      .join(' ')
      .toLowerCase()
      .includes(q.trim().toLowerCase())
  const shown = source
    .filter(
      (a) =>
        (!foldersOnly || a.folder) &&
        (!only || a.featured) &&
        (a.pack ? !map && (type === '全部' || type === a.type) :
          a.lines.some((l) => (!map || l.map === map) && (type === '全部' || l.type === type))) &&
        matches(a),
    )
    .sort(
      (a, b) =>
        [
          b.featured - a.featured || b.downloads - a.downloads,
          b.downloads - a.downloads,
          b.updated - a.updated,
          b.likes - a.likes,
        ][sort],
    )
  function upload(more = false) {
    append.current = more
    if (host) host.postMessage({ type: 'choose' })
    else file.current.click()
  }
  function readFiles(e, isPack) {
    const files = Array.from(e.target.files)
    e.target.value = ''
    run(async () => {
      if (!files.length) return
      if (isPack) {
        const data = new FormData()
        data.append('file', files[0])
        await api('/packs', 'POST', data)
        toast(COMMUNITY_LABELS['hub.pluginPackPublished'])
        go(1, 'packs')
        return
      }
      if (files.reduce((sum, f) => sum + f.size, 0) > 10485760) throw Error('请选择合计不超过 10 MB 的线路')
      const values = await Promise.all(files.map(async (f) => JSON.parse(await f.text())))
      add(
        values.flatMap((v) => v?.routes ?? v),
        append.current,
      )
      append.current = false
    })
  }
  function publish() {
    run(async () => {
      if (!user) {
        show('login')
        return
      }
      await api('/resources' + (target ? '/' + target.id : ''), target ? 'PUT' : 'POST', {
        title,
        description: notes,
        folder,
        routes: target?.pack ? undefined : routes.filter((_, i) => checked.includes(i)),
      })
      toast(target ? '更改已保存' : '已发布到创意工坊')
      go(tab === 4 ? 4 : 3)
      lines([])
    })
  }
  function open(a, where = 'detail', index = 0) {
    run(async () => {
      const [data, messages] = await Promise.all([
        api('/resources/' + a.id),
        where === 'detail' ? api('/comments?rid=' + a.id) : [],
      ])
      choose(a.id)
      lines(data.routes)
      tick(data.routes.map((_, i) => i))
      focus(0)
      write('')
      page(index)
      thread(messages)
      if (where === 'publish') {
        edit(a)
        rename(a.title)
        describe(a.description)
        group(a.folder)
      }
      show(where)
    })
  }
  function savePack(e, a) {
    if (host) return
    e.preventDefault()
    const url = e.currentTarget.href + '?inline=true'
    run(async () => {
      const response = await fetch(url, { cache: 'no-store', signal: AbortSignal.timeout(120000) })
      if (!response.ok || response.headers.get('content-type') !== 'application/octet-stream')
        throw Error(COMMUNITY_LABELS['hub.pluginPackError'])
      const file = await response.blob()
      const digest = await crypto.subtle.digest('SHA-256', await file.arrayBuffer())
      const hash = Array.from(new Uint8Array(digest), (v) => v.toString(16).padStart(2, '0')).join('')
      if (hash !== a.sha256) throw Error('文件校验未通过，请重新下载')
      const link = document.createElement('a')
      link.href = URL.createObjectURL(file)
      link.download = 'APAP-' + a.id + '.zip'
      link.click()
      setTimeout(() => URL.revokeObjectURL(link.href), 30000)
    })
  }
  function download(a) {
    run(async () => {
      const data = await api('/resources/' + a.id + '/download')
      if (data.routes.length !== routes.length || JSON.stringify(data.routes) !== JSON.stringify(routes))
        throw Error('线路刚刚更新，请重新打开详情')
      const chosen = data.routes.filter((_, i) => checked.includes(i))
      if (host) host.postMessage({ type: 'import', routes: chosen })
      else {
        const link = document.createElement('a')
        link.href = URL.createObjectURL(
          new Blob([JSON.stringify(chosen.length === 1 ? chosen[0] : { routes: chosen })], {
            type: 'application/json',
          }),
        )
        link.download = a.title + '.json'
        link.click()
        setTimeout(() => URL.revokeObjectURL(link.href), 30000)
        show('')
        reload()
      }
    })
  }
  function flag(a, k, active) {
    run(async () => {
      if (!user) {
        show('account')
        return
      }
      await api('/resources/' + a.id + '/flags/' + k + '?active=' + active, 'PUT', {})
      if (k === 'hidden') show('')
      await reload()
    })
  }
  function bookmark(a) {
    return (
      <button
        className={'icon-button heart ' + (a.saved ? 'saved' : '')}
        title={a.saved ? '取消收藏' : '收藏'}
        onClick={() => flag(a, 'favorite', !a.saved)}
      >
        <Heart size={17} fill={a.saved ? 'currentColor' : 'none'} />
      </button>
    )
  }
  function social(a) {
    return (
      <span className="metrics">
        <button
          disabled={!!a.hidden}
          title={a.liked ? '取消点赞' : '点赞'}
          className={a.liked ? 'lit' : ''}
          onClick={() => flag(a, 'like', !a.liked)}
        >
          <ThumbsUp size={14} />
          {a.likes}
        </button>
        <button title="查看评论" onClick={() => open(a, 'detail', 1)}>
          <MessageSquare size={14} />
          {a.comments}
        </button>
        <span title="下载量">
          <Download size={14} />
          {num(a.downloads)}
        </span>
      </span>
    )
  }
  function action(a) {
    return (
      <button className="button compact primary" disabled={!!a.hidden} onClick={() => open(a, 'import')}>
        <Download size={15} />
        {a.pack ? COMMUNITY_LABELS['hub.pluginPackDownload'] : !host ? '下载线路' : a.folder ? '批量导入' : '一键导入'}
      </button>
    )
  }
  function tools(a) {
    return (
      <div className="line">
        {admin && (
          <button className="link" onClick={() => flag(a, 'featured', !a.featured)}>
            {a.featured ? '取消推荐' : '设为推荐'}
          </button>
        )}
        <button className="link" onClick={() => open(a, 'publish')}>
          {a.folder ? '管理文件夹' : '编辑'}
        </button>
        <button
          className="link danger"
          onClick={() => {
            choose(a.id)
            show('hide')
          }}
        >
          下架
        </button>
      </div>
    )
  }
  function send() {
    run(async () => {
      if (!user) {
        show('account')
        return
      }
      await api('/resources/' + r.id + '/comments', 'POST', { body: comment })
      write('')
      thread(await api('/comments?rid=' + r.id))
      await reload()
    })
  }
  function comments(arr) {
    return arr.map((c) => (
      <div className="post" key={c.id}>
        <div className="line">
          <b>{c.author}</b>
          <small>{date(c.created)}</small>
          <div className="grow" />
          {(c.mine || admin) && (
            <button
              className="link"
              onClick={() =>
                run(async () => {
                  await api('/comments/' + c.id, 'DELETE')
                  thread(posts.filter((p) => p.id !== c.id))
                  allComments(adminPosts.filter((p) => p.id !== c.id))
                  await reload()
                })
              }
            >
              删除评论
            </button>
          )}
        </div>
        <p>{c.body}</p>
      </div>
    ))
  }

  function card(a) {
    return (
      <article
        key={a.id}
        className={'panel ' + (list ? 'row' : 'tile')}
        onClick={(e) => {
          if (!e.target.closest('button,a')) open(a)
        }}
      >
        <button className="cover" onClick={() => open(a)} aria-label={a.title + ' · ' + a.type}>
          {pic(a)}
          {!list && (a.pack ? <span className="badge"><Puzzle size={14} />{a.type}</span> : <RouteLabels item={a} />)}
        </button>
        {!list && bookmark(a)}
        <div className="copyline">
          <div className="line">
            {a.featured && (
              <span className="rec">
                <Star size={12} fill="currentColor" />
                推荐
              </span>
            )}
            <button className="heading" onClick={() => open(a)}>
              {a.title}
            </button>
          </div>
          <div className="route-meta">
            {list && <RouteLabels item={a} />}
            <small>{meta(a)}</small>
          </div>
          {!list && (
            <div className="line by">
              <small>{a.author}</small>
              <div className="grow" />
              {social(a)}
            </div>
          )}
        </div>
        {list && (
          <>
            <div className="owner">
              <b>{a.author}</b>
              <small>{a.time} 更新</small>
            </div>
            {social(a)}
            {bookmark(a)}
          </>
        )}
        <footer>
          {!list && <small>{a.time} 更新</small>}
          {action(a)}
        </footer>
      </article>
    )
  }
  const search = (
    <label className="search">
      <Search size={15} />
      <input type="search" maxLength={100} placeholder={plugins ? COMMUNITY_LABELS['hub.pluginSearch'] : '搜索名称、作者'} value={q} onChange={(e) => query(e.target.value)} />
    </label>
  )

  const pick = (
    <div className="picklist">
      {routes.map((l, i) => (
        <label key={i}>
          <input type="checkbox" checked={checked.includes(i)} onChange={() => tick(toggle(checked, i))} />
          <RouteTag type={routeType(l)} />
          <span className="grow route-name">{l.name}</span>
          <small>
            {maps[l.mapId]} · {l.points.length} 个节点
          </small>
        </label>
      ))}
    </div>
  )
  function startFolder() {
    edit(null)
    rename('')
    describe('')
    lines([])
    tick([])
    group(true)
    show('publish')
  }
  function loadArea(i) {
    manage(i)
    query('')
    reload(true, i, area === i)
  }
  function authenticate(e) {
    e.preventDefault()
    const data = Object.fromEntries(new FormData(e.currentTarget))
    run(async () => {
      await api('/api/auth/' + (register ? 'register' : 'login'), 'POST', data)
      if (!(await reload())) throw Error('未能读取账号，请检查浏览器是否允许 Cookie')
      signup(false)
      if (modal === 'account' && destination != null) {
        section(destination)
        switchChannel(plugins ? 'plugins' : 'routes')
        afterLogin(null)
      }
      if (modal !== 'pluginUpload') show(modal === 'login' ? 'publish' : '')
    })
  }
  const accountForm = user ? (
    <>
      <h2>{user.name}</h2>
      <p>{admin ? '管理员' : 'APAP 账号'}</p>
      <button
        className="button"
        onClick={() =>
          run(async () => {
            await api('/api/auth/logout', 'POST', {})
            account(null)
            set([])
            go(0)
          })
        }
      >
        退出登录
      </button>
    </>
  ) : (
    <form onSubmit={authenticate}>
      <p>沿用 APAP 账号。{modal === 'login' ? '登录后返回当前发布内容。' : ''}</p>
      {modal === 'pluginUpload' && <p>{COMMUNITY_LABELS['hub.pluginLogin']}</p>}
      <input name="username" placeholder="用户名" autoComplete="username" required maxLength={24} />
      <input
        name="password"
        type="password"
        placeholder="密码"
        required
        autoComplete={register ? 'new-password' : 'current-password'}
        minLength={6}
        maxLength={72}
      />
      {register && <input name="display_name" maxLength={28} placeholder="昵称（选填）" />}
      <button className="button primary" disabled={busy}>
        {register ? '注册并登录' : '登录'}
      </button>
      <button type="button" className="link" onClick={() => signup(!register)}>
        {register ? '使用已有账号' : '注册 APAP 账号'}
      </button>
    </form>
  )
  const close = () => {
    if (!busy) {
      afterLogin(null)
      show(modal === 'login' ? 'publish' : '')
    }
  }
  const diagnostics = '/api/admin/diagnostics/'
  const adminRows = tab !== 4 || !admin || area === 3 ? [] : area === 0
      ? items.filter(matches).map((a) => (
          <div className="adminrow" key={a.id}>
            <span className="thumb">{pic(a)}</span>
            <div className="grow">
              <button className="heading" onClick={() => open(a)}>
                {a.title}
              </button>
              <div className="route-meta">
                <RouteLabels item={a} />
                <small>{a.author}　·　{meta(a)}</small>
              </div>
            </div>
            {a.hidden ? (
              <button className="button compact" onClick={() => flag(a, 'hidden', false)}>
                恢复上架
              </button>
            ) : (
              tools(a)
            )}
          </div>
        ))
      : area === 1
        ? adminPosts
            .map((c) => {
              const a = items.find((x) => x.id === c.rid)
              return a && (matches(a) || c.body.includes(q)) ? (
                <section key={c.id}>
                  <button className="heading" onClick={() => open(a)}>
                    {a.title}
                  </button>
                  {comments([c])}
                </section>
              ) : null
            })
            .filter(Boolean)
        : diags.map((d) => (
            <div className="adminrow" key={d.id}>
              <Activity size={20} />
              <div className="grow">
                <b>{d.title || d.original_name}</b>
                <small>
                  {d.author.display_name} · {d.app_version} · {d.file_count} 个文件
                </small>
              </div>
              <select
                aria-label="处理状态"
                value={d.status}
                onChange={(e) => {
                  const value = e.target.value
                  run(async () => {
                    await api(diagnostics + d.id, 'PATCH', { status: value })
                    status(diags.map((x) => (x === d ? { ...d, status: value } : x)))
                  })
                }}
              >
                <option value="open">待处理</option>
                <option value="reviewing">处理中</option>
                <option value="resolved">已解决</option>
              </select>
              <button
                className="button compact"
                onClick={() =>
                  run(async () => {
                    inspect({ ...d, ...(await api(diagnostics + d.id + '/files')) })
                    show('diag')
                  })
                }
              >
                查看文件
              </button>
            </div>
          ))
  return (
    <>
      <input type="file" hidden ref={file} multiple accept=".json" onChange={(e) => readFiles(e, false)} />
      <input type="file" hidden ref={pack} accept=".zip" onChange={(e) => readFiles(e, true)} />
      <header className="topbar">
        {!host && <h1>创意工坊</h1>}
        <div className="tabs">
          {(admin ? [...tabs, '管理中心'] : tabs).map((s, i) => (
            <button key={s} aria-current={tab === i || undefined} disabled={busy} onClick={() => go(i)}>
              {s}
            </button>
          ))}
        </div>
        <div className="grow" />
        <button className="button compact" disabled={busy || loading} onClick={() => reload()}>
          <RefreshCw size={15} />{COMMUNITY_LABELS[loading ? 'hub.pluginRefreshing' : 'hub.pluginRefresh']}
        </button>
        <button className="acct" onClick={() => show('account')}>
          <UserRound size={16} />
          {user?.name || '登录'}
        </button>
        {(tab !== 1 || preview) && <button className="button compact primary" disabled={busy}
          onClick={() => plugins || tab === 1 ? show('pluginUpload') : upload(false)}>
          <CloudUpload size={16} />
          {COMMUNITY_LABELS[plugins || tab === 1 ? 'hub.uploadPlugin' : 'hub.uploadRoute']}
        </button>}
      </header>
      <div className="page">
        {tab === 4 && admin ? (
            <div className="bar pack-bar">
              <div className="segments">
                {(preview ? [...controls, COMMUNITY_LABELS['hub.pluginReview']] : controls).map((s, i) => (
                  <button
                    key={s}
                    disabled={busy} className={area === i ? 'on' : ''}
                    onClick={() => {
                      loadArea(i)
                    }}
                  >
                    {s}
                  </button>
                ))}
              </div>
              <div className="grow" />
              {area === 0 && (
                <button className="button compact" onClick={() => pack.current.click()}>
                  发布数据包
                </button>
              )}
              {area !== 2 && search}
            </div>
        ) : (
            <div className="bar pack-bar">
              {(personal || tab === 1 && hasPacks && preview) && <div className="segments">
                {[
                  personal && ['routes', 'hub.pluginRoutes'],
                  preview && ['plugins', 'hub.pluginTab'],
                  hasPacks && ['packs', 'hub.pluginResources'],
                ].filter(Boolean).map(([key, label]) => {
                  const on = key === (plugins ? 'plugins' : packs ? 'packs' : 'routes')
                  return <button key={key} className={on ? 'on' : ''} aria-pressed={on} disabled={busy}
                    onClick={() => switchChannel(key)}>{COMMUNITY_LABELS[label]}</button>
                })}
              </div>}
              {plugins ? <>
                {tab === 1 && !hasPacks && <strong className="line"><Puzzle size={17}/>{COMMUNITY_LABELS['hub.pluginPublic']}</strong>}
                {tab === 1 && user && <button className="button compact" disabled={busy}
                  onClick={() => go(3, 'plugins')}>{COMMUNITY_LABELS['hub.mySubmissions']}</button>}
                {tab === 1 && admin && <button className="button compact" disabled={busy}
                  onClick={() => go(4, 'plugins', 3)}>{COMMUNITY_LABELS['hub.pluginReview']}</button>}
                <div className="grow" />
                {search}
              </> : <>
              {!packs && <div className="segments">
                {['全部', '巡航', '刷闪'].map(
                  (s) => (
                    <button key={s} className={type === s ? 'on' : ''} aria-pressed={type === s} onClick={() => kind(s)}>
                      {s}
                    </button>
                  ),
                )}
              </div>}
              {!packs && <button className={'filter ' + (foldersOnly ? 'lit' : '')}
                aria-pressed={foldersOnly} title="只看文件夹，可与线路用途和地图一起筛选" onClick={() => filterFolders(!foldersOnly)}>
                <Folder size={15} />只看文件夹
              </button>}
              {tab === 3 && !packs ? (
                <button className="button compact" onClick={() => startFolder()}>
                  <Folder size={14} />
                  新建文件夹
                </button>
              ) : (
                <button
                  className={'filter ' + (only ? 'lit' : '')}
                  aria-pressed={only}
                  onClick={() => feature(!only)}
                >
                  <Star size={14} fill={only ? 'currentColor' : 'none'} />
                  推荐
                </button>
              )}
              {!packs && tab !== 3 && (
                <select aria-label="筛选地图" value={map} onChange={(e) => region(e.target.value)}>
                  <option value="">全部地图</option>
                  {Object.entries(maps).map(([k, s]) => (
                    <option key={k} value={k}>
                      {s}
                    </option>
                  ))}
                </select>
              )}
              <div className="grow" />
              {search}
              <select aria-label="排序" value={sort} onChange={(e) => order(+e.target.value)}>
                {['综合排序', '最多下载', '最近更新', '最多点赞'].map((s, i) => (
                  <option key={s} value={i}>
                    {s}
                  </option>
                ))}
              </select>
              <div className="views">
                {btn('卡片视图', Grid2X2, () => layout(false), !list)}
                {btn('列表视图', Rows3, () => layout(true), list)}
              </div>
              </>}
            </div>
        )}
        {loading && !revision ? (
              <div className="empty">正在读取资源…</div>
            ) : error ? (
              <div className="empty">
                {error}
                <button className="button" onClick={() => reload()}>
                  重试
                </button>
              </div>
            ) : !user && (personal || tab === 4) ? (
              <div className="empty"><button className="button" onClick={() => show('account')}>登录</button></div>
            ) : plugins && (tab === 3 || tab === 4) ? (
              <CommunityReview key={tab + '-' + submission} api={api} admin={tab === 4 && admin} run={run} busy={busy}
                q={q} clear={clear} revision={revision} toast={toast} />
            ) : tab === 4 ? (
              <div className="panel adminbox">{adminRows.length ? adminRows : <p>暂无内容</p>}</div>
            ) : plugins ? (
              <CommunityCatalog key={tab} api={api} host={host} nativeCatalog={nativeCatalog} pluginHost={pluginHost} saved={tab === 2}
                user={user} revision={revision} q={q} clear={clear} run={run} busy={busy} toast={toast}
                login={() => show('account')} browse={() => go(1)} />
            ) : !shown.length ? (
              <div className="empty">
                <FolderOpen size={38} />
                <h2>{source.length ? '没有符合条件的资源' : '这里还没有资源'}</h2>
                {source.length ? (
                  <button className="link" onClick={() => switchChannel(packs ? 'packs' : 'routes')}>
                    {COMMUNITY_LABELS['hub.pluginClear']}
                  </button>
                ) : tab !== 0 ? (
                  <button className="link" onClick={() => go(0)}>
                    浏览全部线路
                  </button>
                ) : (
                  <button className="link" onClick={() => upload(false)}>
                    分享第一条线路
                  </button>
                )}
              </div>
            ) : (
              <div className={list ? 'rows panel' : 'cards'} key={tab + type + map + q + list + foldersOnly}>
                {shown.map(card)}
              </div>
            )}
      </div>
      {modal && (!['detail', 'hide', 'import'].includes(modal) || r) && (
        <div
          className="shade"
          onMouseDown={(e) => {
            if (e.target === e.currentTarget) close()
          }}
        >
          <div role="dialog" aria-modal="true" className={'pop ' + modal}>
            <div className="head">
              <h2>
                {
                  {
                    detail: r?.folder ? '文件夹详情' : '资源详情',
                    publish: target ? '编辑发布内容' : folder ? '新建文件夹' : '确认发布',
                    import: r?.pack ? COMMUNITY_LABELS['hub.pluginPackDownload'] : host ? '导入到 NEXT' : '下载线路',
                    account: '工坊账号',
                    login: '登录后发布',
                    pluginUpload: COMMUNITY_LABELS['hub.uploadPlugin'],
                    hide: '下架资源',
                    diag: '诊断文件',
                  }[modal]
                }
              </h2>
              {btn('关闭', X, close)}
            </div>
            {modal === 'detail' ? (
              <>
                <div className="detailhead">
                  <div className="line">
                    <h1>{r.title}</h1>
                    <div className="grow" />
                    {social(r)}
                    {bookmark(r)}
                  </div>
                  <div className="route-meta">
                    <RouteLabels item={r} />
                    <small>{r.author}　·　{meta(r)}　·　{r.time} 更新</small>
                  </div>
                </div>
                <div className="tabs subtabs">
                  {['详情', '评论 ' + r.comments].map((s, i) => (
                    <button key={i} aria-current={sub === i || undefined} onClick={() => page(i)}>
                      {s}
                    </button>
                  ))}
                </div>
                <div className="bodyScroll" key={sub}>
                  {!sub ? (
                    <>
                      <div className="mapview">{r.pack ? pic(r) : <Preview route={routes[part]} />}</div>
                      <p>{r.description}</p>
                      {r.folder && (
                        <div className="contents">
                          {routes.map((l, i) => (
                            <button key={i} className={part === i ? 'current' : ''} onClick={() => focus(i)}>
                              <RouteTag type={routeType(l)} />
                              <span className="route-name">
                                {i + 1}　{l.name}
                              </span>
                              <small>
                                {maps[l.mapId]} · {l.points.length} 个节点
                              </small>
                            </button>
                          ))}
                        </div>
                      )}
                    </>
                  ) : (
                    <>{r.comments ? comments(posts) : <p>还没有评论，分享一下你的使用体验吧。</p>}</>
                  )}
                </div>
                {sub ? (
                  <footer>
                    <input
                      value={comment}
                      maxLength={500}
                      placeholder="写下评论"
                      onChange={(e) => write(e.target.value)}
                      onKeyDown={(e) => {
                        if (e.key === 'Enter' && !e.nativeEvent.isComposing) send()
                      }}
                    />
                    <button
                      className="button primary"
                      disabled={busy || !!r.hidden || !comment.trim()}
                      onClick={send}
                    >
                      发表评论
                    </button>
                  </footer>
                ) : (
                  <footer>
                    {r.hidden ? null : admin || r.mine ? (
                      tools(r)
                    ) : (
                      <button className="link" onClick={() => page(1)}>
                        查看评论
                      </button>
                    )}
                    <div className="grow" />
                    {action(r)}
                  </footer>
                )}
              </>
            ) : (
              <div className="fields">
                {modal === 'account' || modal === 'login' || (modal === 'pluginUpload' && !user) ? (
                  accountForm
                ) : modal === 'pluginUpload' ? (
                  canSubmit ? <CommunityUpload api={api} host={host} nativePicker={nativePicker} run={run} busy={busy} close={close} submitted={state => {
                    submitted(n => n + 1)
                    go(3, 'plugins')
                    toast(COMMUNITY_LABELS['hub.pluginState'] + ' · ' + state)
                  }} /> : <p role="alert">{COMMUNITY_LABELS['hub.pluginDenied']}</p>
                ) : modal === 'publish' ? (
                  <>
                    <label>
                      发布名称
                      <input maxLength={100} value={title} onChange={(e) => rename(e.target.value)} />
                    </label>
                    <label>
                      使用说明
                      <textarea value={notes} maxLength={1800} onChange={(e) => describe(e.target.value)} />
                    </label>
                    {!target?.pack && (
                      <>
                        <div className="line">
                          {folder || checked.length > 1 ? '文件夹' : '线路'} · 已选 {checked.length} 条
                          <div className="grow" />
                          <button className="link" onClick={() => upload(true)}>
                            添加线路
                          </button>
                        </div>
                        {routes.length > 0 && pick}
                        <p className="note">
                          <ShieldCheck size={16} />
                          公开分享所选线路与说明，不含本机队伍、排轴、日志或地图底图。
                        </p>
                      </>
                    )}
                    <button
                      className="button primary"
                      disabled={busy || !title.trim() || (!target?.pack && !checked.length)}
                      onClick={publish}
                    >
                      {!user ? '登录后发布' : target ? '保存更改' : '确认发布'}
                    </button>
                  </>
                ) : modal === 'hide' ? (
                  <>
                    <p>下架「{r.title}」后，社区将不再展示它。管理员可在资源管理中恢复。</p>
                    <button
                      className="button primary"
                      disabled={busy}
                      onClick={() => flag(r, 'hidden', true)}
                    >
                      确认下架
                    </button>
                  </>
                ) : modal === 'diag' ? (
                  <>
                    <b>{diag.original_name}</b>
                    <p>{diag.description}</p>
                    <div className="picklist">
                      {diag.files.map((f, i) => (
                        <p key={i}>{typeof f === 'string' ? f : f.path || f.name}</p>
                      ))}
                    </div>
                    <textarea
                      placeholder="管理员备注"
                      value={diag.admin_note || ''}
                      onChange={(e) => inspect({ ...diag, admin_note: e.target.value })}
                    />
                    <button
                      className="button"
                      onClick={() =>
                        run(async () => {
                          await api(diagnostics + diag.id, 'PATCH', { admin_note: diag.admin_note || '' })
                          status(diags.map((d) => (d.id === diag.id ? diag : d)))
                          toast('备注已保存')
                        })
                      }
                    >
                      保存备注
                    </button>
                    <a className="button primary" download href={diagnostics + diag.id + '/download'}>
                      下载诊断包
                    </a>
                  </>
                ) : (
                  <>
                    <h2>{r.title}</h2>
                    <div className="route-meta">
                      <RouteLabels item={r} />
                      <small>{meta(r)} · {r.author}</small>
                    </div>
                    {r.pack ? (
                      <>
                        <p>{r.description}</p>
                        <small>SHA-256　{r.sha256}</small>
                        <p>下载后在「创意工坊 → 已安装」中导入 ZIP，确认内容及兼容性后启用。</p>
                        <a
                          className="button primary"
                          href={'/api/next/resources/' + r.id + '/download'}
                          onClick={(e) => savePack(e, r)}
                          download={'APAP-' + r.id + '.zip'}
                        >
                          下载 ZIP
                        </a>
                      </>
                    ) : (
                      <>
                        {pick}
                        <p className="note">
                          {host
                            ? '下一步在客户端确认导入，同名线路保留副本。'
                            : '多条线路将合并为一个 JSON 文件。'}
                        </p>
                        <button
                          disabled={busy || !checked.length}
                          className="button primary"
                          onClick={() => download(r)}
                        >
                          {host ? '继续导入' : '下载 JSON'}
                        </button>
                      </>
                    )}
                  </>
                )}
              </div>
            )}
          </div>
        </div>
      )}
      {msg && <div role="status">{msg}</div>}
    </>
  )
}
createRoot(document.getElementById('root')).render(<App />)
