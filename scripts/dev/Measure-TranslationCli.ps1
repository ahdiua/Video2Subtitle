#requires -Version 7.4
<#
.SYNOPSIS
用相同的自编字幕对比三个本机 CLI 的单批翻译开销。默认仅做离线自检。
.EXAMPLE
./scripts/dev/Measure-TranslationCli.ps1 -Live -Case codex-base,codex-system
每个指定方案最多启动一次翻译，会消耗账号额度。结果写入 artifacts/translation-cli/。
#>
[CmdletBinding()]
param(
    [switch]$Live,
    [ValidateSet('codex-base','codex-system','agy-base','agy-agent','agy-finish','agy-text',
        'claude-base','claude-agent','claude-structured','claude-safe','claude-restricted')]
    [string[]]$Case,
    [ValidateRange(20,180)][int]$TimeoutSeconds = 90
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$utf8 = [Text.UTF8Encoding]::new($false)
$schema = '{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"zh":{"type":"string"},"src_fix":{"type":["string","null"]}},"required":["id","zh","src_fix"],"additionalProperties":false}}},"required":["items"],"additionalProperties":false}'
$bible = '{"synopsis":"停电后，两名学生在车站帮旅客赶上最后一班列车。","tone":"日常口语，略带玩笑。","characters":[{"src":"凪","zh":"小凪","gender":"女","notes":"学生"}],"terms":[{"src":"汐見駅","zh":"潮望站","note":"车站专名"},{"src":"灯台号","zh":"灯塔号","note":"列车名"}]}'
$system = [IO.File]::ReadAllText((Join-Path $repo 'src/Video2Subtitle.Core/Translation/Prompts/anime.txt')).ReplaceLineEndings("`n").TrimEnd()
$system = $system.Replace('{language}','简体中文').Replace('{limit}','20').Replace('{bible}',$bible)
$source = @(
    '凪、汐見駅の時計、止まってるよ。'
    'さっきの停電のせいかな。'
    '灯台号、もう出ちゃった？'
    'まだだよ。ほら、電光掲示板。'
    '列車の発射時刻は午後八時です。'
    '今、七時五十三分。あと七分か。'
    '走るなって言ったの、誰だっけ？'
    '私。でも、早歩きは禁止してないよ。'
    'あのおじいさん、切符を落としたみたい。'
    'すみません、これ、落としませんでしたか？'
    '助かったよ。灯台号に乗るんだ。'
    'じゃあ、一緒に行きましょう。'
)
$batch = [ordered]@{
    previous = @([ordered]@{id=40;src='やっと着いたね。';zh='总算到了。'})
    items = @(for ($i=0; $i -lt $source.Count; $i++) {
        [ordered]@{id=41+$i;src=$source[$i];dur=3}
    })
    following = @([ordered]@{id=53;src='ホームは二階です。';dur=2})
    edited = @()
    feedback = $null
}
$userText = $batch | ConvertTo-Json -Depth 6 -Compress

function Test-TranslationAnswer([string]$Json) {
    $valid = $false
    try { $valid = Test-Json -Json $Json -Schema $schema -ErrorAction Stop } catch {}
    $checks = [ordered]@{schema=$valid; ids=$false; validLines=0; terms=0; corrected=$false; extraFixes=0; overLimit=0; kana=0}
    if (!$valid) { return $checks }
    $rows = (ConvertFrom-Json -InputObject $Json -AsHashtable).items
    $index = @{}
    foreach ($row in $rows) {
        if ($row.id -lt 41 -or $row.id -gt 52) { continue }
        $id = [int]$row.id
        if ($index.ContainsKey($id)) { $index[$id] = $null } else { $index[$id] = $row }
        if ($row.zh.Length -gt 20) { $checks.overLimit++ }
        if ($row.zh -match '[ぁ-ゖァ-ヺ]') { $checks.kana++ }
        if ($id -ne 45 -and $null -ne $row.src_fix) { $checks.extraFixes++ }
    }
    foreach ($id in 41..52) {
        if (![string]::IsNullOrWhiteSpace($index[$id].zh)) { $checks.validLines++ }
    }
    $checks.ids = $rows.Count -eq 12 -and $checks.validLines -eq 12
    $checks.corrected = $index[45].src_fix -ceq $source[4].Replace('発射','発車')
    foreach ($pair in @(@(41,'小凪'),@(41,'潮望站'),@(43,'灯塔号'),@(51,'灯塔号'))) {
        if ([string]$index[$pair[0]].zh -clike ('*' + $pair[1] + '*')) { $checks.terms++ }
    }
    return $checks
}

# 每次启动时清除按量计费的环境变量，不修改用户的全局配置。
function New-ProbeProcess([string]$Exe, [string[]]$Flags, [string]$Workspace) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.WorkingDirectory = $Workspace
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.StandardInputEncoding = $info.StandardOutputEncoding = $info.StandardErrorEncoding = $utf8
    foreach ($flag in $Flags) { $info.ArgumentList.Add($flag) }
    foreach ($key in @($info.Environment.Keys)) {
        if ($key -match '^(ANTHROPIC_|CLAUDE_CODE_(?!OAUTH_TOKEN$|GIT_BASH_PATH$)|CLAUDECODE$|CLAUDE_PID$|OR_API$|OPENAI_|CODEX_(?!HOME$)|GEMINI_API_KEY$|GOOGLE_API_KEY$|GOOGLE_APPLICATION_CREDENTIALS$)') {
            [void]$info.Environment.Remove($key)
        }
    }
    $info.Environment['DISABLE_AUTOUPDATER'] = '1'
    $info.Environment['AGY_CLI_DISABLE_AUTO_UPDATE'] = 'true'
    $info.Environment['CLAUDE_CODE_MAX_OUTPUT_TOKENS'] = '32768'
    return [Diagnostics.Process]::Start($info)
}

