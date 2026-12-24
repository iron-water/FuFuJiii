<#
.SYNOPSIS
Build or verify the offline arm64-v8a checkpoint helper with the Windows NDK and WSL.
.EXAMPLE
pwsh scripts/native-git/build.ps1 -WorkDirectory C:\build\native-git
.EXAMPLE
pwsh scripts/native-git/build.ps1 -VerifyOnly -OutputDirectory C:\build\native-git\out
.NOTES
Place git-2.55.1.tar.xz in WorkDirectory or pass -SourceArchive. No network or SDK install.
The WSL distribution needs GNU make 4.4+, Python 3, tar, xz and the common LGPL-2.1 text.
Use Windows paths accessible through WSL. Intermediate objects stay in WorkDirectory.
-CheckHistory runs a WSL-native copy of this Git in a disposable /tmp fixture, including
symlink targets and executable-bit round trips under umask 022.
This optional check needs cc, ar and zlib headers. It does not run the Android ELF.
#>
[CmdletBinding()]
param(
    [string] $WorkDirectory = (Join-Path $PSScriptRoot '../../artifacts/native-git'),
    [string] $SourceArchive,
    [string] $OutputDirectory,
    [string] $NdkDirectory,
    [string] $Distribution = 'Ubuntu-26.04',
    [ValidateRange(1, 16)] [int] $Jobs = 6,
    [switch] $VerifyOnly,
    [switch] $CheckHistory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$NdkDirectory) {
    $sdk = $env:ANDROID_HOME ?? $env:ANDROID_SDK_ROOT ?? (Join-Path $env:LOCALAPPDATA 'Android/Sdk')
    $NdkDirectory = Join-Path $sdk 'ndk/27.0.12077973'
}
function ConvertTo-NativeGitWslPath([string] $Path) {
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $converted = & wsl.exe -d $Distribution --exec wslpath -u $full
    if ($LASTEXITCODE -ne 0 -or !$converted) { throw "WSL cannot resolve $full" }
    return $converted
}

$scriptPath = ConvertTo-NativeGitWslPath (Join-Path $PSScriptRoot 'build.py')
$arguments = @('-B', $scriptPath, '--work', (ConvertTo-NativeGitWslPath $WorkDirectory),
               '--ndk', (ConvertTo-NativeGitWslPath $NdkDirectory), '--jobs', $Jobs)
if ($SourceArchive) { $arguments += @('--archive', (ConvertTo-NativeGitWslPath $SourceArchive)) }
if ($OutputDirectory) { $arguments += @('--output', (ConvertTo-NativeGitWslPath $OutputDirectory)) }
if ($VerifyOnly) { $arguments += '--verify-only' }
if ($CheckHistory) { $arguments += '--check-history' }
& wsl.exe -d $Distribution --exec python3 @arguments
if ($LASTEXITCODE -ne 0) { throw "Native Git failed with exit code $LASTEXITCODE" }
