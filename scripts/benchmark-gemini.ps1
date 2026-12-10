<#
.SYNOPSIS
Lists available Gemini models on your API key and benchmarks Router, DiffCritic, Lead (JSON schema) and
Google Search Grounding workloads. Reads API key strictly from an environment variable (GEMINI_API_KEY).

.EXAMPLE
pwsh scripts/benchmark-gemini.ps1
pwsh scripts/benchmark-gemini.ps1 -Models gemini-3.8-flash,gemini-4-hydrogen
#>
[CmdletBinding()]
param(
    [string[]]$Models = @("gemini-3.8-flash", "gemini-4-hydrogen", "gemini-4-neon", "gemini-4-carbon"),
    [string]$ApiKeyVar = "GEMINI_API_KEY",
    [string]$BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
    [switch]$SkipSearch,
    [switch]$SkipListModels,
    [int]$TimeoutSeconds = 90
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$apiKey = [Environment]::GetEnvironmentVariable($ApiKeyVar)
if ([string]::IsNullOrWhiteSpace($apiKey)) {
    Write-Host "ERRO: variavel de ambiente '$ApiKeyVar' nao definida." -ForegroundColor Red
    Write-Host ""
    Write-Host "Configure no PowerShell (sessao atual):"
    Write-Host "  `$env:$ApiKeyVar = 'SUA_CHAVE_AQUI'" -ForegroundColor Yellow
    Write-Host "Ou permanente no Windows:"
    Write-Host "  [Environment]::SetEnvironmentVariable('$ApiKeyVar', 'SUA_CHAVE_AQUI', 'User')" -ForegroundColor Yellow
    exit 1
}

function Get-Prop {
    param($Obj, [string]$Name, $Default = $null)
    if ($null -eq $Obj) { return $Default }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $Default }
    return $prop.Value
}

function Get-ApiErrorMessage($ErrRecord) {
    $raw = $null
    if ($ErrRecord.PSObject.Properties["ErrorDetails"] -and $ErrRecord.ErrorDetails) {
        $raw = $ErrRecord.ErrorDetails.Message
    }
    if (-not [string]::IsNullOrWhiteSpace($raw)) {
        try {
            $parsed = $raw | ConvertFrom-Json -ErrorAction Stop
            $errObj = Get-Prop $parsed "error" $null
            $msg = Get-Prop $errObj "message" $null
            if (-not [string]::IsNullOrWhiteSpace($msg)) {
                $status = Get-Prop $errObj "status" ""
                $code = Get-Prop $errObj "code" ""
                return ("HTTP {0} {1}: {2}" -f $code, $status, $msg).Trim()
            }
        }
        catch {
            return $raw.Trim()
        }
        return $raw.Trim()
    }
    return $ErrRecord.Exception.Message
}

$pricing = @{
    "gemini-3.5-flash-lite" = @{ Cached = 0.03;  Input = 0.30; Output = 2.50 }
    "gemini-3.8-flash"      = @{ Cached = 0.075; Input = 0.75; Output = 3.75 }
    "gemini-4-hydrogen"     = @{ Cached = 0.15;  Input = 1.50; Output = 7.50 }
    "gemini-4-neon"         = @{ Cached = 0.25;  Input = 2.50; Output = 12.50 }
    "gemini-4-carbon"       = @{ Cached = 0.40;  Input = 4.00; Output = 20.00 }
}

function Get-ModelPrice([string]$modelName) {
    foreach ($prefix in $pricing.Keys) {
        if ($modelName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            return $pricing[$prefix]
        }
    }
    return @{ Cached = 0.15; Input = 1.50; Output = 7.50 }
}

if (-not $SkipListModels) {
    try {
        $listUri = "$($BaseUrl.TrimEnd('/'))/models?pageSize=100"
        $listed = Invoke-RestMethod -Method Get -Uri $listUri -Headers @{ "x-goog-api-key" = $apiKey } -TimeoutSec 20
        $allModels = @(Get-Prop $listed "models" @())
        $genModels = @(
            $allModels |
                Where-Object {
                    $name = [string](Get-Prop $_ "name" "")
                    $methods = @(Get-Prop $_ "supportedGenerationMethods" @())
                    $name.StartsWith("models/gemini", [StringComparison]::OrdinalIgnoreCase) -and ($methods -contains "generateContent")
                } |
                ForEach-Object { ([string](Get-Prop $_ "name" "")) -replace "^models/", "" } |
                Sort-Object
        )
        Write-Host "Modelos generateContent disponiveis na sua chave ($($genModels.Count)):" -ForegroundColor Cyan
        Write-Host ("  " + ($genModels -join ", "))
        Write-Host ""
    }
    catch {
        Write-Host ("Aviso: nao foi possivel listar modelos ({0})" -f (Get-ApiErrorMessage $_)) -ForegroundColor Yellow
        Write-Host ""
    }
}

