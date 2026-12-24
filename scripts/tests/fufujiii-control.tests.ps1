#Requires -Version 7.0
<#
.SYNOPSIS
  fufujiii-control.ps1 离线 fake-adb 验证（D2-CONTROL-CLI / R1）。

.DESCRIPTION
  用临时目录中的 fake adb（fake-adb.cmd -> pwsh -File fake-adb.ps1）替代真实 adb，
  不触设备、不安装、不联网。覆盖：
  - 设备在线 / run-as 门禁；
  - base64 UTF-8 JSON 中文字符/引号/空格 payload；
  - arguments 数组形状保真（空数组、单元素数组不得被展开成 null/标量）；
  - ArgumentsPath 顶层数组（含 [] / [x] / [x,y]）严格拒绝；
  - ok 必须是 bool；字符串 'true' / 数字 1 不得成功；ok:true 缺 result 是协议错误；
  - requestId 必须是精确字符串（数字 requestId 拒绝）；
  - 响应顶层必须对象；response_b64 > 512KiB 拒绝；
  - 服务端 ok=false 不回显返回 message（只允许 code），不泄漏请求 body；
  - stderr 不回显 JSON 解析异常原文（可能含 payload）；
  - adb 工具失败 / 畸形响应非 0；
  - adb 挂起在 AdbTimeoutMs 内非 0 且不留自有子进程；
  - Serial 控制字符/换行拒绝。
  输出只含 PASS/FAIL 摘要。
#>

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:Control = Join-Path $PSScriptRoot '..\fufujiii-control.ps1'
if (-not (Test-Path -LiteralPath $script:Control -PathType Leaf)) {
    throw "找不到被测脚本: $script:Control"
}

$script:Passed = 0
$script:Failed = 0

function Write-Case {
    param([string]$Name, [bool]$Ok, [string]$Detail = '')
    if ($Ok) {
        $script:Passed++
        Write-Host "PASS  $Name"
    }
    else {
        $script:Failed++
        Write-Host "FAIL  $Name :: $Detail" -ForegroundColor Red
    }
}

function Invoke-Control {
    param(
        [string]$FakeAdb,
        [string]$Serial = 'emulator-5554',
        [string]$Command = 'snapshot',
        [string]$ArgumentsPath,
        [int]$AdbTimeoutMs
    )

    $argv = @(
        '-NoLogo', '-NoProfile', '-NonInteractive',
        '-File', $script:Control,
        '-Serial', $Serial,
        '-Command', $Command,
        '-AdbPath', $FakeAdb
    )
    if ($ArgumentsPath) { $argv += @('-ArgumentsPath', $ArgumentsPath) }
    if ($AdbTimeoutMs -gt 0) { $argv += @('-AdbTimeoutMs', "$AdbTimeoutMs") }

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = 'pwsh'
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    foreach ($a in $argv) { [void]$psi.ArgumentList.Add($a) }
    $p = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $p.StandardError.ReadToEndAsync()
    $stdout = $p.StandardOutput.ReadToEnd()
    $p.WaitForExit()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    return [pscustomobject]@{ ExitCode = $p.ExitCode; StdOut = $stdout; StdErr = $stderr }
}