function Invoke-ProbeCommand([string]$Exe, [string[]]$Flags, [string]$Workspace, [string]$Payload='', [int]$Seconds=25) {
    $timer = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($Seconds))
    $p = New-ProbeProcess $Exe $Flags $Workspace
    $stdout = [Text.StringBuilder]::new()
    $stderr = $p.StandardError.ReadToEndAsync()
    $status = 'ok'
    try {
        if ($Payload) { $p.StandardInput.WriteLine($Payload) }
        $p.StandardInput.Close()
        while ($null -ne ($line = $p.StandardOutput.ReadLineAsync($timer.Token).AsTask().GetAwaiter().GetResult())) {
            [void]$stdout.AppendLine($line)
            if ($Payload -and $line.Contains('"apiKeySource"')) {
                $ev = ConvertFrom-Json -InputObject $line -AsHashtable
                if ($ev.type -eq 'system' -and $ev.subtype -eq 'init' -and $ev.apiKeySource -ne 'none') {
                    $status = 'unexpected-auth'
                    break
                }
            }
        }
        if ($status -eq 'ok') { [void]$p.WaitForExitAsync($timer.Token).GetAwaiter().GetResult() }
    } catch [OperationCanceledException] {
        $status = 'timeout'
    } finally {
        if (!$p.HasExited) { $p.Kill($true); [void]$p.WaitForExit(5000) }
        $code = if ($p.HasExited) { $p.ExitCode } else { -1 }
        $timer.Dispose()
        $p.Dispose()
    }
    $err = if ($stderr.Wait(3000)) { $stderr.Result } else { '' }
    return @{exitCode=$code; stdout=$stdout.ToString(); stderr=$err; status=$status}
}

