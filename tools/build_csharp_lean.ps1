param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string] $Name = 'APAP-CSharp-Lean'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$out = Join-Path $repo 'out'
$destination = Join-Path $out $Name
$zip = "$destination.zip"
$launcherOutput = Join-Path $out '.build-csharp-lean/launcher/publish'
$captureOutput = Join-Path $out '.build-csharp-lean/capture-net10/publish'
# Keep the converter report with the build intermediates, outside the distribution directory.
$routeOutput = Join-Path $out ('.build-csharp-lean/catalog-' + [guid]::NewGuid().ToString('N'))

if ((Test-Path -LiteralPath $destination) -or (Test-Path -LiteralPath $zip)) {
    throw "输出已存在：$destination。请用 -Name 为本次构建指定新目录。"
}

Push-Location -LiteralPath $repo
try {
    pnpm --dir frontend install --frozen-lockfile
    if ($LASTEXITCODE -ne 0) { throw '前端依赖还原失败。' }

    pnpm --dir frontend run build
    if ($LASTEXITCODE -ne 0) { throw 'React 构建失败。' }

    dotnet build dotnet/Apap.Launcher -c Release --artifacts-path out/.build-csharp-lean/launcher/obj --output $launcherOutput
    if ($LASTEXITCODE -ne 0) { throw '运行时启动器构建失败。' }

    dotnet publish native/ApapCaptureHost/ApapCaptureHost.csproj -c Release --self-contained false -p:ApapCaptureNet10=true --artifacts-path out/.build-csharp-lean/capture-net10 --output $captureOutput
    if ($LASTEXITCODE -ne 0) { throw 'WGC 截图组件发布失败。' }

    dotnet run --project dotnet/Apap.RouteMigration -c Release -- special_kibo_outputs/patrol_routes_baseline.json $routeOutput
    if ($LASTEXITCODE -ne 0) { throw '内置普通航线转换失败。' }

    dotnet publish dotnet/Apap.Desktop -c Release -r win-x64 --self-contained false --artifacts-path out/.build-csharp-lean/desktop --output $destination
    if ($LASTEXITCODE -ne 0) { throw 'C# 桌面精简版发布失败。' }

    Copy-Item -LiteralPath (Join-Path $launcherOutput 'Apap.Launcher.exe') -Destination $destination
    Copy-Item -LiteralPath (Join-Path $captureOutput 'apap_capture_host.exe') -Destination $destination
    $launcherConfig = Join-Path $launcherOutput 'Apap.Launcher.exe.config'
    if (Test-Path -LiteralPath $launcherConfig) {
        Copy-Item -LiteralPath $launcherConfig -Destination $destination
    }
    Copy-Item -LiteralPath (Join-Path $routeOutput 'routes') -Destination $destination -Recurse
    Compress-Archive -LiteralPath $destination -DestinationPath $zip
    Write-Output "精简包：$zip"
}
finally {
    Pop-Location
}