function New-FakeAdb {
    param([Parameter(Mandatory = $true)] [string]$Scenario)

    $dir = Join-Path ([System.IO.Path]::GetTempPath()) ('fufujiii-fakeadb-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $dir | Out-Null
    $ps1 = Join-Path $dir 'fake-adb.ps1'
    $cmd = Join-Path $dir 'fake-adb.cmd'

    $body = @'
param([Parameter(ValueFromRemainingArguments=$true)][string[]]$AdbArgs)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$scenario = '__SCENARIO__'

if ($AdbArgs[0] -ne '-s') { Write-Error 'missing -s'; exit 2 }

if ($AdbArgs.Count -ge 3 -and $AdbArgs[2] -eq 'get-state') {
    if ($scenario -eq 'offline') { Write-Error 'device offline'; exit 1 }
    Write-Output 'device'
    exit 0
}

if ($AdbArgs.Count -ge 4 -and $AdbArgs[2] -eq 'shell' -and $AdbArgs[3] -eq 'run-as') {
    if ($scenario -eq 'runas-fail') { Write-Error 'run-as: not debuggable'; exit 1 }
    exit 0
}

if ($AdbArgs.Count -ge 4 -and $AdbArgs[2] -eq 'shell' -and $AdbArgs[3] -eq 'content') {
    $argIndex = [Array]::IndexOf($AdbArgs, '--arg')
    if ($argIndex -lt 0 -or $argIndex + 1 -ge $AdbArgs.Count) { Write-Error 'missing --arg'; exit 2 }
    $b64 = $AdbArgs[$argIndex + 1]
    $reqJson = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64))
    # 用 JSON.NET 风格的结构保真解析：保留数组长度与类型，供“实收形状”断言。
    $req = $reqJson | ConvertFrom-Json -Depth 64

    function Out-Resp {
        param($Resp)
        $json = ($Resp | ConvertTo-Json -Depth 64 -Compress)
        $rb64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($json))
        Write-Output "Bundle(result_b64=$rb64)"
        exit 0
    }

    switch ($scenario) {
        'ok' {
            # 回显服务端实收到的 arguments 形状，供调用方断言数组未被展开。
            $argsShape = @{}
            if ($null -ne $req.arguments) {
                foreach ($p in $req.arguments.PSObject.Properties) {
                    $v = $p.Value
                    if ($v -is [System.Collections.IEnumerable] -and $v -isnot [string]) {
                        $argsShape[$p.Name] = @{ _kind = 'array'; count = @($v).Count; items = @($v) }
                    } else {
                        $argsShape[$p.Name] = @{ _kind = 'scalar'; value = $v }
                    }
                }
            }
            Out-Resp @{ requestId = $req.requestId; ok = $true; result = @{ echoedCommand = $req.command; echoedArgsShape = $argsShape } }
        }
        'okfalse-secret-message' {
            Out-Resp @{ requestId = $req.requestId; ok = $false; error = @{ code = 'test_error'; message = 'do-not-echo-payload-xyz' } }
        }
        'oktrue-noresult' {
            Out-Resp @{ requestId = $req.requestId; ok = $true }
        }
        'ok-string-true' {
            Out-Resp @{ requestId = $req.requestId; ok = 'true'; result = @{} }
        }
        'ok-number-1' {
            Out-Resp @{ requestId = $req.requestId; ok = 1; result = @{} }
        }
        'bad-requestid' {
            Out-Resp @{ requestId = '11111111-1111-1111-1111-111111111111'; ok = $true; result = @{} }
        }
        'number-requestid' {
            Out-Resp @{ requestId = 12345; ok = $true; result = @{} }
        }
        'array-root' {
            $json = '[1,2]'
            $rb64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($json))
            Write-Output "Bundle(result_b64=$rb64)"
            exit 0
        }
        'big-response' {
            $big = 'x' * 600000
            Out-Resp @{ requestId = $req.requestId; ok = $true; result = @{ blob = $big } }
        }
        'malformed' {
            Write-Output 'not a bundle'
            exit 0
        }
        'empty-stdout' {
            # R33 实测：adb content call 完全无 stdout。
            exit 0
        }
        'blank-stdout' {
            Write-Output ''
            Write-Output '   '
            exit 0
        }
        'malformed-json' {
            # result_b64 指向非法 JSON，调用方不得把解析异常原文（含 payload）回显到 stderr
            $bad = '{broken-json-with-secret-zzz'
            $rb64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($bad))
            Write-Output "Bundle(result_b64=$rb64)"
            exit 0
        }
        'adb-fail' {
            Write-Error 'content call exploded'
            exit 9
        }
        'hang' {
            Start-Sleep -Seconds 30
            exit 0
        }
        default {
            Write-Error "unknown scenario $scenario"
            exit 2
        }
    }
}

