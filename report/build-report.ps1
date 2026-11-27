<#
.SYNOPSIS
  Gera .spec-engine/report/index.html + data.js para investigar agentes, ferramentas e gates.
.EXAMPLE
  .\.evo-run\spec-engine-build\report\build-report.ps1            # gera uma vez e abre
  .\.evo-run\spec-engine-build\report\build-report.ps1 -Watch 30  # regenera a cada 30 s (use "Auto-atualizar" na página)
#>
param(
    [string]$Workspace = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path,
    [int]$Watch = 0,
    [switch]$NoOpen
)
$ErrorActionPreference = 'Stop'
$engine = Join-Path $Workspace '.spec-engine'
$out = Join-Path $engine 'report'
New-Item -ItemType Directory -Force $out | Out-Null

function Read-Shared([string]$path) {
    # O engine mantém arquivos abertos; FileShare.ReadWrite evita conflito.
    $fs = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try { (New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)).ReadToEnd() } finally { $fs.Dispose() }
}
function Json-Or-Null([string]$path) { if (Test-Path -LiteralPath $path) { (Read-Shared $path).Trim() } else { 'null' } }
function Lines([string]$path) { if (Test-Path -LiteralPath $path) { @((Read-Shared $path) -split "`n" | % { $_.Trim() } | ? { $_ }) } else { @() } }
function Cut($v, [int]$n) { if ($null -eq $v) { return $null }; $s = if ($v -is [string]) { $v } else { ConvertTo-Json $v -Depth 6 -Compress }; if ($s.Length -gt $n) { $s.Substring(0, $n) + "… [+$($s.Length - $n) chars]" } else { $s } }

