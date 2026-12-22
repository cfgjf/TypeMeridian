param(
    [switch]$Test,
    [switch]$TestCleanup,
    [string]$FontRoot = 'data/fonts',
    [switch]$TestUpdate,
    [switch]$Package
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
$local = Join-Path $root '.local'
# 源码包不附带 SDK。优先使用工作区的版本，也可直接使用已安装的 .NET SDK。
$dotnet = Join-Path $local 'dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) {
    $dotnet = (Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (!$dotnet) { throw '构建需要 .NET 10 SDK（x64）。' }
}
$env:DOTNET_ROOT = Split-Path -Parent $dotnet

$env:DOTNET_CLI_HOME = Join-Path $local 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
$env:NUGET_PACKAGES = Join-Path $local 'nuget\packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $local 'nuget\http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $local 'nuget\plugins'
$env:NUGET_SCRATCH = Join-Path $local 'nuget\scratch'
$env:APPDATA = Join-Path $local 'appdata\Roaming'
$env:LOCALAPPDATA = Join-Path $local 'appdata\Local'
$env:TEMP = Join-Path $local 'tmp'
$env:TMP = $env:TEMP
$env:SQLITE_TMPDIR = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP,$env:APPDATA,$env:LOCALAPPDATA -Force | Out-Null

function Invoke-WorkspaceDotnet {
    & $dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet exited with $LASTEXITCODE" }
}

function New-PortableZip([string]$folder, [string]$output) {
    # 只从本次发布的新目录打包，正式用户目录不参与。测试包与正式包采用同一结构。
    $version = (Get-Item -LiteralPath (Join-Path $folder 'TypeMeridian.App.exe')).VersionInfo.ProductVersion
    foreach ($name in 'TypeMeridian.files','Licenses/TypeMeridian.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $folder $name) -PathType Leaf)) { throw "Missing $name" }
    }
    if (Test-Path -LiteralPath (Join-Path $folder 'UserData')) { throw 'Package contains UserData' }
    $zip = Join-Path $output "TypeMeridian-v$version-win-x64.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, "$folder.zip")
    [IO.File]::Move("$folder.zip", $zip, $true)
    return $zip
}

$testing = $Test -or $TestCleanup -or $TestUpdate
if ($Package -and $testing) { throw 'Run -Package separately from tests.' }
$project = if ($testing) { 'tests/TypeMeridian.Tests' } else { 'src/TypeMeridian.App' }
$isolated = @()
if ($TestUpdate) {
    $output = Join-Path $root "artifacts/update-tests/$(Get-Date -Format yyyyMMdd-HHmmss-fff)"
    # 将模拟版本的 bin、obj 也隔离出来，后续正式构建不复用 0.2 的中间文件。
    $isolated = @('--artifacts-path', (Join-Path $output 'build'))
}
Invoke-WorkspaceDotnet restore $project --source https://api.nuget.org/v3/index.json --disable-build-servers @isolated
if ($testing) {
    if ($TestUpdate) {
        # 测试宿主始终扮演旧版，后续正式版本号变化也能复现同一次升级。
        Invoke-WorkspaceDotnet build $project -c Release --no-restore --disable-build-servers @isolated '-p:VersionPrefix=0.1'
        foreach ($version in '0.1','0.2') {
            Invoke-WorkspaceDotnet publish src/TypeMeridian.App -c Release --no-restore --disable-build-servers @isolated `
                "-p:VersionPrefix=$version" -o (Join-Path $output "v$version")
        }
        $zip = New-PortableZip (Join-Path $output 'v0.2') $output
        $tests = Join-Path $output 'build/bin/TypeMeridian.Tests/release_win-x64/TypeMeridian.Tests.dll'
        Invoke-WorkspaceDotnet $tests --update $output (Join-Path $output 'v0.1') $zip
        return
    }
    Invoke-WorkspaceDotnet build $project -c Release --no-restore --disable-build-servers
    $tests = 'tests/TypeMeridian.Tests/bin/Release/net10.0-windows/win-x64/TypeMeridian.Tests.dll'
    if ($TestCleanup) {
        $env:PYTHONPATH = Join-Path $local 'tools\python'
        & python -B -s tests/make_demo_font.py
        if ($LASTEXITCODE -ne 0) { throw 'Cannot create the synthetic font' }
        Invoke-WorkspaceDotnet $tests --cleanup artifacts/recycle-fixtures/Demo.ttf
    }
    else {
        Invoke-WorkspaceDotnet $tests $FontRoot
    }
}
if ($Package) {
    $output = Join-Path $root 'artifacts/packages'
    $publish = Join-Path $output "publish-$(Get-Date -Format yyyyMMdd-HHmmss-fff)"
    New-Item -ItemType Directory -Path $publish | Out-Null
    try {
        # 发布包不携带开发机的绝对 PDB 路径。
        Invoke-WorkspaceDotnet publish src/TypeMeridian.App -c Release --no-restore --disable-build-servers `
            '-p:DebugType=None' '-p:DebugSymbols=false' -o $publish
        New-PortableZip $publish $output
    }
    finally {
        if ((Resolve-Path -LiteralPath $publish).Path -eq $publish -and (Split-Path $publish -Parent) -eq $output) {
            Remove-Item -LiteralPath $publish -Recurse -Force
        }
    }
    return
}
Invoke-WorkspaceDotnet publish src/TypeMeridian.App -c Release --no-restore --disable-build-servers -o artifacts/TypeMeridian
