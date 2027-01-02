#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Path, [string]$ReleaseTag, [switch]$WithChild)

$ErrorActionPreference = 'Stop'
$item = Get-Item -LiteralPath $Path
$discoveryProfile = 'content/games/azur-promilia/visual/common/discovery/profile-v1.bin'
$discoveryHash = '21f060fd9242db062cc5682419952d588a8997738abe559d5de24adca202a658'
$localization = 'content/games/azur-promilia/localization'
$felis = 'EA5449881CBCAEED984B33C8639D6C0A76D7515630E461275F6AAC455583E9EF-3593x3593.bin'
$sprout = 'AB9DF3D2CEA05F9A2D3511E6E2F9AF1B3307CDC0BA7E068315433E5FF0E95D4B-3593x3593.bin'
$profiles = @{
    "$localization/camera-radial100-v1-$felis" = '9DC213BA1B82544DCE1F8D9E1654B93D238230D6F4A6C4A0028C3FB5B6908368'
    "$localization/terrain-v1-$felis" = '7BFD8042CEDA972E67749C4D17FD536AB197B53F69907293BDA6F0AC75AE888F'
    "$localization/camera-radial100-v1-$sprout" = '38614F0BC6FE35697BAA0D8DFDA53C20C7B2E26D82C0EFA3DF58AB1BE96DFEFC'
    "$localization/terrain-v1-$sprout" = '0B2219E36255FCCF9A0F4F26C9AF0AD43FF5433BB5D64EADDF8F54C3A4F3C800'
}
$flightRoutes = @(
    1..10 | ForEach-Object { 'content/games/azur-promilia/routes/felis/{0:D3}.json' -f $_ }
    1..9 | ForEach-Object { 'content/games/azur-promilia/routes/sprout-valley/{0:D3}.json' -f $_ }
    1..17 | ForEach-Object { 'content/games/azur-promilia/routes/sprout-valley/egg99-100-{0:D2}.json' -f $_ }
    # The supplied Low20 set skips Felis 10.
    (1..9 + 11..17) | ForEach-Object { 'content/games/azur-promilia/routes/felis/egg99-101-{0:D2}.json' -f $_ }
)
$terrain = foreach ($sid in 100,101) {
    "content/games/azur-promilia/terrain/nav_$sid.apgrid"
    "content/games/azur-promilia/terrain/nav_$sid.aplayers"
    "content/games/azur-promilia/terrain/road_2d_lines_$sid.json"
}
$codex = 'content/games/azur-promilia/codex'
$catalog = Get-Content -LiteralPath "$PSScriptRoot/../$codex/kibo_codex.json" -Raw -Encoding utf8 | ConvertFrom-Json
$codexAssets = @("$codex/kibo_codex.json") + @($catalog | ForEach-Object {
    if ($_.image -cnotmatch '^NO\.\d+[A-Z]?_[^/\\:]+\.png$') { throw "Invalid codex portrait: $($_.image)" }
    "$codex/images/$($_.image)"
}) + @(
    "$codex/templates/back_btn.png",
    "$codex/templates/codex_header.png",
    "$codex/templates/farm_back_btn.png",
    "$codex/templates/farm_char1.png",
    "$codex/templates/farm_char3.png",
    "$codex/templates/farm_char_hanyouyou.png",
    "$codex/templates/farm_clear_team_btn.png",
    "$codex/templates/farm_guild_tab.png",
    "$codex/templates/farm_kibo_next_house.png",
    "$codex/templates/farm_suliu_btn.png",
    "$codex/templates/next_page_btn.png",
    "$codex/templates/star_codex_btn.png"
)
$maps = Get-Content "$PSScriptRoot/../src/Games/AzurPromilia/mapCatalog.json" -Raw -Encoding utf8 | ConvertFrom-Json
$shapes = (Get-Content "$PSScriptRoot/../content/games/azur-promilia/visual/zh-CN/screens.json" -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable).shapes
$levelKeys = @('levelEntry', 'levelCurrent', 'levelEnable') + @(1..$maps.levels.Count | ForEach-Object { "level$_" })
foreach ($region in $maps.maps) {
    if ($region.levelShape) { $levelKeys += @($region.levelShape, ($region.levelShape + 'Card')) }
}
$levelAssets = @($levelKeys | ForEach-Object {
    $file = $shapes[$_].file
    if ($file -cnotmatch '^level-[a-z0-9-]+\.png$') { throw "Invalid world level template: $_" }
    "content/games/azur-promilia/icons/zh-CN/$file"
})
$required = $levelAssets + $codexAssets + $flightRoutes + $terrain + @($profiles.Keys) + @(
    'APAP-NEXT.exe', 'APAP-NEXT.runtimeconfig.json', 'hostfxr.dll', 'hostpolicy.dll', 'runtime/coreclr.dll', 'WebView2Loader.dll',
    'Apap.Core.dll', 'Apap.Windows.dll', 'Apap.Plugins.Patrol.dll', 'Apap.Plugins.Farm.dll', 'Apap.Plugins.Rewards.dll', 'Apap.Plugins.Home.dll',
    'Apap.Plugins.ShinyFarm.dll', 'Apap.Plugins.DailyChests.dll', 'Apap.Plugins.JapaneseClient.dll',
    'Apap.Games.AzurPromilia.dll', 'OpenCvSharpExtern.dll', 'onnxruntime.dll', 'e_sqlite3.dll',
    'content/ui/engine-zh.json', 'content/ui/zh-CN.json', 'content/games/azur-promilia/navigation.json',
    'content/games/azur-promilia/visual/common/screens.json', $discoveryProfile,
    'content/games/azur-promilia/visual/zh-CN/screens.json',
    'content/games/azur-promilia/visual/zh-CN/launcher.json',
    'content/games/azur-promilia/visual/zh-CN/seed-shop.json', 'content/games/azur-promilia/visual/zh-CN/seed-store.json',
    'content/games/azur-promilia/visual/zh-CN/start-journey.png',
    'content/games/azur-promilia/visual/ja-JP/daily-chests.json',
    'content/games/azur-promilia/visual/ja-JP/screens.json', 'content/games/azur-promilia/visual/ja-JP/boss-names.json',
    'content/games/azur-promilia/icons/egg.webp', 'content/games/azur-promilia/icons/special.webp',
    'content/games/azur-promilia/icons/cursor-500185.png', 'content/games/azur-promilia/icons/cursor-500360.png',
    'content/games/azur-promilia/kibo/v1/felis.json', 'content/games/azur-promilia/kibo/v1/sprout-valley.json',
    'content/games/azur-promilia/kibo/v1/relief-felis.json', 'content/games/azur-promilia/kibo/v1/relief-sprout-valley.json',
    'content/games/azur-promilia/kibo/v1/sources.json', 'content/games/azur-promilia/kibo/v1/cursors.json',
    'content/games/azur-promilia/models/zh-CN/det.onnx', 'content/games/azur-promilia/models/zh-CN/rec.onnx',
    'content/games/azur-promilia/models/zh-CN/keys.txt',
    'content/games/azur-promilia/icons/common/lockon_star_tpl.png',
    'content/games/azur-promilia/icons/common/player-arrow.png',
    'content/games/azur-promilia/icons/common/pickup-row.png',
    'content/games/azur-promilia/visual/zh-CN/egg.json', 'content/games/azur-promilia/visual/ja-JP/egg.json',
    'content/games/azur-promilia/icons/common/custom_pin_flag_rgba.png',
    'content/games/azur-promilia/icons/common/month-gem.png',
    'content/games/azur-promilia/icons/common/teleport-crest.png',
    'content/games/azur-promilia/icons/common/month-drop.png',
    'content/games/azur-promilia/icons/common/month-coins.png',
    'content/games/azur-promilia/icons/zh-CN/combo_label_1080p.png',
    'content/games/azur-promilia/icons/zh-CN/main_guide_book_1920x1080_0_0.png',
    'content/games/azur-promilia/icons/zh-CN/home_kibo_manage_1920x1080_1776_943.png',
    'content/games/azur-promilia/icons/zh-CN/home_bench.png',
    'Apap.Plugins.WorldLevel.dll',
    'Apap.Plugins.KiboDuel.dll',
    'content/games/azur-promilia/icons/zh-CN/home_studio.png',
    'content/games/azur-promilia/icons/zh-CN/home_pot.png',
    'content/games/azur-promilia/icons/zh-CN/home_kitchen.png',
    'content/games/azur-promilia/icons/zh-CN/home_spinner.png',
    'content/games/azur-promilia/icons/zh-CN/home_weaver.png',
    'content/games/azur-promilia/icons/zh-CN/home_building_manage_1920x1080_23_652.png',
    'content/games/azur-promilia/icons/zh-CN/home_building_check_1920x1080_1689_157.png',
    'content/games/azur-promilia/icons/zh-CN/home_building_mill_1920x1080_249_484.png',
    'content/games/azur-promilia/icons/zh-CN/home_production_idle_1920x1080_234_869.png',
    'content/games/azur-promilia/icons/zh-CN/home_hatch_collect_2560x1440_555_728.png',
    'content/games/azur-promilia/farm_shiny/special-kibo-icon.png', 'content/games/azur-promilia/farm_shiny/flying-mount-badge.png',
    'content/games/azur-promilia/icons/common/break-prompt.png',
    'content/games/azur-promilia/visual/zh-CN/farm_shiny/enemy-level-badge.png',
    'content/games/azur-promilia/visual/zh-CN/farm_shiny/mount-wheel-title.png',
    'content/games/azur-promilia/visual/zh-CN/farm_shiny/combo-counter.png',
    'content/games/azur-promilia/daily-chests/sprout-valley.chests.json',
    'content/games/azur-promilia/daily-chests/sprout-valley.baked.json',
    'content/games/azur-promilia/daily-chests/best.onnx',
    'web/brand/star.ico', 'web/brand/sakura.ico', 'web/brand/classic.ico', 'web/brand/chick.ico',
    'web/brand/star.webp', 'web/brand/sakura.webp',
    'web/brand/star-q.ico', 'web/brand/star-q.webp',
    'web/brand/twins.ico', 'web/brand/twins.webp',
    'web/sounds/dudu.mp3',
    'web/index.html', 'web/third-party.txt', 'web/mark.svg', 'README.md', 'release-tag.txt', 'SHA256SUMS.txt'
)
$source = @{}
$zip = $null
function Open-ReleaseStream([string]$Name) {
    if ($null -ne $zip) { return $source[$Name].Open() }
    return [IO.File]::OpenRead($source[$Name])
}

