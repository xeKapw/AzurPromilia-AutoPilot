import type { Args, CommunityKey, CommunityList, CommunityPanel, CommunityRequest, Outcome } from './communityModel'
export type Point = { x: number; y: number; z?: number | null }
export type FlightBand = { start: number; end: number; heights: number[]; floor: number; under?: boolean }
/** Last accepted world measurement; milliseconds on the capture clock, metres and degrees north-clockwise. */
export type SpatialFix = Readonly<{
  mapId: string; capturedMs: number; position: Readonly<Pick<Point, 'x' | 'y'>>
  headingDeg?: number | null; cameraDeg?: number | null; mounted: boolean; flying: boolean
  horizontalSpeed?: number | null; courseDeg?: number | null; isMoving?: boolean | null
  panelSpeed?: number | null; panelCapturedMs?: number | null
  groundZ?: number | null; z?: number | null; verticalSpeed?: number | null; heightAboveGround?: number | null
  deltaZ?: number | null; altitudeMode?: 'fast' | 'precise' | 'timed' | null
}>
export type TrackPoint = Point & { pulse?: boolean; scanMeters?: number }
export type PointKind = 'stop' | 'pass' | 'interact' | 'takeoff' | 'land'
export type VerticalTarget = { tolerance: number } & (
  { z: number; aboveGround?: never } | { aboveGround: number; z?: never }
)
export type FarmAction = { kind: 'takeoff' | 'land' | 'mount' | 'dismount' | 'ascend' | 'descend'
  seconds?: number; mode?: 'smooth' | 'stop'; holdMeters?: number }
