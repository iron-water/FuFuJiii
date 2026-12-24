<#
.SYNOPSIS
  FuFuJiii 开发版直接控制（ADB content call）客户端。

.DESCRIPTION
  按 docs/operations/dev-tooling.md（历史原契约 docs/archive/history/DEBUG-CONTROL-CONTRACT-legacy.md，起点 581fb4a）调用开发版 DebugControl provider。
  不点击、不用 GUI；不安装、不启动 AVD、不授予权限、不联网。
  依赖：已安装的 debug 包、设备在线且可 run-as、开发者已按要求授予权限。

.NOTES
  -Serial 必填（拒绝控制字符/换行）；-AdbPath 指向**可执行文件**。
  测试时用包装可执行（如 fake-adb.cmd -> pwsh -File fake-adb.ps1），不支持直接传 .ps1。
#>
#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Serial,

    [Parameter(Mandatory = $true)]
    [ValidateSet(
        'snapshot',
        'shizukuSnapshot',
        'apps',
        'screenUsage',
        'saveRules',
        'feedback',
        'commitDraft',
        'setEnabled',
        'aiConfig.get',
        'aiConfig.set'
    )]
    [string]$Command,

    # UTF-8 JSON 文件。顶层必须是 JSON 对象；无参数时省略或传 {}。
    [string]$ArgumentsPath,

    # adb 可执行文件或包装可执行（.exe/.cmd/.bat）路径；默认 'adb'（PATH）。
    [string]$AdbPath = 'adb',

    # 单次 adb 调用超时毫秒；默认 30000。测试可传更短值。
    [ValidateRange(500, 600000)]
    [int]$AdbTimeoutMs = 30000
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:DebugPackage = 'com.mindful.android.fufujiii.debug'
$script:CallUri = "content://$($script:DebugPackage).debugcontrol"
$script:MaxRequestBytes = 64 * 1024
# 响应 result_b64 解码后 UTF-8 JSON 的最大长度，防异常大响应。
$script:MaxResponseBytes = 512 * 1024
$script:SecretFieldPattern = '(?i)api[_-]?key|secret|token|password|passwd|authorization|credential'
$script:RunAsUserArg = '--user'

# ---------- JSON 规范化：禁止 PowerShell 输出管道枚举导致数组被展开 ----------
# ConvertTo-Json 在 PS7 对 OrderedDictionary/PSCustomObject 的嵌套深度与类型不稳定；
# 统一转为 System.Text.Json 可序列化的纯 Dictionary/List/标量。
# 关键：数组必须用 ,$list 或显式 [object[]] 返回，避免 `return $list` 被枚举成 null/标量。

Add-Type -AssemblyName System.Text.Json

function Convert-JsonNode {
    param($Node)

    if ($null -eq $Node) { return $null }

    if ($Node -is [System.Collections.IDictionary]) {
        $map = [System.Collections.Generic.Dictionary[string, object]]::new(
            [System.StringComparer]::Ordinal)
        foreach ($key in $Node.Keys) {
            $map[[string]$key] = Convert-JsonNode $Node[$key]
        }
        return $map
    }

    # IEnumerable 但非 string：转成 object[] 并用一元逗号阻止枚举展开。
    if ($Node -is [System.Collections.IEnumerable] -and $Node -isnot [string]) {
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($item in $Node) {
            $list.Add((Convert-JsonNode $item))
        }
        # 一元逗号：把整个 List 作为单个返回值，不枚举其元素。
        return , $list
    }

    if ($Node -is [pscustomobject] -and -not ($Node -is [ValueType])) {
        $map = [System.Collections.Generic.Dictionary[string, object]]::new(
            [System.StringComparer]::Ordinal)
        foreach ($prop in $Node.PSObject.Properties) {
            $map[$prop.Name] = Convert-JsonNode $prop.Value
        }
        return $map
    }

    return $Node
}

function ConvertTo-SafeJson {
    param([Parameter(Mandatory = $true)] $Value)

    $options = [System.Text.Json.JsonSerializerOptions]::new()
    $options.MaxDepth = 64
    try {
        $normalized = Convert-JsonNode $Value
        return [System.Text.Json.JsonSerializer]::Serialize($normalized, $options)
    }
    catch {
        throw 'JSON 序列化失败。'
    }
}

