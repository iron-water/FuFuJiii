param(
    [ValidateSet('Dependencies', 'Analyze', 'Test', 'NativeTest', 'Build')]
    [string]$Task = 'Analyze',
    [string]$FlutterRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) '.tools\flutter'),
    [string]$AndroidSdk = (Join-Path $env:LOCALAPPDATA 'Android\Sdk'),
    [string]$JavaRoot = 'C:\Program Files\Android\Android Studio\jbr'
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$flutterExe = Join-Path $FlutterRoot 'bin\flutter.bat'
if (-not (Test-Path -LiteralPath $flutterExe)) { throw "Flutter SDK not found: $FlutterRoot" }
$env:JAVA_HOME = $JavaRoot
$env:ANDROID_HOME = $AndroidSdk
$env:ANDROID_SDK_ROOT = $AndroidSdk
$env:CI = 'true'
$env:FLUTTER_SUPPRESS_ANALYTICS = 'true'
$env:PATH = "$JavaRoot\bin;$FlutterRoot\bin;$env:PATH"
# Gradle's Java downloader does not automatically use the shell's proxy variables.
# Reuse an existing credential-free proxy only for this verification process.
$proxyAddress = if ($env:HTTPS_PROXY) { $env:HTTPS_PROXY } else { $env:HTTP_PROXY }
if ($proxyAddress) {
    $proxyUri = $null
    if ([Uri]::TryCreate($proxyAddress, [UriKind]::Absolute, [ref]$proxyUri) -and
        $proxyUri.Scheme -in @('http', 'https') -and -not $proxyUri.UserInfo) {
        $proxyFlags = @(
            "-Dhttp.proxyHost=$($proxyUri.DnsSafeHost)", "-Dhttp.proxyPort=$($proxyUri.Port)",
            "-Dhttps.proxyHost=$($proxyUri.DnsSafeHost)", "-Dhttps.proxyPort=$($proxyUri.Port)"
        )
        $env:GRADLE_OPTS = "$env:GRADLE_OPTS $($proxyFlags -join ' ')"
    }
}
Push-Location (Join-Path $projectRoot 'app')
try {
    switch ($Task) {
        'Dependencies' { & $flutterExe pub get }
        'Analyze' { & $flutterExe analyze --no-pub lib/features/supervision test/features/supervision }
        'Test' { & $flutterExe test --no-pub test/features/supervision }
        'Build' { & $flutterExe build apk --debug --no-pub }
        'NativeTest' {
            Push-Location 'android'
            try { & '.\gradlew.bat' ':app:testDebugUnitTest' }
            finally { Pop-Location }
        }
    }
    if ($LASTEXITCODE -ne 0) { throw "Flutter $Task failed with exit code $LASTEXITCODE" }
} finally { Pop-Location }