function Get-ProbeRequest([string]$Name, [string]$Work) {
    $base = Split-Path -Parent $Work
    $file = Join-Path $base 'system.md'
    $format = Join-Path $base 'schema.json'
    [IO.File]::WriteAllText($format,$schema,$utf8)
    $provider = $Name.Split('-')[0]
    switch ($provider) {
        'codex' {
            $model = 'gpt-6.2-astra'
            $flags = @('-a','never','exec','--ignore-user-config','--ephemeral','--skip-git-repo-check',
                '--sandbox','read-only','--json','--output-schema',$format,'-m',$model,
                '-c','web_search="disabled"','-c','model_reasoning_effort="low"','-c','project_doc_max_bytes=0',
                '-c','skills.include_instructions=false','-c','skills.bundled.enabled=false')
            foreach ($feature in 'shell_tool','apps','hooks','plugins','multi_agent','image_generation','view_image') {
                $flags += @('--disable',$feature)
            }
            $instruction = "$system`n`nReturn only the requested JSON. Do not use tools."
            if ($Name -eq 'codex-system') {
                [IO.File]::WriteAllText($file,$instruction,$utf8)
                $flags += @('-c',('model_instructions_file="' + $file.Replace('\','/') + '"'))
                $payload = $userText
            } else { $payload = "$instruction`n`n$userText" }
            $flags += '-'
        }
        'claude' {
            $model = 'sonnet'
            $flags = @('-p','--input-format','stream-json','--output-format','stream-json','--verbose',
                '--no-session-persistence','--setting-sources','','--strict-mcp-config','--disable-slash-commands',
                '--permission-mode','dontAsk','--tools','','--max-turns','8','--model',$model,'--effort','low','--json-schema',$schema)
            $instruction = "$system`n`nReturn the final result by calling the StructuredOutput tool exactly once with data that matches its schema. Do not write the result as plain text."
            if ($Name -in 'claude-agent','claude-structured') {
                $allowed = @()
                if ($Name -eq 'claude-structured') { $allowed += 'StructuredOutput' }
                $agents = @{subtitle=@{description='Translate subtitles';prompt=$instruction;tools=$allowed}} | ConvertTo-Json -Depth 6 -Compress
                $flags += @('--agents',$agents,'--agent','subtitle')
            } else {
                [IO.File]::WriteAllText($file,$instruction,$utf8)
                $flags += @('--system-prompt-file',$file)
                if ($Name -eq 'claude-safe') { $flags += '--safe-mode' }
                if ($Name -eq 'claude-restricted') { $flags += '--restricted' }
            }
            $payload = @{type='user';message=@{role='user';content=$userText}} | ConvertTo-Json -Compress
        }
        'agy' {
            $model = 'gemini-4-hydrogen-low'
            $settings = '{"toolPermission":"strict","permissions":{"deny":["command(*)","write_file(*)","read_file(*)","read_url(*)","execute_url(*)","download_url(*)","mcp(*)"]}}'
            $flags = @('--input-format','stream-json','--output-format','stream-json','--settings',$settings,
                '--disable-slash-commands','--model',$model,'--print-timeout',"$($TimeoutSeconds-5)s")
            $finish = 'Call the finish tool once with the final result matching the supplied JSON schema. Do not use any other tools.'
            if ($Name -ne 'agy-text') { $flags += @('--json-schema',$format) }
            if ($Name -eq 'agy-base') {
                $body = "$finish`n`n[INSTRUCTIONS]`n$system`n`n[INPUT]`n$userText"
            } else {
                $tools = switch ($Name) {
                    'agy-finish' { "tools: [finish]`n" }
                    'agy-text' { "tools: []`n" }
                    default { '' }
                }
                if ($Name -eq 'agy-text') { $finish = "Return only raw JSON matching this schema. Do not use tools. $schema" }
                $agent = "---`nname: v2s-translator`ndescription: Translate subtitle batches`nmainAgent: true`nsubagent: false`n${tools}---`n`n$system`n`n$finish`n"
                $dir = [IO.Directory]::CreateDirectory((Join-Path $Work '.agents/agents/v2s-translator'))
                [IO.File]::WriteAllText((Join-Path $dir.FullName 'agent.md'),$agent,$utf8)
                $flags += @('--agent','v2s-translator')
                $body = $userText
            }
            $payload = @{event='user';message=@{content=$body}} | ConvertTo-Json -Compress
        }
    }
    return @{flags=$flags;payload=$payload;model=$model}
}

function Read-ProbeOutput($Response, $Row) {
    $json = ''
    $steps = @()
    $modelCalls = @()
    $usage = $null
    foreach ($line in $Response.stdout.Split("`n",[StringSplitOptions]::RemoveEmptyEntries)) {
        try { $ev = ConvertFrom-Json -InputObject $line -AsHashtable -Depth 60 -ErrorAction Stop } catch { continue }
        switch ($Row.provider) {
            'codex' {
                if ($ev.type -eq 'item.completed') {
                    $steps += $ev.item.type
                    if ($ev.item.type -eq 'agent_message') { $json=$ev.item.text }
                }
                if ($ev.type -eq 'turn.completed') {
                    $Row.completed = $true
                    $usage = $ev.usage
                    $Row.turns++
                }
            }
            'claude' {
                if ($ev.type -eq 'system' -and $ev.subtype -eq 'init') {
                    $Row.toolCount = $ev.tools.Count
                    $Row.agentListed = 'subtitle' -in $ev.agents
                }
                if ($ev.type -eq 'assistant') {
                    if ($ev.message.model -like 'claude-*') { $Row.model=$ev.message.model }
                    if ($ev.message.id) { $modelCalls += $ev.message.id }
                    foreach ($block in $ev.message.content) { if ($block.type -eq 'tool_use') { $steps += $block.name } }
                }
                if ($ev.type -eq 'rate_limit_event') {
                    $q = $ev.rate_limit_info.unifiedWindows
                    if ($q) { $Row.quotaUsed = @($q.five_hour.utilization,$q.seven_day.utilization) }
                }
                if ($ev.type -eq 'result') {
                    $Row.completed = $ev.subtype -eq 'success' -and !$ev.is_error
                    $usage = $ev.usage
                    $Row.turns = $ev.num_turns
                    if ($null -ne $ev.structured_output) {
                        $json = $ev.structured_output | ConvertTo-Json -Compress -Depth 10
                        $Row.native = $true
                    }
                }
            }
            'agy' {
                if ($ev.event -eq 'init') {
                    if ($ev.init.model) { $Row.model=$ev.init.model }
                    $Row.conversation = $ev.conversation_id ?? $ev.init.conversation_id
                }
                if ($ev.event -eq 'step_update' -and $ev.step_update.state -eq 'DONE') {
                    $step=$ev.step_update
                    $steps += if ($step.step_type -eq 'tool') { $step.tool_name } else { $step.step_type }
                }
                if ($ev.event -eq 'result') {
                    $r=$ev.result
                    $Row.conversation = $r.conversation_id ?? $ev.conversation_id ?? $Row.conversation
                    $Row.completed = $r.status -eq 'SUCCESS'
                    $usage=$r.usage
                    $Row.turns=$r.num_turns
                    if ($null -ne $r.structured_output) {
                        $json = $r.structured_output | ConvertTo-Json -Compress -Depth 10
                        $Row.native = $true
                    } else { $json=$r.response }
                }
            }
        }
    }
    if ($modelCalls) { $Row.assistantMessages = @($modelCalls | Sort-Object -Unique).Count }
    $Row.steps = $steps
    # Input 含缓存读取，Claude 还包括缓存写入。思考已含在输出中，不能重复累计。
    if ($usage -and $null -ne $usage.input_tokens) {
        $out = [long]$usage.output_tokens
        $think = $null
        $inTokens = [long]$usage.input_tokens
        switch ($Row.provider) {
            'codex' { $cache=$usage.cached_input_tokens; $think=$usage.reasoning_output_tokens }
            'claude' {
                $cache=$usage.cache_read_input_tokens
                $Row.cacheWrite=$usage.cache_creation_input_tokens
                $inTokens += $Row.cacheWrite + $cache
                $think=$usage.output_tokens_details.thinking_tokens
            }
            'agy' {
                $cache=$usage.cache_read_tokens
                $think=$usage.thinking_tokens
                $Row.reportedTotal=$usage.total_tokens
                if ($think -gt 0 -and ($out -lt $think -or $usage.total_tokens -notin @(($inTokens+$out),($inTokens+$cache+$out)))) {
                    $out+=$think
                }
                $inTokens+=$cache
            }
        }
        $Row.input=$inTokens
        $Row.cached=$cache
        $Row.outputIncludingReasoning=$out
        $Row.reasoning=$think
        $Row.total=$inTokens+$out
    }
    $Row.checks = Test-TranslationAnswer $json
    $Row.accepted = $Row.completed -and $Response.status -eq 'ok' -and $Response.exitCode -eq 0 -and $Row.checks.ids
    if ($Row.provider -eq 'codex') { $Row.native=$Row.checks.schema -and $Row.completed }
    if ($Row.checks.schema) { $Row.items = (ConvertFrom-Json -InputObject $json -AsHashtable).items }
    if (!$Row.completed) {
        $text = $Response.stderr + $Response.stdout
        $Row.error = switch -Regex ($text) {
            'quota|rate.limit|usage.limit' { 'quota/limit';break }
            'not found|unknown agent|invalid agent' { 'not-found';break }
            'invalid argument|unexpected argument|unknown option|flag provided|cannot be used' { 'flags';break }
            'network|timed out|connect|stream disconnected' { 'network';break }
            default { 'no-success' }
        }
    }
}

function Get-AgyQuota([string]$Exe,[string]$Work) {
    $result = Invoke-ProbeCommand $Exe @('usage','--json') $Work
    $info = $result.stdout | ConvertFrom-Json
    $group = $info.command.data.groups | Where-Object name -eq 'Gemini Models'
    if ($info.status -ne 'SUCCESS' -or !$group.buckets) { throw '无法核实 agy 登录及 Gemini 额度' }
    $quota = @{}
    foreach ($b in $group.buckets) { $quota[$b.window]=$b.remaining_fraction }
    return $quota
}

function Remove-ProbeDirectory([IO.DirectoryInfo]$Dir,[string]$Parent) {
    if (!$Dir.Exists) { return }
    $actual = (Resolve-Path -LiteralPath $Dir.FullName).ProviderPath
    $rootPath = (Resolve-Path -LiteralPath $Parent).ProviderPath.TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($actual) -ne $rootPath -or $actual -ne $Dir.FullName -or $Dir.LinkType) {
        throw '临时目录不匹配，跳过清理'
    }
    Remove-Item -LiteralPath $actual -Recurse -Force
}

function Invoke-TranslationProbe([string]$Name) {
    $provider = $Name.Split('-')[0]
    $base = [IO.Directory]::CreateTempSubdirectory('v2s-measure-')
    $work = [IO.Directory]::CreateDirectory((Join-Path $base.FullName 'work')).FullName
    $row = [ordered]@{name=$Name;provider=$provider;completed=$false;native=$false;turns=0}
    try {
        $request = Get-ProbeRequest $Name $work
        $row.model = $request.model
        if (!$Live) { return }
        $exe = (Get-Command $provider -CommandType Application | Select-Object -First 1).Source
        if (!$exe -or ($IsWindows -and !$exe.EndsWith('.exe'))) { throw "找不到可执行文件 $provider" }
        $version = Invoke-ProbeCommand $exe @('--version') $work
        $row.version = [regex]::Match($version.stdout,'\d+\.\d+\.\d+').Value
        switch ($provider) {
            'codex' {
                $auth=Invoke-ProbeCommand $exe @('login','status') $work
                if ($auth.exitCode -or ($auth.stdout+$auth.stderr) -notmatch 'Logged in (using|with) ChatGPT') { throw '需要 ChatGPT 登录' }
            }
            'claude' {
                $auth=(Invoke-ProbeCommand $exe @('auth','status','--json') $work).stdout | ConvertFrom-Json
                if (!$auth.loggedIn -or $auth.authMethod -ne 'claude.ai' -or $auth.apiProvider -ne 'firstParty') { throw '需要 Claude 订阅登录' }
            }
            'agy' {
                $help=Invoke-ProbeCommand $exe @('--help') $work
                if (($help.stderr+$help.stdout) -notmatch '--settings\b') { throw 'agy 版本缺少 --settings' }
                $row.remainingBefore=Get-AgyQuota $exe $work
                if ($row.remainingBefore['5h'] -le 0 -or $row.remainingBefore.weekly -le 0) { throw 'Gemini 额度不足' }
                if ($Name -ne 'agy-base') {
                    # 1.5.29 的列表可能为空，仍按 --agent 实测并检查只有提示词里才有的指定译名。
                    $list=Invoke-ProbeCommand $exe @('agents') $work
                    $row.agentListed = ($list.stdout+$list.stderr) -match 'v2s-translator'
                }
            }
        }
        $row.started=[DateTimeOffset]::UtcNow.ToString('o')
        $timer=[Diagnostics.Stopwatch]::StartNew()
        $response=Invoke-ProbeCommand $exe $request.flags $work $request.payload $TimeoutSeconds
        $row.elapsedMs=$timer.ElapsedMilliseconds
        $row.status=$response.status
        $row.exitCode=$response.exitCode
        try { Read-ProbeOutput $response $row } finally {
            $id=$row.conversation
            $row.Remove('conversation')
            $guid=[guid]::Empty
            if ($provider -eq 'agy' -and [guid]::TryParseExact([string]$id,'D',[ref]$guid)) {
                $clean=Invoke-ProbeCommand $exe @('conversations','clean','--yes',$id) $work
                $row.cleaned=$clean.exitCode -eq 0 -and $clean.stdout -match 'Deleted 1 conversation'
                if ($row.cleaned) {
                    $brain=Join-Path $HOME '.gemini/antigravity-cli/brain'
                    $dir=[IO.DirectoryInfo]::new((Join-Path $brain $id))
                    if ($dir.Exists -and $dir.CreationTimeUtc -ge $base.CreationTimeUtc) { Remove-ProbeDirectory $dir $brain }
                }
            }
        }
        if ($provider -eq 'agy') {
            try { $row.remainingAfter=Get-AgyQuota $exe $work } catch { $row.remainingAfter=$null }
        }
        $outputDir = [IO.Directory]::CreateDirectory((Join-Path $repo 'artifacts/translation-cli'))
        $outFile = Join-Path $outputDir.FullName ("{0}-{1}.json" -f $Name,[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff'))
        [IO.File]::WriteAllText($outFile,($row | ConvertTo-Json -Depth 8),$utf8)
        $row.Remove('items')
        $row | ConvertTo-Json -Depth 6 -Compress
        if ($row.status -eq 'unexpected-auth') { throw '检测到非订阅登录，已停止实验' }
    } finally { Remove-ProbeDirectory $base ([IO.Path]::GetTempPath()) }
}

if (!$Live) {
    $mock = @{items=@(41..52 | ForEach-Object { @{id=$_;zh='示例';src_fix=$null} })}
    $mock.items[0].zh='小凪到了潮望站'
    $mock.items[2].zh=$mock.items[10].zh='灯塔号'
    $mock.items[4].src_fix='列車の発車時刻は午後八時です。'
    $ok=Test-TranslationAnswer ($mock | ConvertTo-Json -Depth 5)
    if (!$ok.ids -or !$ok.corrected -or $ok.terms -ne 4) { throw '完整译文自检失败' }
    $mock.items[1].id=41
    if ((Test-TranslationAnswer ($mock | ConvertTo-Json -Depth 5)).ids) { throw '重复 ID 自检失败' }
    $mock.items[0].Remove('src_fix')
    if ((Test-TranslationAnswer ($mock | ConvertTo-Json -Depth 5)).schema) { throw '缺失字段自检失败' }
    # 三种 CLI 的缓存口径不同，分别验证含缓存输入和含思考输出。
    foreach ($sample in @(
        @{provider='codex';line='{"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":30,"output_tokens":40,"reasoning_output_tokens":10}}'},
        @{provider='claude';line='{"type":"result","subtype":"success","usage":{"input_tokens":50,"cache_creation_input_tokens":20,"cache_read_input_tokens":30,"output_tokens":40,"output_tokens_details":{"thinking_tokens":10}}}'},
        @{provider='agy';line='{"event":"result","result":{"status":"SUCCESS","usage":{"input_tokens":70,"cache_read_tokens":30,"output_tokens":40,"thinking_tokens":10,"total_tokens":110}}}'},
        @{provider='agy';line='{"event":"result","result":{"status":"SUCCESS","usage":{"input_tokens":70,"cache_read_tokens":30,"output_tokens":30,"thinking_tokens":10,"total_tokens":140}}}'}
    )) {
        $row = @{provider=$sample.provider;turns=0}
        Read-ProbeOutput @{stdout=$sample.line;status='ok';exitCode=0} $row
        if ($row.total -ne 140 -or $row.input -ne 100 -or $row.cached -ne 30 -or $row.reasoning -ne 10 -or $row.accepted) {
            throw "用量或空输出自检失败 $($sample.provider)"
        }
    }
    $Case = $MyInvocation.MyCommand.Parameters['Case'].Attributes.ValidValues
}
if (!$Case) { throw '请用 -Case 指定实验组' }
foreach ($name in ($Case | Select-Object -Unique)) { Invoke-TranslationProbe $name }
if (!$Live) { "离线自检通过，已组装 $($Case.Count) 个方案，未调用 CLI。" }