function Get-ObjectProperties {
    param([Parameter(Mandatory = $true)] $InputObject)

    $pairs = [System.Collections.Generic.List[object]]::new()
    if ($InputObject -is [System.Collections.IDictionary]) {
        foreach ($key in $InputObject.Keys) {
            $pairs.Add([pscustomobject]@{ Name = [string]$key; Value = $InputObject[$key] })
        }
        return $pairs
    }
    if ($InputObject -is [psobject] -and -not ($InputObject -is [ValueType]) -and
        -not ($InputObject -is [string]) -and -not ($InputObject -is [System.Collections.IEnumerable])) {
        foreach ($prop in $InputObject.PSObject.Properties) {
            $pairs.Add([pscustomobject]@{ Name = $prop.Name; Value = $prop.Value })
        }
        return $pairs
    }
    return $pairs
}

function Test-ForbiddenSecretFields {
    param([Parameter(Mandatory = $true)] $Node, [Parameter(Mandatory = $true)] [string]$Path)

    if ($null -eq $Node) { return }
    if ($Node -is [System.Collections.IDictionary]) {
        foreach ($key in $Node.Keys) {
            $name = [string]$key
            if ($name -match $script:SecretFieldPattern) {
                throw "arguments 字段 '$Path.$name' 疑似密钥/凭证字段，按协议拒绝发送。"
            }
            Test-ForbiddenSecretFields -Node $Node[$key] -Path "$Path.$name"
        }
        return
    }
    if ($Node -is [System.Collections.IEnumerable] -and $Node -isnot [string]) {
        $i = 0
        foreach ($item in $Node) {
            Test-ForbiddenSecretFields -Node $item -Path "$Path[$i]"
            $i++
        }
        return
    }
    if ($Node -is [psobject] -and -not ($Node -is [ValueType]) -and -not ($Node -is [string])) {
        foreach ($prop in $Node.PSObject.Properties) {
            if ($prop.Name -match $script:SecretFieldPattern) {
                throw "arguments 字段 '$Path.$($prop.Name)' 疑似密钥/凭证字段，按协议拒绝发送。"
            }
            Test-ForbiddenSecretFields -Node $prop.Value -Path "$Path.$($prop.Name)"
        }
    }
}

function Get-CommandArguments {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return [ordered]@{}
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "ArgumentsPath 不存在或不是文件: $Path"
    }

    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    if ([string]::IsNullOrWhiteSpace($raw)) {
        throw "ArgumentsPath 文件为空，必须提供 JSON 对象或 {}: $Path"
    }

    # 关键：ConvertFrom-Json 会把顶层数组枚举展开（[]->null、[x]->标量、..[..]->数组）。
    # 用 -NoEnumerate 保留真实顶层类型，再严格判断“必须是对象”。
    $parsed = $null
    try {
        $parsed = $raw | ConvertFrom-Json -Depth 64 -NoEnumerate -ErrorAction Stop
    }
    catch {
        throw 'ArgumentsPath 不是合法 JSON。'
    }

    $isObject = ($null -ne $parsed) -and (
        ($parsed -is [System.Collections.IDictionary]) -or
        (($parsed -is [pscustomobject]) -and -not ($parsed -is [ValueType]) -and
         -not ($parsed -is [string]) -and -not ($parsed -is [System.Collections.IEnumerable]))
    )
    if (-not $isObject) {
        throw 'ArgumentsPath 顶层必须是 JSON 对象（允许 {}），不允许数组/标量/null。'
    }

    Test-ForbiddenSecretFields -Node $parsed -Path 'arguments'
    return $parsed
}

