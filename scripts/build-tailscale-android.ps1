param(
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [string] $WorkDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$revision = 'dacde75057ff350e146505829beff446e6823966'
$go = (Get-Command go.exe -ErrorAction Stop).Source
$launcher = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '../app-dotnet/FuFuJiii.Android/Device/tailscale-exec.go')).FullName

$work = (New-Item -ItemType Directory -Force -Path $WorkDirectory).FullName
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$source = Join-Path $work "libtailscale-$revision"
if (!(Test-Path -LiteralPath (Join-Path $source '.git'))) {
    git init --quiet $source
}
git -C $source fetch --quiet --depth=1 https://github.com/tailscale/libtailscale.git $revision
git -C $source checkout --quiet --detach $revision
if (git -C $source status --porcelain) {
    throw "原生依赖源码工作目录中有本地改动：$source"
}

$temporary = (New-Item -ItemType Directory -Force -Path (Join-Path $work 'tmp')).FullName
$buildEnvironment = @{
    GOOS = 'linux'
    GOARCH = 'arm64'
    CGO_ENABLED = '0'
    GOMODCACHE = Join-Path $work 'modules'
    GOCACHE = Join-Path $work 'cache'
    GOTMPDIR = $temporary
    TMP = $temporary
    TEMP = $temporary
}
$previousEnvironment = @{}
Push-Location $source
try {
    foreach ($name in $buildEnvironment.Keys) {
        $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $buildEnvironment[$name])
    }
    & $go mod download tailscale.com
    $cachedTailscale = & $go list -m -f '{{.Dir}}' tailscale.com
    $tailscaleSource = Join-Path $work (Split-Path -Leaf $cachedTailscale)
    $null = New-Item -ItemType Directory -Force -Path $tailscaleSource
    Get-ChildItem -LiteralPath $cachedTailscale -Force | Copy-Item -Destination $tailscaleSource -Recurse -Force
    $tsnetSource = Join-Path $tailscaleSource 'tsnet/tsnet.go'
    $tsnetText = Get-Content -Raw -LiteralPath $tsnetSource
    $startLogger = 'if testenv.InTest() {'
    $loginLog = 's.logf("To start this tsnet server, restart with TS_AUTHKEY set, or go to: %s", st.AuthURL)'
    if (($tsnetText.Split($startLogger, [StringSplitOptions]::None).Count -ne 2) -or
        !$tsnetText.Contains($loginLog)) {
        throw 'tsnet 的日志接线与固定版本不符。'
    }
    $tsnetText.Replace($startLogger, 'if runtime.GOOS == "linux" || testenv.InTest() {').
        Replace($loginLog, 's.logf("Interactive authentication required")') |
        Set-Content -LiteralPath $tsnetSource -NoNewline -Force
    $modfile = Join-Path $work 'go.android.mod'
    Copy-Item -LiteralPath (Join-Path $source 'go.mod') -Destination $modfile -Force
    Copy-Item -LiteralPath (Join-Path $source 'go.sum') -Destination (Join-Path $work 'go.android.sum') -Force
    & $go mod edit -modfile $modfile -replace "tailscale.com=$tailscaleSource"

    $binary = Join-Path $output 'libfufujiii_tailscale_exec.so'
    # Keep the private helper protocol on stdout. Only fixed diagnostic names may enter Android logs.
    $helperSource = Get-Content -LiteralPath $launcher -Raw
    if (!$helperSource.Contains('Logf: logger.Discard, UserLogf: logger.Discard') -or
        !$helperSource.Contains('"tsnet: login required"') -or
        (Get-Content -LiteralPath $tsnetSource -Raw).Contains($loginLog)) {
        throw 'Tailscale 日志脱敏或登录提示未接入。'
    }
    & $go build -p 4 -modfile $modfile -trimpath -ldflags '-s -w' -o $binary $launcher
    Copy-Item -LiteralPath (Join-Path $tailscaleSource 'LICENSE') -Destination (Join-Path $output 'LICENSE.tailscale') -Force
    Get-FileHash -LiteralPath $binary -Algorithm SHA256
}
finally {
    foreach ($name in $previousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name])
    }
    Pop-Location
}