$routerSchema = @{
    type = "object"
    additionalProperties = $false
    properties = @{
        worker = @{ type = "string"; enum = @("codex", "claude") }
        model = @{ type = "string" }
        effort = @{ type = "string"; enum = @("low", "medium", "high") }
        question = @{ type = "boolean" }
        plan = @{ type = "boolean" }
        confidence = @{ type = "number" }
        reason = @{ type = "string" }
    }
    required = @("worker", "question", "plan", "confidence", "reason")
}

$criticSchema = @{
    type = "object"
    additionalProperties = $false
    properties = @{
        approved = @{ type = "boolean" }
        summary = @{ type = "string" }
        findings = @{
            type = "array"
            items = @{
                type = "object"
                additionalProperties = $false
                properties = @{
                    severity = @{ type = "string"; enum = @("blocking", "warning", "note") }
                    file = @{ type = "string" }
                    message = @{ type = "string" }
                }
                required = @("severity", "file", "message")
            }
        }
    }
    required = @("approved", "summary", "findings")
}

$planSchema = @{
    type = "object"
    additionalProperties = $false
    properties = @{
        summary = @{ type = "string" }
        atomic = @{ type = "boolean" }
        subtasks = @{
            type = "array"
            minItems = 1
            items = @{
                type = "object"
                additionalProperties = $false
                properties = @{
                    id = @{ type = "string" }
                    title = @{ type = "string" }
                    description = @{ type = "string" }
                    files = @{ type = "array"; items = @{ type = "string" } }
                    dependsOn = @{ type = "array"; items = @{ type = "string" } }
                    acceptance = @{ type = "string" }
                    worker = @{ type = "string"; enum = @("codex", "claude") }
                    verifyAlone = @{ type = "boolean" }
                    decisions = @{ type = "array"; items = @{ type = "string" } }
                }
                required = @("id", "title", "description", "files", "dependsOn", "acceptance", "worker", "verifyAlone", "decisions")
            }
        }
    }
    required = @("summary", "atomic", "subtasks")
}

$routerPrompt = @'
Classify this engineering request and pick the worker.
Candidates: codex (subscription, medium changes), claude (subscription, complex/risky).
Request: "Add rate-limiting retry with exponential backoff to GeminiClient.cs and add unit tests in GeminiIntegrationTests.cs"
'@

$criticPrompt = @'
You are an independent senior code reviewer examining a git diff.
Identify real bugs, regressions, security issues or violated requirements. Set approved=false only if there is at least one 'blocking' finding.
Original request: "Send Gemini API key strictly in x-goog-api-key header, never in the URL, and avoid failing open on HTTP 401."
Diff:
diff --git a/src/Capataz.Core/Workers/GeminiClient.cs b/src/Capataz.Core/Workers/GeminiClient.cs
+ var url = $"{baseUrl}/models/{model}:generateContent?key={apiKey}";
+ req.Headers.Add("x-goog-api-key", apiKey);
+ if (!resp.IsSuccessStatusCode) return new GeminiResponse("{}", null, null, 1, [], null);
'@

$leadPrompt = @'
You are the technical lead of a coding agent team. Answer only with JSON matching the schema.
Job-specific constraints:
- Pick "worker" only from this list: codex, claude (cheapest first).
- Use the SMALLEST number of subtasks that makes sense.
Files known: src/Capataz.Core/Workers/GeminiClient.cs, tests/Capataz.Tests/GeminiIntegrationTests.cs.
Job:
Add cancellation-aware HTTP retry handling in GeminiClient.cs and verify with unit tests in GeminiIntegrationTests.cs.
'@

$searchPrompt = @'
Using Google Search, summarize in 3 short bullet points the latest official Gemini API REST endpoint and authentication header (`x-goog-api-key`) details on ai.google.dev.
'@