function Invoke-Adb {
    param([Parameter(Mandatory = $true)] [string[]]$AdbArgs)

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $AdbPath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    foreach ($arg in $AdbArgs) { [void]$psi.ArgumentList.Add($arg) }

    $proc = $null
    try {
        $proc = [System.Diagnostics.Process]::Start($psi)
        if ($null -eq $proc) { throw '进程创建返回 null。' }

        # stdout/stderr 都异步读，避免任一侧缓冲填满阻塞。
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()

        $exited = $proc.WaitForExit($AdbTimeoutMs)
        if (-not $exited) {
            # 只终止本次调用的 adb 子进程，不做全局清理。
            try { $proc.Kill($true) } catch {}
            $proc.WaitForExit()
            throw "adb 调用超时（${AdbTimeoutMs}ms）。"
        }

        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdout
            StdErr   = $stderr
        }
    }
    catch {
        # 只回显固定/本地异常文案；adb stderr 不逐字回显。
        if ($_.Exception.Message -match 'adb 调用超时') { throw }
        throw "adb 调用失败（$AdbPath）。"
    }
    finally {
        if ($null -ne $proc) { $proc.Dispose() }
    }
}

function Test-AdbReady {
    $probe = Invoke-Adb -AdbArgs @('-s', $Serial, 'get-state')
    if ($probe.ExitCode -ne 0) {
        throw "adb get-state 失败（exit $($probe.ExitCode)）。设备离线、未授权或 serial 不存在：$Serial"
    }
    if (($probe.StdOut -replace '\s', '') -ne 'device') {
        throw "设备 $Serial 状态不是 device（实际: $($probe.StdOut.Trim())）。"
    }

    $runAs = Invoke-Adb -AdbArgs @(
        '-s', $Serial, 'shell',
        'run-as', $script:DebugPackage, $script:RunAsUserArg, '0', 'true'
    )
    if ($runAs.ExitCode -ne 0) {
        throw "run-as 检查失败（exit $($runAs.ExitCode)）。需已安装的 debuggable 包 $($script:DebugPackage)；不自动安装/授权。"
    }
}

function Invoke-DebugControlCall {
    param(
        [Parameter(Mandatory = $true)] [string]$RequestId,
        [Parameter(Mandatory = $true)] [string]$Cmd,
        [Parameter(Mandatory = $true)] $Arguments
    )

    $requestJson = ConvertTo-SafeJson -Value ([ordered]@{
        requestId = $RequestId
        command   = $Cmd
        arguments = $Arguments
    })
    $requestBytes = [System.Text.Encoding]::UTF8.GetBytes($requestJson)
    if ($requestBytes.Length -gt $script:MaxRequestBytes) {
        throw "请求超过 64KiB（$($requestBytes.Length) bytes），按协议拒绝发送。"
    }
    $requestB64 = [Convert]::ToBase64String($requestBytes)

    $call = Invoke-Adb -AdbArgs @(
        '-s', $Serial,
        'shell', 'content', 'call',
        '--uri', $script:CallUri,
        '--method', 'execute',
        '--arg', $requestB64
    )
    if ($call.ExitCode -ne 0) {
        throw "adb content call 失败（exit $($call.ExitCode)）。"
    }
    return $call.StdOut
}

function ConvertFrom-ResultB64 {
    # [AllowEmptyString]：adb content call 可能返回完全空 stdout（R33 实测）。
    # 不能依赖 Mandatory 参数绑定层拦截空串——那会产生“无法将自变量绑定到参数
    # 'AdbStdout'”这类与协议无关的绑定错误，掩盖真实失败。空/空白 stdout 在函数体
    # 内显式判为“未收到有效控制响应”，进入统一的协议错误路径（exit 非 0、stdout 无 JSON）。
    param([Parameter(Mandatory = $true)] [AllowEmptyString()] [string]$AdbStdout)

    if ([string]::IsNullOrWhiteSpace($AdbStdout)) {
        throw '未收到有效控制响应（adb content call 返回空输出）。'
    }

    $trimmed = $AdbStdout.Trim()
    if ($trimmed -notmatch 'result_b64=([A-Za-z0-9+/=]+)') {
        throw '设备响应缺少 result_b64（畸形响应）。'
    }
    $bytes = $null
    try {
        $bytes = [Convert]::FromBase64String($Matches[1])
    }
    catch {
        throw 'result_b64 不是合法 base64。'
    }
    if ($bytes.Length -gt $script:MaxResponseBytes) {
        throw "响应超过 512KiB（$($bytes.Length) bytes），按协议拒绝。"
    }

    $jsonText = [System.Text.Encoding]::UTF8.GetString($bytes)
    $parsed = $null
    try {
        # -NoEnumerate 保留真实顶层类型；异常消息固定，不回显原始 payload。
        $parsed = $jsonText | ConvertFrom-Json -Depth 64 -NoEnumerate -ErrorAction Stop
    }
    catch {
        throw 'result_b64 解码后不是合法 JSON。'
    }

    # 响应顶层必须是对象
    $isObject = ($null -ne $parsed) -and (
        ($parsed -is [System.Collections.IDictionary]) -or
        (($parsed -is [pscustomobject]) -and -not ($parsed -is [ValueType]) -and
         -not ($parsed -is [string]) -and -not ($parsed -is [System.Collections.IEnumerable]))
    )
    if (-not $isObject) {
        throw '响应顶层必须是 JSON 对象。'
    }
    return $parsed
}