# Sessões do Copilot SDK: cwd = .spec-engine\runtime\<executionId>. Resumo em cache por mtime do events.jsonl.
$sessionRoot = Join-Path $env:USERPROFILE '.copilot\session-state'
$cacheDir = Join-Path $out 'sessions'
New-Item -ItemType Directory -Force $cacheDir | Out-Null
Get-ChildItem $cacheDir -Filter *.json | ? Name -notlike '*.v4.json' | Remove-Item -Force
function Session-Summary([string]$dir, [string]$exec) {
    $events = Join-Path $dir 'events.jsonl'
    if (-not (Test-Path $events)) { return $null }
    $stamp = (Get-Item $events).LastWriteTimeUtc.Ticks
    $cache = Join-Path $cacheDir "$exec.v4.json"
    if ((Test-Path $cache) -and (Get-Item $cache).LastWriteTimeUtc.Ticks -eq $stamp) { return (Read-Shared $cache) }
    $reason = @{}; $tools = [ordered]@{}; $llm = @(); $turns = [ordered]@{}; $msgs = @(); $other = @(); $info = [ordered]@{ sessionId = (Split-Path $dir -Leaf); executionId = $exec }
    foreach ($line in (Read-Shared $events) -split "`n") {
        if (-not $line.Trim()) { continue }
        try { $e = $line | ConvertFrom-Json } catch { continue }
        $d = $e.data; $ts = $e.timestamp
        switch ($e.type) {
            'session.start' { $info.start = $ts; $info.model = $d.selectedModel; $info.copilotVersion = $d.copilotVersion; $info.maxAiCredits = $d.sessionLimits.maxAiCredits }
            'user.message' { $msgs += [ordered]@{ at = $ts; kind = 'user'; text = Cut $d.content 6000 } }
            'assistant.message' {
                if ($d.content) { $msgs += [ordered]@{ at = $ts; kind = 'assistant'; text = Cut $d.content 6000 } }
                if ($d.apiCallId) { $reason[$d.apiCallId] = [ordered]@{ text = Cut $d.reasoningText 12000; tools = @($d.toolRequests | % { $_.name + $(if ($_.name -eq 'engine_call') { ':' + $_.arguments.name } else { '' }) }) } }
            }
            'assistant.turn_start' { $turns[[string]$d.turnId] = [ordered]@{ id = $d.turnId; start = $ts } }
            'assistant.turn_end' { if ($turns.Contains([string]$d.turnId)) { $turns[[string]$d.turnId].end = $ts } }
            'tool.execution_start' {
                $inner = $null; $innerArgs = $null
                if ($d.toolName -eq 'engine_call') { $inner = $d.arguments.name; try { $innerArgs = $d.arguments.arguments | ConvertFrom-Json } catch { $innerArgs = $d.arguments.arguments } }
                if ($d.toolName -eq 'engine_submit') { try { $r = $d.arguments.resultJson | ConvertFrom-Json; $innerArgs = [ordered]@{ verdict = $r.verdict; summary = Cut $r.summary 4000; coveredCriteria = $r.coveredCriteria; findings = $r.findings; handoff = Cut $r.handoff 8000 } } catch { } }
                $target = if ($innerArgs -and $innerArgs.PSObject.Properties['path']) { $innerArgs.path } elseif ($innerArgs -and $innerArgs.PSObject.Properties['cwd']) { $innerArgs.cwd } elseif ($innerArgs -and $innerArgs.PSObject.Properties['workingDirectory']) { $innerArgs.workingDirectory } elseif ($innerArgs -and $innerArgs.PSObject.Properties['query']) { $innerArgs.query } elseif ($d.arguments.PSObject.Properties['url']) { $d.arguments.url } elseif ($d.arguments.PSObject.Properties['cwd']) { $d.arguments.cwd } elseif ($d.arguments.PSObject.Properties['workingDirectory']) { $d.arguments.workingDirectory } elseif ($d.arguments.PSObject.Properties['query']) { $d.arguments.query } else { $null }
                $tools[$d.toolCallId] = [ordered]@{ id = $d.toolCallId; tool = $d.toolName; name = if ($inner) { "engine_call:$inner" } else { $d.toolName }; target = Cut $target 300
                    args = Cut $(if ($innerArgs) { $innerArgs } else { $d.arguments }) $(if ($d.toolName -eq 'engine_submit') { 16000 } else { 6000 }); start = $ts; turn = $d.turnId }
                $body = if ($innerArgs -and $innerArgs.PSObject.Properties['content']) { [string]$innerArgs.content } elseif ($innerArgs -and $innerArgs.PSObject.Properties['source']) { [string]$innerArgs.source } elseif ($innerArgs -and $innerArgs.PSObject.Properties['command']) { [string]$innerArgs.command } elseif ($innerArgs -and $innerArgs.PSObject.Properties['commandLine']) { [string]$innerArgs.commandLine } elseif ($innerArgs -and $innerArgs.PSObject.Properties['script']) { [string]$innerArgs.script } elseif ($innerArgs -and $innerArgs.PSObject.Properties['code']) { [string]$innerArgs.code } elseif ($d.arguments.PSObject.Properties['source']) { [string]$d.arguments.source } elseif ($d.arguments.PSObject.Properties['command']) { [string]$d.arguments.command } elseif ($d.arguments.PSObject.Properties['commandLine']) { [string]$d.arguments.commandLine } elseif ($d.arguments.PSObject.Properties['script']) { [string]$d.arguments.script } elseif ($d.arguments.PSObject.Properties['code']) { [string]$d.arguments.code } else { $null }
                if ($null -ne $body) { $tools[$d.toolCallId].lines = ($body -split "`n").Count; $tools[$d.toolCallId].chars = $body.Length; $tools[$d.toolCallId].body = Cut $body 8000
                    if ($innerArgs -and $innerArgs.PSObject.Properties['content']) { $tools[$d.toolCallId].args = Cut ([ordered]@{ path = $innerArgs.path }) 600 } }
            }
            'tool.execution_complete' {
                $t = $tools[$d.toolCallId]; if (-not $t) { continue }
                $t.end = $ts; $t.success = [bool]$d.success
                $res = if ($d.result.content) { [string]$d.result.content } elseif ($d.error) { Cut $d.error 2000 } else { '' }
                $t.resultChars = $res.Length; $t.result = Cut $res 2500
                $t.resultTokens = $d.toolTelemetry.metrics.result_token_count; $t.contextTokens = $d.toolTelemetry.metrics.context_current_tokens
            }
            'session.usage_record' {
                $u = $d.usage
                $llm += [ordered]@{ at = $ts; model = $u.model; ms = $u.duration; ttft = $u.timeToFirstTokenMs; input = $u.inputTokens; output = $u.outputTokens
                    cacheRead = $u.cacheReadTokens; cacheWrite = $u.cacheWriteTokens; reasoning = $u.reasoningTokens; initiator = $u.initiator
                    apiCallId = $u.apiCallId; finish = $u.finishReason; effort = $u.reasoningEffort; cost = $u.cost; itl = $u.interTokenLatencyMs
                    maxPrompt = $u.maxPromptTokens; bodyBytes = $u.requestBodyBytes; toolCalls = $u.numToolCalls; toolTokens = $u.toolTokenCount }
            }
            'session.shutdown' { $a = $d.accountingSnapshot; $info.end = $ts; $info.apiMs = $a.totalApiDurationMs; $info.nanoAiu = $a.totalNanoAiu }
            { $_ -like 'session.compaction*' -or $_ -like '*error*' -or $_ -like 'session.warning*' } { $other += [ordered]@{ at = $ts; type = $e.type; text = Cut $d 800 } }
        }
    }
    foreach ($l in $llm) { $r = $reason[$l.apiCallId]; if ($r) { $l.thought = $r.text; $l.produced = $r.tools } }
    $json = ConvertTo-Json -Depth 6 -Compress ([ordered]@{ info = $info; tools = @($tools.Values); llm = $llm; turns = @($turns.Values); messages = $msgs; other = $other })
    [IO.File]::WriteAllText($cache, $json, [Text.UTF8Encoding]::new($false)); (Get-Item $cache).LastWriteTimeUtc = [DateTime]::new($stamp, 'Utc')
    $json
}
function Sessions {
    $map = @{}
    if (-not (Test-Path $sessionRoot)) { return $map }
    foreach ($dir in Get-ChildItem $sessionRoot -Directory) {
        $ws = Join-Path $dir.FullName 'workspace.yaml'
        if (-not (Test-Path $ws)) { continue }
        $cwd = (Select-String -LiteralPath $ws -Pattern '^cwd:\s*(.+)$' | Select -First 1).Matches.Groups[1].Value
        if ($cwd -and $cwd.Trim().StartsWith((Join-Path $engine 'runtime'), 'OrdinalIgnoreCase')) { $map[(Split-Path $cwd.Trim() -Leaf)] = $dir.FullName }
    }
    $map
}