export type FarmStep = { kind: string; seconds?: number; mode?: 'smooth' | 'stop'; automatic?: boolean; holdMeters?: number }
export type Waypoint = Point & {
  pointId?: string
  v92Options?: Record<string, unknown>
  actions?: FarmAction[]
  dwellSeconds?: number | null
  stationaryAltitude?: boolean
  calibrateGround?: boolean
  vertical?: VerticalTarget | null
  station?: {
    seconds:number; soft:number; mode?:string; inner?:Point[]; sweep?:Point[]; laps?:number
    bossCampKills?:number; bossRespawnS?:number; bossDailyLimit?:number
    search?: 'sweep' | 'rotate'; combat?: 'normal' | 's'; closedSweep?: boolean; lockYawDeg?: number
  } | null
  kind: PointKind
  radius: number
  layer: number
  travel: 'ground' | 'air'
  directGround?: boolean
  interaction: string
  teleport?: Point | null
  bossName?: string | null
  bossLocale?: string | null
  height?: number | null
  /** The world height a point was recorded at, for tasks that climb and descend by the difference. */
  altitude?: number | null
  holdTarget?: VerticalTarget | null
  holdMeters?: number | null
  autoHold?: boolean
  autoPass?: boolean
  altitudeSeconds?: number
  altitudeMode?: 'stop' | 'smooth'
}
export type RoutePurpose = 'patrol' | 'farm_shiny' | 'farm_mixed'
export type Route = {
  farmVersion?: 1
  farmOrigin?: string
  v92Profile?: Record<string, unknown>
  defaults?: { aboveGround: number; radius: number; tolerance: number } | null
  purpose?: RoutePurpose
  sourceId?: string | null
  flightReference?: 900 | null
  spatialVersion?: 1 | null
  id: string
  baseHash?: string
  name: string
  mapId: string
  mapVersion: string
  revision: number
  points: Waypoint[]
  fences: Point[][]
  roads: Point[][]
  loop: boolean
  flight?: boolean
  previewOnly?: boolean
  farmOptions?: { smart: boolean; axis?: string[]; delay: number; deathRetryCount: number; rounds: number; rotation?: Record<string, unknown>
    patrolLanding?: boolean; shinyAxis?: boolean; minimapScore?: number; requireWorld?: boolean; pauseOnFind?: boolean }
}
export type ConvertedLine = {
  name: string; mapId: string; folder: string; farm: boolean; notes: string[]
  route?: Route; approach?: Route; error?: string
  issue?: string; choices?: { label: string; distance: number; start: Waypoint }[]
}
export type ConversionSummary = { action: 'preview' | 'save'; succeeded: number; failed: number; skipped: number }
export type PatrolDuration = { durationMs: number; samples: number }
export type PartySlots = { pull?: number; entry?: number; main?: number }
export type Summary = Pick<Route, 'id' | 'name' | 'mapId' | 'mapVersion' | 'revision' | 'spatialVersion'> & {
  bossStart?: Waypoint
  farmStations?: boolean
  hasRouteAxis?: boolean
  lineParty?: PartySlots
  source: 'local' | 'builtin' | 'workshop'
  pointCount: number
  flight: boolean
  previewOnly: boolean
  previewReason?: string | null
  manualStart: boolean
  /** What the line is for. A line that states none is an ordinary line; lines of the farm batch are kept apart. */
  purpose?: RoutePurpose
}
export type Atlas = {
  unitsPerMeter?: number
  id: string
  version: string
  revision: string
  width: number
  height: number
  metersPerPixel: number
  hasImage: boolean
  standardBounds: boolean
}
export type Plan = {
  heightIssue?: number | null
  steps?: FarmStep[][]
  circuits?: Plan['legs'] | null
  legs: { from: number; to: number; path: Point[]; gap: boolean; circuit?: boolean; layer: number; travel: string }[]
  distance: number
}
export type Channel = 'sendInput' | 'postMessage'
export type DeviceOptions = {
  windowId: number
  processName: string
  capture: 'auto' | 'wgc' | 'dxgi' | 'gdi' | 'printWindow'
  input: Record<'keyboard' | 'click' | 'drag' | 'scroll' | 'turn', Channel>
  stopKey: string
}
export type CloudSettings = { enabled: boolean; profileDirectory: string; delayCompensation: boolean }
export type CloudStatus = {
  enabled: boolean
  connected: boolean
  ready: boolean
  captureId: number
  fps: number
  phase: string
  phaseKey: string
  waitKey?: string
  profile: string
}
export type OcrEngine = 'windows' | 'hybrid' | 'onnx'
export type Settings = {
  device: DeviceOptions
  gameLocale: string
  uiLocale: string
  ocrEngine: OcrEngine
  bindings: Record<string, string>
  developer: boolean
  autoStartGame: boolean
  autoRestart: boolean
  restartFrozenGame: boolean
  gameExe: string
  launcherExe: string
  sessionClean: boolean
  normalizeSessionPriority: boolean
  sessionPads?: boolean
  dailyChestsCaptureViews?: boolean
  catalogUrl: string
  turnPixelsPerDegree: number
  miniPixelsPerMeter: number
  moveMetersPerSecond: number
  showPreview: boolean
  maskUid: boolean
  autoElevate: boolean
  excludeFirstCore: boolean
  gamePriority: 'original' | 'idle' | 'belowNormal' | 'normal' | 'aboveNormal' | 'high'
  routeRetries: number
  reviewMeters: number
  patrolDenoise: boolean
  childPatrolDenoise: boolean
  patrolRetentionDays: number
  calibrateFlight: boolean
  travelSprint: boolean
  rejoinFlight: boolean
  switchParty: boolean
  switchSeconds: number
  partyKeys: string
  cloud?: CloudSettings | null
}
export type FarmAxis = Pick<NonNullable<Route['farmOptions']>, 'smart' | 'delay' | 'axis' | 'rotation'>
export type FarmOverrides = Partial<Omit<NonNullable<Route['farmOptions']>, 'rounds'>> & {
  bossAxis?: FarmAxis; preferRouteAxis?: boolean
  findAction?: 'off' | 'skip' | 'pause'
  fullSearch?: boolean; verifyTeam?: boolean; ignoreErrors?: boolean
  scan?: boolean; refreshSeconds?: number; bossVisit?: string; stationSeconds?: number
}
export type ProductionOrder = { recipe: number; quantity: number; high?: boolean }
export type HomeModule = 'seed' | 'craft' | 'cook' | 'smelt' | 'mill' | 'hatch' | 'textile'
export type HomeOptions = {
  seed?: { buy: boolean; add: boolean; high: boolean; intervalMinutes: number }
  modules: HomeModule[]; harvest: boolean; repeat: boolean; repeatModules?: HomeModule[]
  craft: ProductionOrder[]; cook: ProductionOrder[]; smelt: ProductionOrder[]; textile: ProductionOrder[]
}
export type Job = {
  community?: { source: 'local' | 'hub'; id: string; version: string; digest: string; plan: string; grant: string }
  home?: HomeOptions
  sourcePack?: Version
  farmSettings?: FarmOverrides
  smart?: boolean; soft?: number; collect?: boolean; fightSeconds?: number; axis?: string[]; delay?: number; cooldown?: number; dwell?: number
  deathRetryCount?: number
  targets?: string[]
  plugin: 'egg' | 'farm_shiny' | 'farm' | 'patrol' | 'rewards' | 'home' | 'mill' | 'hatch' | 'harvest' | 'smelt' | 'daily-chests' | 'worldLevel'
  orders?: { recipe: number; quantity: number }[]
  recipe?: number
  recipes?: number[]
  preferHighQuality?: boolean
  millUntilEmpty?: boolean
  loop?: boolean
  rescan?: boolean
  autoVisit?: boolean
  intervalSec?: number
  quantity?: number
  /** The lines of a task that runs several: the farm batch names the lines of its batch. */
  lines?: string[]
  farmMap?: string
  party?: PartySlots
  routeId: string
  rounds: number
  resume: boolean
  category: string
}
export type EggNest = { id: string; name: string; at: Point; z: number; suspect: boolean }
export type EggPhoto = { image?: string; eggName?: string }
export type EggPreview = {
  mapId: string; day: string; profile: string; sites: EggNest[]; taken: { id: string; at: Point; manual: boolean }[]
  todayCount: number; retryIds: string[]; unsaved: boolean; saving: boolean
  stops: { id: string; seconds: number; narrow: boolean; sideEntry: boolean; connect: boolean; path: Point[]; walk?: Point[] | null }[]
  history: { today: boolean; result: {
    time: string; name: string; id: string; reason: string; error?: number; evidence?: string; eggName?: string
    attempts: number; attemptId?: number | null; interactions?: number | null
  } }[]
}
export type ChestView = { direction: number; estimated: boolean; url?: string | null }
export type DailyChestMarker = Point & { id: string; done: boolean; record?: {
  status: 'Empty' | 'CollectedNormal' | 'CollectedMimic' | 'Review' | 'Cancelled'
  unopened?: boolean
  attempts: number; elapsedSeconds: number; recordedAtUtc: string
  views?: ChestView[] | null
} | null }
export type DailyChestSegment = {
  id: string; title: string; mapId: string; chestCount: number; waypointCount: number
  distanceMeters: number; isCave: boolean; status: 'pending' | 'done' | 'failed'; points: Point[]; chests: DailyChestMarker[]
}
export type DailyChestsPlan = { mapId: string; configured: boolean; cycleDate: string; segments: DailyChestSegment[] }