function Assert-Response {
    param(
        [Parameter(Mandatory = $true)] $Response,
        [Parameter(Mandatory = $true)] [string]$ExpectedRequestId
    )

    $props = @{}
    foreach ($p in (Get-ObjectProperties -InputObject $Response)) { $props[$p.Name] = $p.Value }

    # requestId 必须是 string 且精确相等，不允许数字转 string 兼容。
    if (-not $props.ContainsKey('requestId') -or
        -not ($props['requestId'] -is [string]) -or
        -not [string]::Equals($props['requestId'], $ExpectedRequestId,
            [System.StringComparison]::Ordinal)) {
        throw '响应 requestId 与请求不一致。'
    }

    if (-not $props.ContainsKey('ok')) { throw '响应缺少 ok 字段。' }
    # ok 必须是 bool；字符串 'true' / 数字 1 不得当成功。
    if (-not ($props['ok'] -is [bool])) {
        throw '响应 ok 字段不是布尔值。'
    }

    if ($props['ok'] -eq $true) {
        # ok:true 必须带 result 字段（可以是 {}），缺字段是协议错误。
        if (-not $props.ContainsKey('result')) {
            throw '响应 ok=true 但缺少 result 字段。'
        }
        return $props['result']
    }

    # ok=false：只回显 error.code，不信任服务端 message（可能携带请求内容）。
    $code = 'unknown_error'
    if ($props.ContainsKey('error') -and $null -ne $props['error']) {
        $errProps = @{}
        foreach ($p in (Get-ObjectProperties -InputObject $props['error'])) { $errProps[$p.Name] = $p.Value }
        if ($errProps.ContainsKey('code') -and $errProps['code'] -is [string] -and
            $errProps['code'] -match '^[a-z_][a-z0-9_]{0,63}$') {
            $code = $errProps['code']
        }
    }
    throw "服务端错误 [$code]"
}

try {
    # Serial 只允许安全字符：字母数字、点、下划线、中划线、冒号、方括号（IPv6）。
    if ($Serial -notmatch '^[A-Za-z0-9._:\-\[\]]{1,128}$') {
        throw 'Serial 含非法字符（仅允许字母数字 . _ : - [ ]）。'
    }

    if (-not (Get-Command $AdbPath -ErrorAction SilentlyContinue) -and
        -not (Test-Path -LiteralPath $AdbPath -PathType Leaf)) {
        throw "找不到 adb: $AdbPath（用 -AdbPath 指定可执行文件或包装脚本）。"
    }

    $arguments = Get-CommandArguments -Path $ArgumentsPath
    Test-AdbReady

    $requestId = [guid]::NewGuid().ToString()
    $adbStdout = Invoke-DebugControlCall -RequestId $requestId -Cmd $Command -Arguments $arguments
    $response = ConvertFrom-ResultB64 -AdbStdout $adbStdout
    $result = Assert-Response -Response $response -ExpectedRequestId $requestId

    $out = [ordered]@{
        requestId = $requestId
        command   = $Command
        ok        = $true
        result    = $result
    }
    ConvertTo-SafeJson -Value $out
    exit 0
}
catch {
    [Console]::Error.WriteLine("fufujiii-control: $($_.Exception.Message)")
    exit 1
}