# Execução fora dos agentes: eventos de gates (<workspace>\**\runs\gate-events.jsonl) e logs de experimentos ainda sem registro.
function Tail([string]$path, [int]$bytes = 6000) {
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    $fs = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try {
        $n = [int][Math]::Min($bytes, $fs.Length); [void]$fs.Seek(-$n, 'End')
        $buf = New-Object byte[] $n; $read = $fs.Read($buf, 0, $n)
        $s = [Text.Encoding]::UTF8.GetString($buf, 0, $read)
        if ($n -lt $fs.Length) { $s = '…' + $s.Substring([Math]::Max(0, $s.IndexOf("`n") + 1)) }
        $s
    } finally { $fs.Dispose() }
}
function Activity {
    $roots = @(Get-ChildItem (Join-Path $Workspace 'research') -Directory -ErrorAction SilentlyContinue | % { Join-Path $_.FullName 'runs' } | ? { Test-Path $_ })
    $events = [Collections.Generic.List[string]]::new(); $alive = [ordered]@{}; $tails = [ordered]@{}; $orphans = @()
    foreach ($runs in $roots) {
        $rows = @(Lines (Join-Path $runs 'gate-events.jsonl') | Select -Last 5000 | % { try { [pscustomobject]@{ raw = $_; e = ($_ | ConvertFrom-Json) } } catch { } })
        $keep = @($rows | % { $_.e.gateRun } | Select -Unique | Select -Last 15)
        $rows = @($rows | ? { $keep -contains $_.e.gateRun })
        $ended = @($rows | ? { $_.e.event -eq 'step-end' } | % { $_.e.step })
        foreach ($row in $rows) {
            $e = $row.e; $events.Add($row.raw)
            if ($e.event -eq 'gate-start') { $alive[$e.gateRun] = [bool](Get-Process -Id $e.pid -ErrorAction SilentlyContinue) }
            if ($e.event -eq 'step-start' -and $e.log -and ($ended -notcontains $e.step -or $e.gateRun -eq $keep[-1])) { $tails[$e.log] = Tail (Join-Path $Workspace $e.log) }
        }
        # Compatibilidade com gates sem eventos: stdout.log sem entrada correspondente em registry.jsonl.
        $known = @{}; foreach ($row in $rows) { if ($row.e.key) { $known["$($row.e.experiment)/$($row.e.key)"] = 1 } }
        foreach ($r in (Lines (Join-Path $runs 'registry.jsonl'))) { try { $j = $r | ConvertFrom-Json; $known["$($j.experiment)/$($j.key)"] = 1 } catch { } }
        foreach ($log in Get-ChildItem $runs -Recurse -Filter stdout.log -ErrorAction SilentlyContinue | ? { $_.LastWriteTime -gt (Get-Date).AddDays(-2) }) {
            $key = $log.Directory.Name; $exp = $log.Directory.Parent.Name
            if ($known.ContainsKey("$exp/$key") -or (Test-Path (Join-Path $log.DirectoryName 'result.json'))) { continue }
            # Metadados do NTFS ficam defasados com o arquivo aberto; o bloqueio de escrita indica que o gate ainda o mantém.
            $writing = $false; $bytes = 0
            try { $fs = [IO.File]::Open($log.FullName, 'Open', 'Read', 'Read'); $bytes = $fs.Length; $fs.Dispose() }
            catch { $writing = $true; try { $fs = [IO.File]::Open($log.FullName, 'Open', 'Read', 'ReadWrite'); $bytes = $fs.Length; $fs.Dispose() } catch { } }
            $orphans += [ordered]@{ experiment = $exp; key = $key; log = $log.FullName.Substring($Workspace.TrimEnd('\').Length + 1).Replace('\', '/')
                start = $log.CreationTimeUtc.ToString('o'); lastWrite = $log.LastWriteTimeUtc.ToString('o'); bytes = $bytes; writing = $writing; tail = Tail $log.FullName }
        }
    }
    '{"events":[' + ($events -join ',') + '],"rest":' + (ConvertTo-Json -Depth 6 -Compress ([ordered]@{ alive = $alive; tails = $tails; orphans = @($orphans) })) + '}'
}

function Build {
    $sb = [Text.StringBuilder]::new()
    [void]$sb.Append('window.SPEC_DATA={"generatedAt":"').Append((Get-Date).ToUniversalTime().ToString('o')).Append('","activity":').Append((Activity)).Append(',"journal":[')
    [void]$sb.Append((Lines (Join-Path $engine 'journal.jsonl')) -join ',')
    [void]$sb.Append('],"specs":[')
    $first = $true
    foreach ($spec in Get-ChildItem (Join-Path $engine 'specs') -Directory -ErrorAction SilentlyContinue) {
        if (-not $first) { [void]$sb.Append(',') }; $first = $false
        $runs = Join-Path $spec.FullName 'runs'
        $runDirs = @(Get-ChildItem $runs -Directory -ErrorAction SilentlyContinue)
        [void]$sb.Append('{"id":').Append((ConvertTo-Json $spec.Name)).Append(',"state":').Append((Json-Or-Null (Join-Path $spec.FullName 'state.json')))
        [void]$sb.Append(',"credits":[').Append((Lines (Join-Path $spec.FullName 'credits.jsonl')) -join ',')
        [void]$sb.Append('],"envelopes":[')
        [void]$sb.Append((@($runDirs | % { Join-Path $_.FullName 'envelope.json' } | ? { Test-Path $_ } | % { (Read-Shared $_).Trim() }) -join ','))
        [void]$sb.Append('],"verifications":[')
        $ver = foreach ($d in $runDirs) {
            $path = Join-Path $d.FullName 'verification.json'
            if (-not (Test-Path $path)) { continue }
            $items = @((Read-Shared $path) | ConvertFrom-Json)
            $gates = @($items | % {
                $o = [string]$_.output
                [ordered]@{ id = $_.id; exitCode = $_.exitCode; timedOut = $_.timedOut; elapsedMs = $_.elapsedMs
                    output = if ($o.Length -gt 4000) { '…' + $o.Substring($o.Length - 4000) } else { $o } } })
            ConvertTo-Json -Depth 5 -Compress ([ordered]@{ run = $d.Name; at = (Get-Item $path).LastWriteTimeUtc.ToString('o'); gates = $gates })
        }
        [void]$sb.Append((@($ver) -join ',')).Append(']}')
    }
    [void]$sb.Append('],"sessions":[')
    $map = Sessions
    [void]$sb.Append((@($map.GetEnumerator() | % { Session-Summary $_.Value $_.Key } | ? { $_ }) -join ','))
    [void]$sb.Append(']};')
    $tmp = Join-Path $out 'data.js.tmp'
    [IO.File]::WriteAllText($tmp, $sb.ToString(), [Text.UTF8Encoding]::new($false))
    Move-Item -Force $tmp (Join-Path $out 'data.js')
    Copy-Item -Force (Join-Path $PSScriptRoot 'index.html') (Join-Path $out 'index.html')
    Copy-Item -Force (Join-Path $PSScriptRoot 'report-data.js') (Join-Path $out 'report-data.js')
    Write-Host "[$(Get-Date -Format HH:mm:ss)] Relatório: $(Join-Path $out 'index.html')"
}

Build
if (-not $NoOpen) { Start-Process (Join-Path $out 'index.html') }
while ($Watch -gt 0) { Start-Sleep -Seconds $Watch; try { Build } catch { Write-Warning $_ } }