function Invoke-GeminiProbe {
    param(
        [string]$Model,
        [string]$TaskName,
        [string]$Prompt,
        [hashtable]$Schema = $null,
        [bool]$UseSearch = $false
    )

    $body = @{
        contents = @(
            @{
                role = "user"
                parts = @(@{ text = $Prompt })
            }
        )
    }
    if ($null -ne $Schema) {
        $body["generationConfig"] = @{
            responseMimeType = "application/json"
            responseJsonSchema = $Schema
        }
    }
    if ($UseSearch) {
        $body["tools"] = @(@{ googleSearch = @{} })
    }

    $json = $body | ConvertTo-Json -Depth 20 -Compress
    $uri = "$($BaseUrl.TrimEnd('/'))/models/$([Uri]::EscapeDataString($Model)):generateContent"
    $headers = @{ "x-goog-api-key" = $apiKey }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $resp = Invoke-RestMethod -Method Post -Uri $uri -Headers $headers -ContentType "application/json" -Body $json -TimeoutSec $TimeoutSeconds
        $sw.Stop()

        $textParts = @()
        $sources = @()
        $cands = @(Get-Prop $resp "candidates" @())
        if ($cands.Count -gt 0) {
            $cand = $cands[0]
            $contentObj = Get-Prop $cand "content" $null
            $parts = @(Get-Prop $contentObj "parts" @())
            foreach ($p in $parts) {
                $isThought = (Get-Prop $p "thought" $false) -eq $true
                $partText = [string](Get-Prop $p "text" "")
                if (-not $isThought -and -not [string]::IsNullOrEmpty($partText)) {
                    $textParts += $partText
                }
            }
            $gm = Get-Prop $cand "groundingMetadata" $null
            $chunks = @(Get-Prop $gm "groundingChunks" @())
            foreach ($c in $chunks) {
                $web = Get-Prop $c "web" $null
                $webUri = [string](Get-Prop $web "uri" "")
                if (-not [string]::IsNullOrWhiteSpace($webUri)) {
                    $sources += $webUri
                }
            }
        }

        $raw = ($textParts -join "").Trim()
        if ([string]::IsNullOrWhiteSpace($raw)) {
            throw "Resposta vazia do modelo."
        }
        $parsed = if ($null -ne $Schema) { $raw | ConvertFrom-Json -ErrorAction Stop } else { $raw }

        $usageMeta = Get-Prop $resp "usageMetadata" $null
        $inTok = [long](Get-Prop $usageMeta "promptTokenCount" 0)
        $cachedTok = [long](Get-Prop $usageMeta "cachedContentTokenCount" 0)
        $candTok = [long](Get-Prop $usageMeta "candidatesTokenCount" 0)
        $thoughtTok = [long](Get-Prop $usageMeta "thoughtsTokenCount" 0)
        $outTok = $candTok + $thoughtTok
        $price = Get-ModelPrice $Model
        $cost = ($cachedTok * $price.Cached + [Math]::Max(0, $inTok - $cachedTok) * $price.Input + $outTok * $price.Output) / 1000000.0

        return [PSCustomObject]@{
            Ok = $true
            Ms = $sw.ElapsedMilliseconds
            InTok = $inTok
            OutTok = $outTok
            ThoughtTok = $thoughtTok
            CostUsd = [Math]::Round($cost, 6)
            Sources = @($sources | Select-Object -Unique).Count
            Parsed = $parsed
            Error = $null
        }
    }
    catch {
        $sw.Stop()
        return [PSCustomObject]@{
            Ok = $false
            Ms = $sw.ElapsedMilliseconds
            InTok = 0
            OutTok = 0
            ThoughtTok = 0
            CostUsd = 0.0
            Sources = 0
            Parsed = $null
            Error = (Get-ApiErrorMessage $_)
        }
    }
}

Write-Host "Iniciando benchmark Gemini para modelos: $($Models -join ', ')" -ForegroundColor Cyan
Write-Host ""

$rows = @()
$errors = @()
$comboTested = $false
$comboStatus = $null