/// Something recorded on a line of the farm batch: a special kibo found on it, or a spot on it that was cleared.
export type LineEvent = {
  id: number
  time: string
  scope: string
  line: string
  kind: string
  note: string
  position?: Point | null
  image: string
  state: '' | 'caught' | 'false' | 'expired'
}
export type Plugin = { outputs?: { key: string; type: string }[]; id: string; nameKey: string; version: string }
export type ExploreOptions = { locate: boolean; scan: boolean; rotate: boolean; radius?: number }
export type CombatDisplay = { enabled: boolean; regions: boolean; names: boolean; unpaired: boolean }
export type SusuRoute = {
  id: string; mapId: string; kind: 'all' | 'chest' | 'egg' | 'eggThief'; area: string
  legs: (Point & { number: number; exit?: Point; branches?: Point[]; name?: string })[][]; colors: string[]; segmentStarts?: number[]
}
export type SusuCatalog = { updated: string; routes: SusuRoute[]; version?: number }
export type SusuSegmentSelection = { routeId: string; segment: number }
export type OverlayOptions = {
  susuSegments?: SusuSegmentSelection[]
  isSusuProfile?: boolean
  toggleKey: string; captureKey: string; cycleTargetKey: string; targetMode: 'special' | 'egg' | 'both' | 'custom' | 'none'
  customTargets?: string[]
  customMini?: boolean
  customLarge?: boolean
  combat?: CombatDisplay | null
  miniLayers?: string[]; largeLayers?: string[]; speciesSlots?: string[]; showAllSpecies: boolean; hideCollected?: boolean
  planned: boolean; trail: boolean; largeSpecial?: boolean; largeEgg?: boolean; trackedLayers?: string[]
  enabled: boolean; mini: boolean; large: boolean; locked: boolean; special: boolean; egg: boolean
  size: number; range: number; opacity: number; icon: number
}
export type LogLine = { time: string; key: string; detail: string; level?: 'error' | 'warning'; hint?: string }
export type Snapshot = {
  snapshotSequence?: number
  communityRun?: { runId?: string; digest: string; entry: string; ids: string[]; history?: import('./communityModel').ChestVisit[]; lines?: import('./communityModel').RoutePoint[] } | null
  farmRecording?: { samples: number; stations: number; flights: number; confirmed: number; relocks: number; missed: number } | null
  cloudDelay?: { networkMs?: number | null; feedbackMs?: number | null; tracking: boolean; active: boolean; confidence?: number; eligible?: number; participated?: number; checks?: number; adjustments?: number; motionPercent?: number } | null
  displaySize?: import('./gameDisplay').GameDisplaySize | null
  childLetterbox?: boolean
  activeLine?: string
  discoveryRevision?: number
  takenNests?: Record<string, string[]>
  chestRevision?: number
  retentionRevision?: number
  overlayOptions?: OverlayOptions
  susuOverlayEnabled?: boolean | null
  susuCount?: number
  wiki?: { version: string; updated: string; count: number; done: number }
  overlayStatus?: string
  uidOverlayFailed?: boolean
  screenshot?: { sequence: number; file?: string; error?: string }
  feedbackMark?: { sequence: number; file?: string | null; complete: boolean; reason?: string | null }
  screenshotKeyReady?: boolean
  learnedTurn?: number
  flightSpeed?: number | null
  explore?: ExploreOptions
  coverage?: Point[]
  workflow?: import('./workflowPlan').FlowProgress | null
  stoppedFlow?: import('./workflowPlan').FlowProgress | null
  homeVisits?: { module: HomeModule; number: number; at: string; estimated: boolean }[]
  seedBought: boolean
  seedPartial: boolean
  seedAdded: string | null
  homeBuildings?: { kind: string; number: number }[]
  codexActive?: boolean
  hatchVisit?: string | null
  nests?: { number: number; seconds: number[]; ends?: string | null; visit: string }[]
  /** Spots the farm batch cleared lately, with their age, for the rings that show when the mobs are due back. */
  cleared?: (Point & { mapId: string; remainingMs: number; kills?: number; limit?: number })[]
  mapId?: string
  runId: number
  state: 'idle' | 'running' | 'paused' | 'stopped' | 'done' | 'failed'
  plugin: string
  routeId: string
  routeName: string
  goalIndex: number
  goalCount: number
  completedActions?: number
  millProgress?: { recipe?: number | null; completed: number; total: number; occupied: number }
  remainingSeconds?: number
  round: number
  rounds: number
  queue: Job[]
  status: string
  page: string
  pageCurrent?: boolean
  overlay: string
  frameAgeMs: number
  device: {
    windowId: number
    capture: string
    state: string
    width: number
    height: number
    foreground: boolean
    hotkeyReady: boolean
    fps: number
    inputErrors: number
    heldCount: number
    captureId?: number
    content?: { x: number; y: number; width: number; height: number } | null
  }
  spatial?: SpatialFix | null
  heightObservation?: {
    model: 'chest' | 'timed' | 'fast' | 'precise' | 'flight'; atMs: number; stage?: string | null
    z?: number | null; targetZ?: number | null; groundZ?: number | null; deltaZ?: number | null
    verticalSpeed?: number | null; effectivePanel?: number | null; measuredZ?: number | null
    agl?: number | null; remaining?: number | null
    actionStartZ?: number | null; actionEndZ?: number | null; actionMs: number
    speedSource?: 'reference' | 'estimate' | 'fixedLift' | null
  } | null
  pose?: Point | null
  poseMs: number
  mounted: boolean
  flying: boolean
  headingDeg?: number | null
  cameraDeg?: number | null
  cameraSource?: 'atlas' | 'mouse' | 'arrow' | 'raw' | 'motion' | 'lost' | null
  confidence: number
  measured: TrackPoint[]
  measuredCount: number
  prediction: Point[]
  rejoinHeight?: number | null
  rejoinAreas?: Point[] | null
  rejoin: Point[]
  target?: Point | null
  logs: LogLine[]
  logIssues: LogLine[]
  logSession: LogLine[]
  logFocus?: LogLine
  preview?: string | null
}
// 子任务结束会回到较小的父任务 runId。仅旧版后端缺少生成序号时沿用原判断。
type SnapshotOrder = Pick<Snapshot, 'snapshotSequence' | 'runId'>
export function acceptsSnapshot(last: SnapshotOrder | undefined, next: SnapshotOrder) {
  const sequence = next.snapshotSequence
  if (sequence === undefined)
    return last?.snapshotSequence === undefined && (!last || next.runId === 0 || next.runId >= last.runId)
  return Number.isSafeInteger(sequence) && sequence >= 0 &&
    (last?.snapshotSequence === undefined || sequence > last.snapshotSequence)
}

