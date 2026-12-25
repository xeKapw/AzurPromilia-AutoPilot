import { createHash } from 'node:crypto'

const tag = process.env.RELEASE_TAG ?? ''
const token = process.env.CNB_RELEASE_TOKEN
const checkOnly = process.argv.includes('--check')
const github = 'https://api.github.com/repos/xeKapw/AzurPromilia-AutoPilot/releases'
const repo = 'APAPteam/AzurPromilia-AutoPilot'
const api = `https://api.cnb.cool/${repo}/-/releases`
const publicUrl = `https://cnb.cool/${repo}/-/releases`

async function request(url, options = {}) {
  const response = await fetch(url, { signal: AbortSignal.timeout(600000), ...options })
  if (!response.ok) throw new Error(`${options.method ?? 'GET'} ${new URL(url).host}: HTTP ${response.status}`)
  return response
}

// Never send the release credential to the signed storage URL or a redirect.
async function cnb(path, method = 'GET', body) {
  const url = new URL(path, api)
  if (!url.href.startsWith(`${api}/`) && url.href !== api) throw new Error('Unexpected CNB API URL')
  const response = await fetch(url, {
    method, redirect: 'manual', signal: AbortSignal.timeout(60000),
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json', Accept: 'application/json' },
    body: JSON.stringify(body),
  })
  if (response.status === 404 && method === 'GET' && path === `${api}/tags/${tag}`) return null
  if (response.status === 302 && path.startsWith(`${api}/download/`)) return response.headers.get('location')
  if (!response.ok) throw new Error(`CNB ${method}: HTTP ${response.status}`)
  const data = await response.text()
  return data ? JSON.parse(data) : null
}

async function verified(url, asset) {
  if (!url?.startsWith('https://')) throw new Error('Expected HTTPS download')
  const response = await request(url)
  const bytes = Buffer.from(await response.arrayBuffer())
  const digest = createHash('sha256').update(bytes).digest('hex')
  if (bytes.length !== asset.size || `sha256:${digest}` !== asset.digest) {
    throw new Error(`Size or SHA256 mismatch: ${asset.name}`)
  }
  return bytes
}

async function mirror() {
  const version = /^(?:(?:alpha|beta|rc)-)?v(\d+\.\d+\.\d+)$/.exec(tag)?.[1]
  if (!version) return console.log('Skip non-NEXT tag')
  const release = await (await request(`${github}/tags/${tag}`)).json()
  if (release.draft || release.tag_name !== tag) throw new Error('Expected a published GitHub release')
  const base = `APAP-NEXT-${version}-win-x64`
  const files = [`${base}.zip`, `${base}-Setup.exe`]
  if (!release.assets.some(a => a.name.startsWith('APAP-NEXT-'))) return console.log('Skip classic APAP')
  const assets = files.flatMap(name => [name, `${name}.sha256`]).map(name => {
    const asset = release.assets.find(a => a.name === name)
    if (!asset?.digest || asset.state !== 'uploaded' || !asset.size) throw new Error(`Missing GitHub asset or digest: ${name}`)
    return asset
  })
  for (const name of files) {
    const sum = assets.find(a => a.name === `${name}.sha256`)
    const hash = (await verified(sum.browser_download_url, sum)).toString().trim().split(/\s+/)[0]
    if (`sha256:${hash.toLowerCase()}` !== assets.find(a => a.name === name).digest) throw new Error(`Invalid checksum: ${name}`)
  }
  if (!checkOnly && !token) throw new Error('Configure CNB_RELEASE_TOKEN in GitHub Actions secrets')
  const metadata = { name: release.name || tag, body: release.body ?? '', prerelease: release.prerelease }
  let target
  if (!checkOnly) {
    target = await cnb(`${api}/tags/${tag}`) ?? await cnb(api, 'POST', {
      ...metadata, tag_name: tag, target_commitish: 'main', draft: true, make_latest: 'false',
    })
    if (!target?.id || target.tag_name !== tag) throw new Error('Unexpected CNB release')
  }
  for (const asset of assets) {
    const { name, size } = asset
    if (!checkOnly && !target.assets?.some(a => a.name === name)) {
      const bytes = await verified(asset.browser_download_url, asset)
      const upload = await cnb(`${api}/${target.id}/asset-upload-url`, 'POST', {
        asset_name: name, size, overwrite: false, ttl: 0,
      })
      if (!upload.upload_url.startsWith('https://')) throw new Error('Expected HTTPS upload')
      await request(upload.upload_url, { method: 'PUT', body: bytes, redirect: 'error' })
      await cnb(upload.verify_url, 'POST')
    }
    const path = `/download/${tag}/${name}`
    await verified(checkOnly ? publicUrl + path : await cnb(api + path), asset)
    console.log(`Verified ${name} (${size} bytes)`)
  }
  if (!checkOnly && target.draft) await cnb(`${api}/${target.id}`, 'PATCH', { ...metadata, draft: false })
  console.log(`${publicUrl}/tag/${tag}`)
}

mirror().catch(error => {
  console.error(error.message)
  process.exitCode = 1
})