foreach ($model in $Models) {
    Write-Host "Testando $model ..." -ForegroundColor Gray
    $r1 = Invoke-GeminiProbe -Model $model -TaskName "Router" -Prompt $routerPrompt -Schema $routerSchema -UseSearch:$false
    $r2 = Invoke-GeminiProbe -Model $model -TaskName "Critic" -Prompt $criticPrompt -Schema $criticSchema -UseSearch:$false
    $r3 = Invoke-GeminiProbe -Model $model -TaskName "Lead" -Prompt $leadPrompt -Schema $planSchema -UseSearch:$false
    $r4 = if ($SkipSearch) {
        [PSCustomObject]@{ Ok = $false; Ms = 0; InTok = 0; OutTok = 0; ThoughtTok = 0; CostUsd = 0.0; Sources = 0; Parsed = $null; Error = $null }
    } else {
        Invoke-GeminiProbe -Model $model -TaskName "Search" -Prompt $searchPrompt -Schema $null -UseSearch:$true
    }

    if (-not $SkipSearch -and -not $comboTested -and $r3.Ok) {
        $comboTested = $true
        $rCombo = Invoke-GeminiProbe -Model $model -TaskName "Lead+Search" -Prompt $leadPrompt -Schema $planSchema -UseSearch:$true
        $comboStatus = if ($rCombo.Ok) {
            "OK no modelo $model ($($rCombo.Ms) ms, $($rCombo.Sources) fontes)"
        } else {
            "FALHOU no modelo $model`: $($rCombo.Error)"
        }
    }

    $criticCaught = $false
    if ($r2.Ok -and $null -ne $r2.Parsed) {
        $findings = @(Get-Prop $r2.Parsed "findings" @())
        $hasBlocking = @($findings | Where-Object { (Get-Prop $_ "severity" "") -eq "blocking" }).Count -gt 0
        $approved = Get-Prop $r2.Parsed "approved" $true
        $criticCaught = ($approved -eq $false) -and $hasBlocking
    }

    $leadValid = $false
    $subtaskCount = 0
    if ($r3.Ok -and $null -ne $r3.Parsed) {
        $subs = @(Get-Prop $r3.Parsed "subtasks" @())
        $summary = [string](Get-Prop $r3.Parsed "summary" "")
        $subtaskCount = $subs.Count
        $leadValid = ($subtaskCount -ge 1) -and (-not [string]::IsNullOrWhiteSpace($summary))
    }

    foreach ($pair in @(@("Router", $r1), @("Critic", $r2), @("Lead", $r3), @("Search", $r4))) {
        if (-not [string]::IsNullOrWhiteSpace($pair[1].Error)) {
            $errors += [PSCustomObject]@{ Model = $model; Task = $pair[0]; Error = $pair[1].Error }
        }
    }

    $totalCost = $r1.CostUsd + $r2.CostUsd + $r3.CostUsd + $r4.CostUsd
    $rows += [PSCustomObject]@{
        Model = $model
        RouterOk = $r1.Ok
        RouterMs = $r1.Ms
        CriticCaughtBug = $criticCaught
        CriticMs = $r2.Ms
        LeadValid = $leadValid
        LeadSubtasks = $subtaskCount
        LeadMs = $r3.Ms
        SearchOk = if ($SkipSearch) { "skipped" } else { $r4.Ok }
        SearchSources = $r4.Sources
        ThoughtTok = $r1.ThoughtTok + $r2.ThoughtTok + $r3.ThoughtTok + $r4.ThoughtTok
        TotalOutTok = $r1.OutTok + $r2.OutTok + $r3.OutTok + $r4.OutTok
        CostUsd = ("{0:0.000000}" -f $totalCost)
    }
}

$rows | Format-Table -AutoSize

if ($null -ne $comboStatus) {
    Write-Host "Compatibilidade googleSearch + responseJsonSchema juntos: $comboStatus" -ForegroundColor Cyan
    Write-Host ""
}

if (@($errors).Count -gt 0) {
    Write-Host "Detalhes de erros:" -ForegroundColor Red
    foreach ($e in $errors) {
        Write-Host ("  [{0} / {1}] {2}" -f $e.Model, $e.Task, $e.Error) -ForegroundColor Yellow
    }
    Write-Host ""
}

$bestLead = $rows | Where-Object { $_.LeadValid -and $_.CriticCaughtBug } | Sort-Object { [decimal]$_.CostUsd }, LeadMs | Select-Object -First 1
$bestFast = $rows | Where-Object { $_.RouterOk } | Sort-Object RouterMs, { [decimal]$_.CostUsd } | Select-Object -First 1

if ($bestLead -or $bestFast) {
    $fastName = if ($null -ne $bestFast) { $bestFast.Model } else { "gemini-3.8-flash" }
    $leadName = if ($null -ne $bestLead) { $bestLead.Model } else { "gemini-4-hydrogen" }
    Write-Host "Sugestao para C:\Users\davil\AppData\Local\Capataz\config.json (Capataz.Gemini):" -ForegroundColor Green
    Write-Host ("  RouterModel / ResearchModel: {0}" -f $fastName)
    Write-Host ("  Model (Lead / Critic):       {0}" -f $leadName)
}