export type Cycles = Record<string, 'reward.received' | 'reward.none'>
export type Home = {
  sessionChild?: boolean
  sessionLogin?: boolean
  cycles: Cycles
  settings: Settings
  atlas: Atlas
  atlases: Atlas[]
  preferredRoute?: string
  routes: Summary[]
  plugins: Plugin[]
  snapshot: Snapshot
  version: string
  releaseTag?: string
  awaitingStartup?: boolean
  dataRoot: string
  canInstallUpdate: boolean
}
export type WindowItem = {
  windowId: number
  title: string
  processName: string
  width: number
  height: number
}
export type HistoryGroup = 'patrol' | 'farm' | 'other'
export type PlannedJob = { index: number; name: string; routeId: string; mapId: string; rounds: number }
export type Attempt = { index: number; round: number; retry: number; run: HistoryRow }
export type Batch = { id: number; time: string; closed: number; legacy: boolean; jobs: PlannedJob[]; attempts: Attempt[] }
export type SavedPlan = { route: Route; plan: Plan }
export type HistoryRow = {
  completedActions?: number
  reason?: string
  id: number
  routeId?: string
  mapId?: string
  time: string
  plugin: string
  routeName: string
  status: string
  goalIndex: number
  goalCount: number
  durationMs: number
}
export type HabitatMatch = {
  habitat?: (Point & { id: string; label: string; distance: number }) | null
  association?: 'matched' | 'ambiguous' | 'occupied' | 'far' | 'unavailable' | 'unverified' | 'boss' | null
}
export type ReviewState = '' | 'falsePositive' | 'caught'
export type Discovery = HabitatMatch & {
  sceneImage?: string | null
  previewKind?: 'discovery.egg' | 'discovery.special' | null
  previewPosition?: Point | null
  farm?: boolean
  encounter?: boolean
  unlocated?: boolean
  review?: ReviewState
  eggThief?: boolean
  eggNestId?: string
  eggTakenAt?: string
  id: number
  time: string
  kind: string
  position: Point
  mapId: string
  source: string
  detail: string
  counts?: { key: string; mini: number; world: number; reviewed: boolean }
}
export type Work = {
  id: string
  version: string
  title: string
  author: string
  type: string
  locale: string
  mapId: string
  hash: string
  source: string
  installed: string[]
  active: string
  blocked: string[]
  available: boolean
  remoteVersion: string
  remoteHash: string
  remoteType: string
  description: string
}
export type ArchiveFilter = {
  from: string | null; to: string | null; map: string; plugin: string; unassigned: boolean
  page: number; kind: string; state: string; farmGroup: string; farmPage: number
}
export type FarmTotals = {
  activeMs: number; searches: number; found: number; dry: number; clears: number; bossKills: number
  legacyBossKills: number; interrupted: number; unobserved: number
  clearsPerHour?: number; searchesPerHour?: number; bossPerHour?: number
}
export type FarmGroup = {
  key: string; name: string; map: string; position?: Point; layer: number; version?: string; totals: FarmTotals
}
export type FarmReport = {
  total: FarmTotals; lines: FarmGroup[]; stations: FarmGroup[]; legacyRuns: number; earlierClears: number
  timeline: PageResult<{
    time: string; map: string; line: string; site?: string; position?: Point; mode?: string; result: string
    activeMs: number; durationMs: number; cooldownMs: number; interval?: number; discovery?: Discovery
  }>
}
export type ExplorationTotals = {
  specials: number; eggs: number; caught: number; missed: number; pending: number
  manual: number; attempts: number; duration: number; missingDuration: number
}
export type ExplorationReport = {
  farm: FarmReport
  name: string; names: string[]; today: string; earliest?: string; updated: string; retained: number
  total: ExplorationTotals
  maps: { map: string; totals: ExplorationTotals }[]
  days: { day: string; totals: ExplorationTotals }[]
  routes: {
    plugin: string; map: string; route: string; label: string; version: string; legacy: boolean
    attempts: number; settled: number; firstDone: number; done: number; failed: number; partial: number
    stopped: number; unavailable: number; interrupted: number; running: number
    median?: number; p90?: number; failureMs: number; timed: number; scans: number; scansPerHour?: number
    days: { day: string; runs: number }[]
  }[]
  finds: PageResult<{ discovery: Discovery; state: string; timestamp: number; searches?: number }>
  findDays: { day: string; specials: number; eggs: number; manual: number }[]
  scans: {
    activeMs: number; flightMeters: number; frames: number; specialSites: number; eggSites: number
    hits: number; unmatched: number; skipped: number; since?: string
  }
}
type PageQuery = { page: number; size: number }
export type PageResult<T> = { total: number; items: T[] }
export type TrackPage = { points: TrackPoint[]; before?: number | null }
type Calibration = Pick<Atlas, 'version' | 'metersPerPixel'>
type ById = { id: string }
type Version = ById & { version: string }
export type WorkflowResult = 'ok' | 'memoryOnly' | 'failed' | 'wf.badFile' | 'wf.tooLarge' | 'storage.io' | 'wf.missingRoutes' | 'wf.exportSimple' | 'pack.routeUnavailable'
type EggImageScope = 'eggImages' | 'eggJaImages'
type StorageTool = { japanese: boolean; pack: string; tool: string }
type StorageQuery =
  | { scope: 'allPatrol'; days: 0 }
  | { scope: 'history' | 'images' | 'legacy' | 'logs' | 'exports' | 'shots' | 'cache' | EggImageScope; days: number }
  | (StorageTool & { source?: 'builtin' | 'workshop'; scope: 'toolCache'; days: number })