try {
    if ($item.PSIsContainer) {
        foreach ($file in Get-ChildItem -LiteralPath $item.FullName -Recurse -File -Force) {
            $rel = [IO.Path]::GetRelativePath($item.FullName, $file.FullName).Replace('\','/')
            $source.Add($rel, $file.FullName)
        }
    }
    else {
        $sidecar = $item.FullName + '.sha256'
        if (Test-Path -LiteralPath $sidecar) {
            $expected = (Get-Content -LiteralPath $sidecar -TotalCount 1).Split(' ')[0]
            if ((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ne $expected) {
                throw 'ZIP 摘要不一致'
            }
        }
        $zip = [IO.Compression.ZipFile]::OpenRead($item.FullName)
        foreach ($entry in $zip.Entries) {
            if (!$entry.FullName.StartsWith('APAP-NEXT/')) { throw $entry.FullName }
            if ($entry.Name.Length -gt 0) { $source.Add($entry.FullName.Substring(10), $entry) }
        }
    }
    $hostHashes = @{}
    $hasChild = $source.Keys -like '*apap_child_session_host.*'
    if ($PSBoundParameters.ContainsKey('WithChild') -and !$WithChild -and $hasChild) { throw '本机版不应包含子会话宿主' }
    if ($WithChild -or $hasChild) {
        foreach ($line in Get-Content "$PSScriptRoot/ChildHost.sha256") {
            $hostHashes["runtime/$($line.Substring(66))"] = $line.Substring(0,64)
        }
        foreach ($line in Get-Content "$PSScriptRoot/ChildHost.sources.sha256") {
            $hostHashes["notices/child-session/$($line.Substring(66)).txt"] = $line.Substring(0,64)
        }
        foreach ($inputName in 'ChildHost.sources.sha256', 'ChildHost.sha256') {
            $hostHashes["notices/child-session/$inputName.txt"] = (Get-FileHash "$PSScriptRoot/$inputName").Hash
        }
        $required += @($hostHashes.Keys) + @('notices/child-session/LICENSE.txt',
            'runtime/System.Windows.Forms.dll', 'runtime/System.Windows.Forms.Primitives.dll',
            'runtime/System.ServiceProcess.ServiceController.dll', 'runtime/hostfxr.dll', 'runtime/hostpolicy.dll')
    }
    foreach ($name in $required) {
        if (!$source.ContainsKey($name)) { throw "缺少文件 $name" }
    }
    $reader = [IO.StreamReader]::new((Open-ReleaseStream 'APAP-NEXT.deps.json'))
    try { $deps = ConvertFrom-Json -InputObject $reader.ReadToEnd() -AsHashtable -Depth 100 } finally { $reader.Dispose() }
    foreach ($depsTarget in $deps.targets.Values) {
        foreach ($depsLibrary in $depsTarget.Keys) {
            if ($deps.libraries[$depsLibrary].type -ne 'runtimepack') { continue }
            foreach ($depsSection in 'runtime', 'native', 'resources') {
                $depsAssets = $depsTarget[$depsLibrary][$depsSection]
                if (!$depsAssets) { continue }
                foreach ($assetPath in $depsAssets.Keys) {
                    if (!$assetPath.StartsWith('runtime/') -or !$source.ContainsKey($assetPath)) { throw "运行时文件不在 runtime/ 或缺失：$assetPath" }
                }
            }
        }
    }
    if (!($source.Keys -like 'notices/*') -or !($source.Keys -like 'web/assets/*.js')) {
        throw '缺少依赖声明或前端资源'
    }
    $reader = [IO.StreamReader]::new((Open-ReleaseStream 'release-tag.txt'))
    try { $tag = $reader.ReadToEnd().Trim() } finally { $reader.Dispose() }
    if ($tag -cnotmatch '^(alpha-|beta-|rc-)?v(\d+\.\d+\.\d+)$' -or ($ReleaseTag -and $tag -cne $ReleaseTag)) { throw "Invalid release tag: $tag" }
    if ($item.PSIsContainer -and [Reflection.AssemblyName]::GetAssemblyName((Join-Path $item.FullName 'APAP-NEXT.dll')).Version.ToString(3) -ne $Matches[2]) { throw 'Release version mismatch' }
    $reader = [IO.StreamReader]::new((Open-ReleaseStream 'SHA256SUMS.txt'))
    try { $records = $reader.ReadToEnd().TrimEnd() -split '\r?\n' }
    finally { $reader.Dispose() }
    $verified = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($line in $records) {
        if ($line -cnotmatch '^([0-9a-f]{64})  (.+)$') { throw "摘要格式无效 $line" }
        $expected = $Matches[1]
        $name = $Matches[2]
        if (!$verified.Add($name) -or !$source.ContainsKey($name)) { throw "重复或缺失 $name" }
        $isBundledOcr = $name -cmatch '^content/games/azur-promilia/models/zh-CN/(det\.onnx|rec\.onnx|keys\.txt)$'
        $isBundledDailyChestsModel = $name -ceq 'content/games/azur-promilia/daily-chests/best.onnx'
        $isBundledDailyChestsConfig = $name -cmatch '^content/games/azur-promilia/daily-chests/[A-Za-z0-9._-]+\.(chests|baked)\.json$'
        $isBundledDailyChestsTemplate = $name -cmatch '^content/games/azur-promilia/daily-chests/templates/zh-CN/[A-Za-z0-9._-]+\.png$'
        $isBundledPortrait = $name -cmatch '^content/games/azur-promilia/kibo/v1/portraits/\d{6}\.png$'
        if ($name -match '(^|/)(\.\.?|\.work|\.git|node_modules|maps|records|workshop|WebView2)(/|$)|\.sqlite3?$|\.db$|(^|/)settings\.json$|(^|/)sightings\.json$|\.jpe?g$' -or
            $name -match '(^|/)nav_packs/|\.(apnav|apnv)$' -or
            ($name -match '\.(apgr|aplayers|apgrid)$' -and $name -cnotin $terrain) -or
            ($name -match '(^|/)routes(/|$)' -and $name -cnotin $flightRoutes) -or
            (($name -match '(^|/)models(/|$)|\.onnx$') -and !$isBundledOcr -and !$isBundledDailyChestsModel) -or
            ($name -like 'content/*' -and $name -notin $required -and !$isBundledPortrait -and !$isBundledDailyChestsConfig -and !$isBundledDailyChestsTemplate) -or
            ($name -like '*.bin' -and $name -cne $discoveryProfile -and $name -cnotin $profiles.Keys) -or
            ($name -like '*.png' -and $name -notin $required -and $name -notmatch '^web/assets/(marker-icon|layers(-2x)?)-[^/]+\.png$' -and !$isBundledPortrait -and !$isBundledDailyChestsTemplate)) {
            throw "包含发布范围外的数据 $name"
        }
        $stream = Open-ReleaseStream $name
        try { $actual = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        if ($hostHashes.ContainsKey($name) -and $actual -ne $hostHashes[$name]) { throw "Invalid child host: $name" }
        if ($profiles.ContainsKey($name) -and $actual -ne $profiles[$name]) { throw "定位缓存与发布版本不符 $name" }
        if ($expected -ne $actual) { throw "校验失败 $name" }
        if ($name -eq $discoveryProfile -and $actual -ne $discoveryHash) { throw "发现图标特征与发布版本不符 $name" }
    }
    if ($verified.Count + 1 -ne $source.Count) { throw '存在未登记文件' }
    Write-Host "$($item.Name) 已核验 $($verified.Count) 个文件"
}
finally { if ($null -ne $zip) { $zip.Dispose() } }
