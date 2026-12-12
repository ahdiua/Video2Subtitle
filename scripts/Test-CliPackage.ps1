# 对打好的 Linux、macOS 版 v2s 包做不花钱的检查。测试项目跑的是未裁剪的代码，这里补上裁剪后最容易出问题的路径：
#   命令行解析和帮助、手写设置文件的读取、ffprobe 结果解析、抽音和 VAD（ONNX Runtime）、
#   Vertex 服务账号的凭据解析和 JWT 签名（Google.Apis.Auth 靠 Newtonsoft 反射）。
# 用法：./scripts/Test-CliPackage.ps1 -Package <解压出的 v2s-<版本>-<运行时> 目录> [-Version 1.2.3]
# 需要 ffmpeg。不发付费请求：密钥是假值，费用上限为 0，Vertex 的令牌请求发到本机一个没人监听的端口。
param(
    [Parameter(Mandatory)] [string] $Package,
    [string] $Version
)
$ErrorActionPreference = 'Stop'
if ($IsWindows) { throw '只用于 Linux、macOS 包：Windows 上没法把设置目录换到临时目录' }
$v2s = Join-Path (Resolve-Path $Package).Path 'v2s'
if (-not (Test-Path $v2s)) { throw "找不到 $v2s" }

$work = Join-Path ([IO.Path]::GetTempPath()) "v2s-package-test-$PID"
New-Item -ItemType Directory -Force (Join-Path $work 'home') | Out-Null
$start = Get-Location
$failures = [Collections.Generic.List[string]]::new()

function Invoke-V2s([string[]] $Arguments) {
    $text = & $v2s @Arguments 2>&1 | Out-String
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = $text }
}

function Assert-Check([string] $Name, [bool] $Ok, [string] $Detail) {
    if ($Ok) { Write-Host "通过  $Name"; return }
    Write-Host "失败  $Name"
    if ($Detail) { $Detail.TrimEnd() -split "`n" | Select-Object -Last 15 | ForEach-Object { Write-Host "      $_" } }
    $failures.Add($Name)
}