export type CursorItem = { id: string; no: string; name: string; variants: string[] }
export type UpdateProxy = { mode: 'system' | 'direct' | 'http' | 'socks5'; port: number }
export interface UpdateStatus {
  proxy: UpdateProxy
  state: 'idle' | 'checking' | 'current' | 'available' | 'downloading' | 'ready' | 'installing'
  allowPreview: boolean
  autoCheck: boolean
  release?: { version: string; published: string; notes: string; size: number; preview: boolean; tag: string }
  sources?: string[]
  source?: string
  latencyMs?: number
  bytesPerSecond?: number
  switches?: number
  bytes: number
}

export type SessionCheck = {
  ready: boolean
  canRepair: boolean
  canRestore: boolean
  items: { key: string; ok: boolean; detail?: string | null; experimental?: boolean; reason?: string | null }[]
  error?: string | null
  warning?: string | null
}

export type GameVolume = { level: number; muted: boolean }
export type MouseStatus = { captured: boolean; reason?: string | null; windowCursor?: boolean }
export type SessionAction = 'take' | 'release' | 'resume' | 'launch'

export function sessionControlAction(input: 'toggle' | 'release', interactive: boolean,
  pending: SessionAction | null, starting: boolean) {
  if (pending === 'release' || pending === 'resume') return
  if (interactive || pending === 'take') return input === 'release' ? 'released' : 'release'
  if (input === 'toggle' && !pending && !starting) return 'take'
}

