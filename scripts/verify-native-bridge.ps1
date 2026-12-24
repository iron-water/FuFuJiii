# verify-native-bridge.ps1
# R4-SAFE-RUNNER: run an integration_test target ONLY on an isolated, empty test AVD.
# Hard safety gate: the device must be the dedicated AVD named exactly
# "FuFuJiiiIntegrationOnly" on serial emulator-5586, and it must NOT contain any
# FuFuJiii/Mindful package (base id or debug suffix). There is no force/wipe/skip
# path by design: this script never installs, uninstalls, clears data, creates
# AVDs, kills adb, or touches any other device.
param(
    [Parameter(Mandatory = $true)]
    [string]$Serial,

    [Parameter(Mandatory = $true)]
    [ValidateSet('integration_test/ai_policy_native_test.dart')]
    [string]$TestTarget,

    [string]$AdbExe = (Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe'),
    [string]$FlutterRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) '.tools\flutter'),
    [string]$JavaRoot = 'C:\Program Files\Android\Android Studio\jbr',
    [string]$AndroidSdk = (Join-Path $env:LOCALAPPDATA 'Android\Sdk')
)
$ErrorActionPreference = 'Stop'

# ---------------- gate constants ----------------
$RequiredSerial = 'emulator-5586'
$RequiredAvdName = 'FuFuJiiiIntegrationOnly'
$ForbiddenPackages = @('com.mindful.android', 'com.mindful.android.fufujiii.debug')

function Fail([string]$reason) {
    Write-Error -Message "R4-SAFE-RUNNER refused: $reason" -ErrorAction Stop
}

# ---------------- static checks (no device contact yet) ----------------
if ($Serial -ne $RequiredSerial) {
    Fail "-Serial must be exactly '$RequiredSerial' (got '$Serial'). Refuses emulator-5584/FuFuJiiiM1, physical devices, or missing serial."
}
if (-not (Test-Path -LiteralPath $AdbExe)) { Fail "adb not found: $AdbExe" }
$flutterExe = Join-Path $FlutterRoot 'bin\flutter.bat'
if (-not (Test-Path -LiteralPath $flutterExe)) { Fail "Flutter SDK not found: $FlutterRoot" }

# ---------------- read-only device probes ----------------
# 1) AVD name must match exactly.
$avdOut = & $AdbExe -s $Serial emu avd name 2>&1
if ($LASTEXITCODE -ne 0) { Fail "cannot query AVD name on $Serial (not an emulator? output: $avdOut)" }
$avdName = ($avdOut | Select-Object -First 1).ToString().Trim()
if ($avdName -ne $RequiredAvdName) {
    Fail "AVD name on $Serial is '$avdName', required exactly '$RequiredAvdName'."
}

# 2) Isolation: none of the real packages may exist on this AVD.
$pkgOut = & $AdbExe -s $Serial shell pm list packages 2>&1
if ($LASTEXITCODE -ne 0) { Fail "cannot list packages on ${Serial}: $pkgOut" }
foreach ($pkg in $ForbiddenPackages) {
    if ($pkgOut -match [regex]::Escape("package:${pkg}")) {
        Fail "package '$pkg' exists on $Serial. This AVD is not a clean isolated test image; refusing to run."
    }
}

# ---------------- run ----------------
$projectRoot = Split-Path $PSScriptRoot -Parent
$env:JAVA_HOME = $JavaRoot
$env:ANDROID_HOME = $AndroidSdk
$env:ANDROID_SDK_ROOT = $AndroidSdk
$env:FLUTTER_SUPPRESS_ANALYTICS = 'true'
$env:PATH = "$JavaRoot\bin;$FlutterRoot\bin;$env:PATH"

Write-Host "R4-SAFE-RUNNER: gate passed (serial=$Serial, avd=$avdName, no FuFuJiii packages). Running $TestTarget"
Push-Location (Join-Path $projectRoot 'app')
try {
    $flutterArguments = @('test', $TestTarget, '-d', $Serial)
    & $flutterExe @flutterArguments
    $code = $LASTEXITCODE
    Write-Host "R4-SAFE-RUNNER: flutter test exit code = $code"
    exit $code
} finally { Pop-Location }