try {
    Set-Location $work
    # 全新 HOME：设置和项目都落在临时目录。去掉本机可能有的真实密钥，OR_API 用假值（费用上限为 0，不会发出去）。
    $env:HOME = Join-Path $work 'home'
    foreach ($name in 'LOCALAPPDATA', 'XDG_DATA_HOME', 'XDG_CONFIG_HOME', 'GOOGLE_APPLICATION_CREDENTIALS', 'GEMINI_API_KEY', 'V2S_LANG', 'DOTNET_ROOT') {
        Remove-Item "env:$name" -ErrorAction SilentlyContinue
    }
    $env:OR_API = 'v2s-package-test'

    $r = Invoke-V2s '--version'
    Assert-Check '--version' ($r.Code -eq 0 -and (-not $Version -or $r.Text.Trim().StartsWith($Version))) $r.Text

    # 每个子命令的帮助都能生成（System.CommandLine 被裁剪）
    $commands = 'doctor', 'probe', 'extract', 'transcribe', 'llm ping', 'llm models', 'split', 'eval split', 'analyze',
        'translate', 'proofread', 'batch status', 'batch cancel', 'batch abandon', 'retranslate', 'run', 'export'
    $bad = foreach ($command in $commands) {
        $r = Invoke-V2s (($command -split ' ') + '--help')
        if ($r.Code -ne 0 -or -not $r.Text.Contains("v2s $command")) { $command }
    }
    Assert-Check "子命令帮助（$($commands.Count) 个）" (-not $bad) ($bad -join '、')

    # 假的 Vertex 服务账号：私钥现生成，令牌地址指向下面在本机起的假令牌服务
    $probePort = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $probePort.Start(); $port = $probePort.LocalEndpoint.Port; $probePort.Stop()
    $tokenUri = "http://127.0.0.1:$port/token"
    $clientEmail = 'test@v2s-package-test.iam.gserviceaccount.com'
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    $account = Join-Path $work 'service-account.json'
    [ordered]@{
        type = 'service_account'; project_id = 'v2s-package-test'; private_key_id = '0'
        private_key = $rsa.ExportPkcs8PrivateKeyPem(); client_email = $clientEmail; client_id = '0'; token_uri = $tokenUri
    } | ConvertTo-Json | Set-Content -Encoding utf8NoBOM $account

    # 仅用临时程序测试订阅 CLI，与真实账号隔离。覆盖双向 stdio、JSONL 和严格 Schema。
    $mockCodex = Join-Path $work 'codex'
    $mockAgy = Join-Path $work 'agy'
    $mock = @'
#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
if ($args[0] -eq '--version') { '1.5.29'; exit 0 }
if ($args[0] -eq 'login') { [Console]::Error.WriteLine('Logged in using ChatGPT'); exit 0 }
if ($args[0] -eq 'app-server') {
    while ($null -ne ($line = [Console]::ReadLine())) {
        $request = ConvertFrom-Json -InputObject $line
        if ($request.method -eq 'initialized') { continue }
        $data = switch ($request.method) {
            'initialize' { '{}' }
            'model/list' { '{"data":[{"model":"gpt-demo"}]}' }
            'account/rateLimits/read' { '{"rateLimits":{"primary":{"usedPercent":15,"windowDurationMins":10080,"resetsAt":1800000000}}}' }
            default { exit 2 }
        }
        [Console]::WriteLine('{"id":' + $request.id + ',"result":' + $data + '}')
    }
    exit 0
}
$body = [Console]::In.ReadToEnd()
if (!$body.Contains('おはよう')) { exit 3 }
$json = '{"items":[{"id":1,"zh":"早","src_fix":null},{"id":2,"zh":"等等","src_fix":null},{"id":3,"zh":"明天见","src_fix":null}]}'
if ($args -contains 'exec' -and $args -contains '--output-schema') {
    @{type='item.completed';item=@{type='agent_message';text=$json}} | ConvertTo-Json -Compress
    '{"type":"turn.completed","usage":{"input_tokens":30,"output_tokens":15,"reasoning_output_tokens":5}}'
} elseif ($args -contains '--agent' -and (Test-Path -LiteralPath '.agents/agents/v2s-translator/agent.md')) {
    '{"event":"result","result":{"status":"SUCCESS","structured_output":' + $json + '}}'
} else { exit 4 }
'@
    foreach ($mockPath in $mockCodex, $mockAgy) {
        [IO.File]::WriteAllText($mockPath, $mock.ReplaceLineEndings("`n"))
        [IO.File]::SetUnixFileMode($mockPath, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserExecute)
    }

    # 手写设置文件：各节都写，后面的命令靠它们才能按预期运行
    $settingsDir = Join-Path $env:HOME '.local/share/Video2Subtitle'
    if ($IsMacOS) { $settingsDir = Join-Path $env:HOME 'Library/Application Support/Video2Subtitle' }
    New-Item -ItemType Directory -Force $settingsDir | Out-Null
    $projects = Join-Path $work 'projects'
    [ordered]@{
        proxy = @{ mode = 'None'; address = '' }
        projectsRoot = $projects
        codex = @{ codexPath = $mockCodex; timeoutSeconds = 20 }
        antigravity = @{ agyPath = $mockAgy; timeoutSeconds = 20 }
        translate = @{ provider = 'OpenRouter'; model = 'google/gemini-4-argon'; thinkingLevel = 'MEDIUM' }
        analyze = @{ provider = 'OpenRouter'; model = 'google/gemini-4-argon'; thinkingLevel = 'MEDIUM' }
        split = @{ provider = 'OpenRouter'; model = 'google/gemini-3.5-flash-lite'; thinkingLevel = 'MINIMAL' }
        openAiCompatible = @{ baseUrl = 'http://127.0.0.1:9/v1' }
        vertex = @{ credentialsPath = $account; location = 'global'; fallbackLocations = @() }
    } | ConvertTo-Json | Set-Content -Encoding utf8NoBOM (Join-Path $settingsDir 'settings.json')

    $r = Invoke-V2s 'doctor'
    Assert-Check 'doctor 读到手写设置' ($r.Code -eq 0 -and $r.Text.Contains('OR_API：已设置') -and -not $r.Text.Contains('尚未填写')) $r.Text

    $r = Invoke-V2s 'llm', 'models', '--provider', 'codex'
    Assert-Check 'Codex 模型列表（离线）' ($r.Code -eq 0 -and $r.Text.Contains('gpt-demo')) $r.Text
    foreach ($route in 'codex:gpt-demo:LOW', 'antigravity:gemini-demo:LOW') {
        $r = Invoke-V2s 'llm', 'ping', '--route', $route
        Assert-Check "订阅 CLI 结构化输出（离线） $route" ($r.Code -eq 0 -and $r.Text.Contains('明天见')) $r.Text
    }

    # 6 秒的测试视频：黑屏加正弦音
    $sample = Join-Path $work 'sample.mkv'
    & ffmpeg -v error -y -f lavfi -i 'sine=frequency=440:duration=6' -f lavfi -i 'color=c=black:s=160x90:r=5:d=6' `
        -shortest -c:v ffv1 -c:a flac $sample
    if ($LASTEXITCODE -ne 0) { throw 'ffmpeg 生成测试视频失败' }

    $r = Invoke-V2s 'probe', $sample
    Assert-Check 'probe 解析 ffprobe 输出' ($r.Code -eq 0 -and $r.Text.Contains('音轨（1）')) $r.Text

    # 费用上限为 0：抽音、VAD 照常跑完，到语音识别前停下
    $r = Invoke-V2s 'run', $sample, '--max-cost', '0'
    $vad = @(Get-ChildItem -Recurse -File -Filter 'vad*' $projects -ErrorAction SilentlyContinue)
    Assert-Check '抽音和 VAD（ONNX Runtime），项目建在设置的 projectsRoot 下' ($r.Code -ne 0 -and $r.Text.Contains('Vad 完成') -and
        $r.Text.Contains('预算为零') -and $vad.Count -gt 0) $r.Text

    # Vertex：本机假令牌服务收下 JWT 换令牌请求，回 400 错误
    $listener = [Net.HttpListener]::new()
    $listener.Prefixes.Add("http://127.0.0.1:$port/")
    $listener.Start()
    $job = Start-ThreadJob -ArgumentList $listener -ScriptBlock {
        param($listener)
        $reply = [Text.Encoding]::UTF8.GetBytes('{"error":"invalid_grant","error_description":"v2s package test"}')
        while ($listener.IsListening) {
            try { $context = $listener.GetContext() } catch { break }
            [IO.StreamReader]::new($context.Request.InputStream).ReadToEnd()
            $context.Response.StatusCode = 400
            $context.Response.ContentType = 'application/json'
            $context.Response.OutputStream.Write($reply, 0, $reply.Length)
            $context.Response.Close()
        }
    }
    try { $r = Invoke-V2s 'llm', 'ping', '--route', 'vertex:gemini-3.5-flash-lite', '--location', 'global' }
    finally { $listener.Stop() }
    $bodies = @(Receive-Job $job -Wait -AutoRemoveJob)
    # 核对请求里的 JWT：签名能用对应的公钥验过，签发人和权限范围正确
    $signed = $false
    if ($bodies.Count -gt 0) {
        $form = @{}
        foreach ($pair in $bodies[0] -split '&') { $k, $v = $pair -split '=', 2; $form[$k] = [Uri]::UnescapeDataString($v) }
        $parts = "$($form['assertion'])" -split '\.'
        if ($parts.Count -eq 3) {
            function ConvertFrom-Base64Url([string] $s) {
                $s = $s.Replace('-', '+').Replace('_', '/'); [Convert]::FromBase64String($s.PadRight($s.Length + (4 - $s.Length % 4) % 4, '='))
            }
            $claims = [Text.Encoding]::UTF8.GetString((ConvertFrom-Base64Url $parts[1])) | ConvertFrom-Json
            # 受众固定是 Google 的令牌地址，不随 token_uri 变
            $signed = $rsa.VerifyData([Text.Encoding]::ASCII.GetBytes("$($parts[0]).$($parts[1])"), (ConvertFrom-Base64Url $parts[2]),
                [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1) -and
                $claims.iss -eq $clientEmail -and "$($claims.scope)".Contains('cloud-platform')
        }
    }
    Assert-Check 'Vertex 服务账号：读凭据、签 JWT、换令牌' ($signed -and $r.Code -ne 0 -and $r.Text.Contains('换取访问令牌失败')) `
        "收到 $($bodies.Count) 个请求`n$($r.Text)"
}
finally {
    Set-Location $start
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
if ($failures.Count) { throw "包检查失败：$($failures -join '、')" }
Write-Host '包检查全部通过'
# 最后一条 v2s 命令按预期以非零退出；GitHub Actions 的 pwsh 步骤结束时会 exit $LASTEXITCODE，这里显式归零
exit 0