export function sessionMouseHint(state?: MouseStatus) {
  if (!state) return 'mouse.sync'
  if (state.reason) return state.reason
  if (!state.captured) return 'mouse.waitGame'
  return state.windowCursor ? 'session.windowActive' : 'session.viewActive'
}

export interface CodexEntry {
  id: string
  name: string
  image: string
  isVariant: boolean
  element: string
  race: string
  stage: string
  owned: boolean
  skillCount: number
  skillGoal: number
  reached: boolean
  starBondRemaining: number
  needsStarBond: boolean
}

export interface CodexState {
  entries: CodexEntry[]
  scanning: boolean
  farming: boolean
  logs: string[]
}

export type NotifyKind = 'email' | 'discord' | 'weCom' | 'feishu' | 'serverChan' | 'webhook'
export type NotifyMail = { from: string; host: string; port: number; startTls: boolean }
export type NotifyTarget = { id: string; kind: NotifyKind; address: string; secret: string; hint?: string; mail?: NotifyMail }
export type NotifyOptions = { targets: NotifyTarget[]; events: string[] }
export type AlertSound = { enabled: boolean; count: number; name?: string }
export type FarmNotificationState = {
  enabled: boolean; webhook: boolean; host?: string; signed: boolean; endpoint?: string
  state: 'none' | 'waiting' | 'claimed' | 'bound'; code?: string; expires: number
  nick?: string; user?: string; group?: string; challenge?: string; receiving?: boolean
}