Write-Error "unexpected adb args: $($AdbArgs -join '|')"
exit 2
'@
    $body = $body -replace '__SCENARIO__', [System.Text.RegularExpressions.Regex]::Escape($Scenario)
    $body = $body -replace '\\-', '-'
    Set-Content -LiteralPath $ps1 -Value $body -Encoding utf8
    $cmdBody = "@echo off`r`npwsh -NoLogo -NoProfile -NonInteractive -File `"$ps1`" %*`r`nexit /b %ERRORLEVEL%"
    [System.IO.File]::WriteAllText($cmd, $cmdBody, [System.Text.Encoding]::ASCII)
    return [pscustomobject]@{ Dir = $dir; Adb = $cmd }
}

function New-ArgsFile {
    param([Parameter(Mandatory = $true)] [string]$Json)
    $path = Join-Path ([System.IO.Path]::GetTempPath()) ('fufujiii-args-' + [guid]::NewGuid().ToString('N') + '.json')
    [System.IO.File]::WriteAllText($path, $Json, [System.Text.Encoding]::UTF8)
    return $path
}

# ---------- 基础行为 ----------

$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
$ok = $r.ExitCode -eq 0
$detail = "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"
if ($ok) {
    try {
        $parsed = $r.StdOut | ConvertFrom-Json
        $ok = ($parsed.ok -eq $true -and $parsed.command -eq 'snapshot' -and
               [guid]::TryParse($parsed.requestId, [ref]([guid]::Empty)))
    } catch { $ok = $false; $detail = "stdout 不是 JSON" }
}
Write-Case 'snapshot 无参数成功' $ok $detail

# shizukuSnapshot（debug 只读状态）：同一传输通道，command 保真、空 arguments。
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'shizukuSnapshot'
$ok = $r.ExitCode -eq 0
$detail = "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"
if ($ok) {
    try {
        $parsed = $r.StdOut | ConvertFrom-Json
        $ok = ($parsed.ok -eq $true -and $parsed.command -ceq 'shizukuSnapshot' -and
               $parsed.result.echoedCommand -ceq 'shizukuSnapshot' -and
               [guid]::TryParse($parsed.requestId, [ref]([guid]::Empty)))
    } catch { $ok = $false; $detail = "stdout 不是 JSON" }
}
Write-Case 'shizukuSnapshot 无参数成功且command保真' $ok $detail

# 新命令应沿同一传输保留整数时间和单元素包数组，而非被CLI白名单拒绝。
$argsPath = New-ArgsFile -Json '{"startMs":1735689600000,"endMs":1735693200000,"packageNames":["org.example.app"]}'
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'screenUsage' -ArgumentsPath $argsPath
$ok = $r.ExitCode -eq 0
$detail = "exit=$($r.ExitCode)"
if ($ok) {
    try {
        $parsed = $r.StdOut | ConvertFrom-Json
        $shape = $parsed.result.echoedArgsShape
        $ok = ($parsed.command -ceq 'screenUsage' -and
            $shape.startMs._kind -eq 'scalar' -and $shape.startMs.value -eq 1735689600000 -and
            $shape.endMs._kind -eq 'scalar' -and $shape.endMs.value -eq 1735693200000 -and
            $shape.packageNames._kind -eq 'array' -and $shape.packageNames.count -eq 1 -and
            $shape.packageNames.items[0] -ceq 'org.example.app')
    } catch { $ok = $false }
}
Write-Case 'screenUsage 整数时间与包数组保真' $ok $detail

# ---------- 数组形状保真（R1: Convert-Node return $list 枚举缺陷） ----------

# saveRules rules=[一条]：服务端应收到 array count=1，不是标量对象
$argsPath = New-ArgsFile -Json (@{
    rules = @(@{ id='r-1'; title='中文“引号” space'; kind='avoidApp'; packageName='com.example.app';
                 startsAtMs=0; endsAtMs=60000; enabled=$true; cooldownMinutes=5 })
} | ConvertTo-Json -Depth 16)
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'saveRules' -ArgumentsPath $argsPath
$ok = $r.ExitCode -eq 0
$detail = "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"
if ($ok) {
    try {
        $parsed = $r.StdOut | ConvertFrom-Json
        $shape = $parsed.result.echoedArgsShape.rules
        $ok = ($shape._kind -eq 'array' -and $shape.count -eq 1 -and
               $shape.items[0].title -eq '中文“引号” space')
        if (-not $ok) { $detail = "shape=$($shape | ConvertTo-Json -Compress)" }
    } catch { $ok = $false; $detail = $_.Exception.Message }
}
Write-Case 'saveRules rules=[一条] 保持数组形状' $ok $detail

# commitDraft baseRules=[] + rules=[一条]：空数组不得变 null
$argsPath = New-ArgsFile -Json (@{
    operationId = '7c9e6679-7425-40de-944b-e07fc1f90ae7'
    baseRules   = @()
    rules       = @(@{ id='11111111-2222-3333-4444-555555555555'; title='AI建议'; kind='avoidApp';
                       packageName='com.example.shorts'; startsAtMs=0; endsAtMs=60000;
                       enabled=$false; cooldownMinutes=5 })
} | ConvertTo-Json -Depth 16)
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'commitDraft' -ArgumentsPath $argsPath
$ok = $r.ExitCode -eq 0
$detail = "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"
if ($ok) {
    try {
        $parsed = $r.StdOut | ConvertFrom-Json
        $b = $parsed.result.echoedArgsShape.baseRules
        $rl = $parsed.result.echoedArgsShape.rules
        $ok = ($b._kind -eq 'array' -and $b.count -eq 0 -and
               $rl._kind -eq 'array' -and $rl.count -eq 1)
        if (-not $ok) { $detail = "baseRules=$($b | ConvertTo-Json -Compress) rules=$($rl | ConvertTo-Json -Compress)" }
    } catch { $ok = $false; $detail = $_.Exception.Message }
}
Write-Case 'commitDraft baseRules=[] rules=[一条] 形状保真' $ok $detail

# saveRules rules=[]：空数组不得变 null
$argsPath = New-ArgsFile -Json (@{ rules = @() } | ConvertTo-Json -Depth 8)
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'saveRules' -ArgumentsPath $argsPath
$ok = $r.ExitCode -eq 0
$detail = "exit=$($r.ExitCode)"
if ($ok) {
    try {
        $parsed = $r.StdOut | ConvertFrom-Json
        $shape = $parsed.result.echoedArgsShape.rules
        $ok = ($shape._kind -eq 'array' -and $shape.count -eq 0)
    } catch { $ok = $false; $detail = $_.Exception.Message }
}
Write-Case 'saveRules rules=[] 保持空数组' $ok $detail

# ---------- ArgumentsPath 顶层数组严格拒绝（R1: ConvertFrom-Json 展开缺陷） ----------

$argsPath = New-ArgsFile -Json '[]'
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot' -ArgumentsPath $argsPath
Write-Case 'ArgumentsPath [] 拒绝非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$argsPath = New-ArgsFile -Json '[1]'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot' -ArgumentsPath $argsPath
Write-Case 'ArgumentsPath [1] 拒绝非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$argsPath = New-ArgsFile -Json '[{"a":1}]'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot' -ArgumentsPath $argsPath
Write-Case 'ArgumentsPath [{a:1}] 拒绝非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# ---------- ok/requestId 类型严格（R1） ----------

$fake = New-FakeAdb -Scenario 'ok-string-true'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'ok 字符串true拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'ok-number-1'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'ok 数字1拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'oktrue-noresult'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'ok:true缺result协议错误' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'number-requestid'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'requestId数字拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'bad-requestid'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'requestId不匹配拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'array-root'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case '响应顶层数组拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# ---------- 敏感信息不回显（R1） ----------

# 服务端 ok=false 的 message 含 payload 标记，不得进入 stderr；只允许 code
$fake = New-FakeAdb -Scenario 'okfalse-secret-message'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
$ok = ($r.ExitCode -ne 0 -and $r.StdErr -match 'test_error')
if ($r.StdErr -match 'do-not-echo-payload-xyz') { $ok = $false }
Write-Case 'ok=false 只回显code不回显message' $ok "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# result_b64 指向非法 JSON：stderr 不得含解析异常原文里的 payload 标记
$fake = New-FakeAdb -Scenario 'malformed-json'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
$ok = ($r.ExitCode -ne 0)
if ($r.StdErr -match 'broken-json-with-secret-zzz' -or $r.StdErr -match 'secret-zzz') { $ok = $false }
Write-Case '畸形JSON不泄漏payload' $ok "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# ---------- 其它失败路径 ----------

$fake = New-FakeAdb -Scenario 'adb-fail'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'adb 工具失败非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'runas-fail'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case 'run-as 失败非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$fake = New-FakeAdb -Scenario 'malformed'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case '畸形响应非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# ---------- D4: adb content call 空/空白 stdout → 固定安全错误、非0、stdout无JSON ----------
# 旧实现：Mandatory [string]$AdbStdout 在参数绑定层抛“无法将自变量绑定到参数 'AdbStdout'”，
# 掩盖真实失败。修复后应为固定中文“未收到有效控制响应”，exit 非0，stdout 不输出成功JSON。
foreach ($sc in @('empty-stdout','blank-stdout')) {
    $fake = New-FakeAdb -Scenario $sc
    $r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
    $ok = ($r.ExitCode -ne 0)
    # stderr 必须是固定中文安全提示，不是参数绑定错误
    if ($r.StdErr -notmatch '未收到有效控制响应') { $ok = $false }
    if ($r.StdErr -match '绑定到参数|AdbStdout') { $ok = $false }
    # stdout 不得含成功 JSON（ok:true / requestId 字段）
    if ($r.StdOut -match '"ok"\s*:\s*true' -or $r.StdOut -match 'requestId') { $ok = $false }
    Write-Case "空stdout[$sc]固定错误非0无假成功" $ok "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"
}

$fake = New-FakeAdb -Scenario 'big-response'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot'
Write-Case '响应超512KiB拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

$argsPath = New-ArgsFile -Json (@{ apiKey = 'sk-fake' } | ConvertTo-Json)
$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'aiConfig.set' -ArgumentsPath $argsPath
Write-Case 'apiKey 字段拒绝非0' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# ---------- 超时（R1: Invoke-Adb 有限超时） ----------

$fake = New-FakeAdb -Scenario 'hang'
$before = @(Get-Process pwsh -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -like '*pwsh*' -and $_.CommandLine -like "*fake-adb.ps1*"
})
# 兼容没有 CommandLine 的环境：用 WMI/CIM
if (-not $before) {
    $before = @(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*fake-adb.ps1*' })
}
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$r = Invoke-Control -FakeAdb $fake.Adb -Command 'snapshot' -AdbTimeoutMs 2500
$sw.Stop()
$after = @(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like '*fake-adb.ps1*' })
$ok = ($r.ExitCode -ne 0 -and $sw.Elapsed.TotalSeconds -lt 20 -and $after.Count -eq 0)
Write-Case 'adb 挂起超时非0且无残留' $ok "exit=$($r.ExitCode) elapsed=$([int]$sw.Elapsed.TotalSeconds)s leftover=$($after.Count) err=$($r.StdErr.Trim())"

# ---------- Serial 校验（R1） ----------

$fake = New-FakeAdb -Scenario 'ok'
$r = Invoke-Control -FakeAdb $fake.Adb -Serial "emu`n-5554" -Command 'snapshot'
Write-Case 'Serial 换行拒绝' ($r.ExitCode -ne 0) "exit=$($r.ExitCode) err=$($r.StdErr.Trim())"

# ---------- summary ----------

Write-Host ''
Write-Host "结果: $($script:Passed) passed, $($script:Failed) failed"
if ($script:Failed -gt 0) { exit 1 }
exit 0