export interface Commands {
  notifySettings: [void, NotifyOptions]
  setNotify: [NotifyOptions, NotifyOptions]
  testNotify: [NotifyTarget, NotifyOptions]
  farmNotifications: [{
    op: 'read' | 'toggle' | 'relay' | 'webhook' | 'start' | 'status' | 'confirm' | 'unbind' | 'save' | 'clear' | 'endpoint'
    enabled?: boolean; challenge?: string; url?: string; secret?: string
  }, FarmNotificationState]
  alertSound: [void, AlertSound]
  chooseAlertSound: [void, AlertSound]
  setAlertSound: [{ enabled?: boolean; count?: number; reset?: boolean }, AlertSound]
  previewAlertSound: [void, AlertSound]
  stopAlertSound: [void, AlertSound]
  codexList: [void, CodexState]
  codexSetSkill: [{ id: string; skillCount: number; owned: boolean; starBondRemaining?: number }, CodexState]
  codexScanStart: [void, CodexState]
  codexScanStop: [void, CodexState]
  codexFarmStart: [void, CodexState]
  codexFarmStop: [void, CodexState]
  sessionVolume: [GameVolume | null, GameVolume | null]
  sessionMouse: [void, MouseStatus]
  sessionCheck: [void, SessionCheck]
  sessionPadStatus: [void, string]
  sessionPadInstall: [void, boolean]
  sessionPadRestore: [void, boolean]
  sessionElevate: [void, boolean]
  sessionRepair: [void, SessionCheck]
  sessionPrograms: [void, boolean]
  sessionRestore: [void, SessionCheck]
  sessionSwitch: [void, SessionCheck | true]
  sessionLaunch: [void, boolean]
  sessionView: [{ x: number; y: number; width: number; height: number; interactive: boolean; take?: boolean }, boolean]
  cloudView: [{ x: number; y: number; width: number; height: number; interactive: boolean; muted: boolean; preview: boolean }, boolean]
  checkUpdate: [{ startup?: boolean }, UpdateStatus]
  setAutoCheck: [{ enabled: boolean }, UpdateStatus]
  setUpdateProxy: [UpdateProxy, UpdateStatus]
  setPreviewUpdates: [{ enabled: boolean }, UpdateStatus]
  downloadUpdate: [{ source: string }, UpdateStatus]
  testUpdateSource: [{ source: string }, { available: number; total: number; host?: string; latencyMs?: number; error?: string }]
  updateStatus: [void, UpdateStatus]
  cancelUpdate: [void, boolean]
  applyUpdate: [void, boolean]
  confirmUpdate: [void, boolean]
  hubView: [{ action: 'hide' | 'close' } | { action: 'send'; message: unknown } |
    { action: 'tab'; tab: 'routes' | 'plugins' | 'favorites' | 'published' } |
    { action: 'show'; leftPx: number; topPx: number; rightPx: number; bottomPx: number; radiusPx: number; theme: object }, boolean]
  desktopShortcut: [void, boolean]
  openReleases: [void, boolean]
  openAboutLink: [{ target: 'project' | 'issues' | 'group' | 'license' | 'bwiki' | 'promilia' | 'susu' | 'susuLicense' }, boolean]
  eggPlan: [{ mapId: string; targets?: string[]; nestId?: string; takenAt?: string }, EggPreview]
  eggSkip: [{ runId: number; id: string }, boolean]
  eggPhotos: [{ names: string[] }, Record<string, EggPhoto>]
  eggEvidence: [{ name: string }, string]
  dailyChestsPlan: [{ mapId?: string }, DailyChestsPlan]
  cursorCatalog: [{ refresh: boolean }, { items: CursorItem[]; offline: boolean }]
  init: [void, Home]
  japaneseClient: [{ enabled: boolean }, Home]
  cycles: [void, Cycles]
  lineEvents: [{ scope: string; kind?: string }, LineEvent[]]
  resolveLine: [{ id: number; state: 'caught' | 'false' }, boolean]
  forgetLine: [{ id: number }, boolean]
  readiness: [void, { runtime: boolean; display?: boolean | null; ocr: {
    locale: string; windows: boolean; model: boolean; engine: string; blocked: boolean; installing: boolean; restart: boolean
  } }]
  installOcr: [{ locale: string }, { restart: boolean; available: boolean }]
  downloadRuntime: [void, boolean]
  windows: [void, WindowItem[]]
  cloudStatus: [void, CloudStatus]
  cloudConnect: [void, CloudStatus]
  cloudDisconnect: [void, CloudStatus]
  settings: [{ settings: Settings }, Settings]
  chooseExe: [void, string | null]
  chooseLauncher: [void, string | null]
  chooseMap: [Calibration, Atlas | null]
  downloadMap: [{ id: string; source: string }, boolean]
  mapProgress: [void, { phase: string; count: number } | null]
  cancelMap: [void, boolean]
  selectMap: [ById, Pick<Home, 'atlas' | 'atlases' | 'routes' | 'preferredRoute'>]
  calibrate: [Calibration, Atlas]
  routes: [void, Summary[]]
  route: [ById, Route]
  importShared: [{ route: Route }, Route]
  shareRoute: [ById, Route]
  saveRoute: [{ route: Route; asCopy: boolean }, Route]
  deleteRoute: [ById & { baseHash?: string }, boolean]
  suggestCircuit: [{route:Route; index:number}, Point[]]
  planSpawns: [{ mapId: string; ids: string[]; nearest: boolean; merge: boolean; fences: Point[][]; roads: Point[][]
    travel: 'ground'|'air'|'auto'; patrol: boolean; start: string }, Route]
  flightLayers: [{ route: Route }, FlightBand[]]
  planFlight: [{ route: Route; clearance: number; preserve: boolean; flyOver: boolean },
    { route: Route; indices: number[]; moving: number; stops: number; bands: FlightBand[] } | null]
  preview: [{ route: Route; background?: boolean }, Plan]
  convertRoutes: [{ source: string; mapId: string; mixed?: boolean }, ConvertedLine[]]
  conversionResult: [ConversionSummary & { readFailed: number; durationMs: number }, boolean]
  importRoute: [{ purpose?: 'farm_shiny' }, Route | null]
  farmRecordStart: [{ name: string; mapId: string; speed: number }, boolean]
  farmRecordFinish: [{ discard: boolean }, string[]]
  exportRoute: [ById, string | null]
  exportWorkflow: [import('./workflowPlan').WorkflowFile, string | null]
  exportPlaylist: [{ jobs: Job[] }, string | null]
  start: [{ jobs: Job[]; workflow?: import('./workflowPlan').Schedule } | { communityTask: string }, Snapshot]
  explore: [{ mapId: string; mode: ExploreOptions }, Snapshot]
  susuRoutes: [void, SusuCatalog | null]
  updateSusuRoutes: [void, SusuCatalog]
  selectSusuRoutes: [{ mapId: string; segments: SusuSegmentSelection[]; show: boolean }, Snapshot]
  mapOverlay: [Partial<OverlayOptions> & { reset?: boolean }, Snapshot]
  combatOverlay: [CombatDisplay, Snapshot]
  updateWiki: [void, Snapshot]
  wikiSpecies: [void, string[]]
  wikiRestorePreview: [{ current: boolean; mode: 'all' | 'layers' | 'custom'; layers: string[] },
    { token: string; mapId: string; count: number; counts: Record<string, number> }]
  wikiRestore: [{ token: string }, number]
  pause: [void, Snapshot]
  resume: [void, Snapshot]
  stop: [void, Snapshot]
  ping: [void, Snapshot]
  flowLogs: [{ id: string; page: number }, import('./workflowPlan').ModuleLog[]]
  batches: [PageQuery & { plugin: HistoryGroup | 'farm_shiny'; combined?: boolean }, PageResult<Batch>]
  batchPlan: [{ id: number; slot: number }, { plans: SavedPlan[]; missing: boolean } | null]
  explorationArchive: [ArchiveFilter, ExplorationReport]
  selectArchive: [{ name: string }, boolean]
  archiveAnnotation: [{ id: number; source: string; timestamp: number; assign: boolean; missed: boolean }, boolean]
  history: [PageQuery & { plugin?: string }, PageResult<HistoryRow>]
  resetTurn: [void, Snapshot]
  patrolResults: [void, Record<string, boolean>]
  logHistory: [{ session: string; before: number }, { sessions: string[]; session: string; before: number; lines: string[] }]
  exportStorage: [void, { path: string; count: number; bytes: number; skipped: number; openFailed?: boolean } | null]
  storageUsage: [void, {
    partial: boolean
    groups: Record<string, { count: number; bytes: number }>
    eggDetails: Record<EggImageScope, { missing: number; orphan: number; unavailable: boolean }>
    toolData: (StorageTool & { source?: 'builtin' | 'workshop' | 'community';
      state: number; evidence: number; cache: number; cacheFiles: number; unknown: number })[]
    toolRuns: { plugin: string; count: number; oldest: number }[]
  }]
  previewStorage: [StorageQuery, {
    id: string; cutoff: string; count: number; bytes: number; unverified?: number
    history?: {
      batches: number; runs: number; defaultRuns: number; japaneseRuns: number
      samples: number; moduleLogs: number; discoveries: number; reviewed: number; archiveRows: number
    } | null
  }]
  cleanStorage: [{ id: string }, { count: number; bytes: number; skipped: number }]
  patrolEstimates: [{ ids: string[] }, Record<string, PatrolDuration>]
  lastPatrol: [void, HistoryRow | null]
  discoveries: [PageQuery, PageResult<Discovery>]
  track: [{ id: number; before?: number; through?: number }, TrackPage]
  mark: [{ position: Point; detail: string; mapId: string }, Discovery]
  reviewDiscovery: [{ id: number; mapId: string; state: ReviewState }, boolean]
  deleteMark: [{ id: number }, boolean]
  community: [CommunityRequest, CommunityList | CommunityPanel | Job]
  importCommunity: [void, CommunityList | null]
  communityRun: [CommunityKey & { entry: string; args: Args; targets?: string[] }, Outcome]
  communityCancel: [void, boolean]
  workshop: [{ refresh: boolean }, Work[]]
  playlist: [ById, Job[]]
  workflowResult: [{ result: WorkflowResult; count: number; durationMs: number; sourcePack?: Version; action?: 'exportWorkflow' | 'exportPlaylist' }, boolean]
  install: [ById, Work[]]
  activate: [Version, Work[]]
  unsubscribe: [ById, Work[]]
  rollback: [ById, Work[]]
  importPack: [{ folder: boolean }, Work[] | null]
  exportPack: [Version, string | null]
  diagnostics: [{ images: number }, { path: string; complete: boolean } | null]
  openData: [void, boolean]
  watchPreview: [{ visible: boolean }, boolean]
  screenshot: [void, boolean]
  feedbackMark: [void, boolean]
  openExports: [void, boolean]
  copyScreenshot: [void, boolean]
  openScreenshots: [void, boolean]
}
