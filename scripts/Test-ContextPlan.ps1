#requires -Version 7.2
param([int]$Port = 8091, [string]$Model = 'local-chat')
$ErrorActionPreference = 'Stop'
$root = "http://127.0.0.1:$Port"
$headers = @{}
if ($env:CONTEXT_MANAGER_API_KEY) { $headers.Authorization = "Bearer $env:CONTEXT_MANAGER_API_KEY" }

function Get-ContextPlan($payload) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Depth 8 -Compress))
    Invoke-RestMethod "$root/v2/context/plan" -NoProxy -Headers $headers -Method Post -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 25
}

$request = @{
    model = $Model
    system = '이번에 제공한 근거에서만 출처를 인용하세요.'
    question = '그럼 복구 조건은 무엇인가요?'
    decisions = @('A라인 기준')
    constraints = @('설비 설정 변경 금지')
    sources = @(@{source_id='D1'; text='시험 문서에서 E-024 복구 확인 항목은 센서 입력 정상이다.'})
    history = @(@{turn_id='recent'; user='대상은 Loader E-024입니다.'; assistant='대상을 확인했습니다.'})
    max_tokens = 1200
    summary_tokens = 384
}
$direct = Get-ContextPlan $request
if ($direct.action -ne 'direct') { throw 'Unexpected direct decision' }
$room = [int]$direct.full_budget.remaining_tokens
if ($room -lt 2000 -or $room -gt 50000) { throw 'Use a test window with 2k to 50k spare tokens.' }
$pinned = $request.history
$old = @{turn_id='old'; user='과거 질문'; assistant=(' apple' * ($room + 100)); can_summarize=$true}
$request.history = @($old) + $pinned
$summary = Get-ContextPlan $request
if ($summary.action -ne 'summarize_history' -or ($summary.summary_turn_ids -join ',') -ne 'old') { throw 'Unsafe summary selection' }
$request.history = $pinned
$size = [int]($room * 0.64)
$request.items = @(@{item_id='A';text=(' apple' * $size)},@{item_id='B';text=(' pear' * $size)})
$denied = Get-ContextPlan $request
if ($denied.action -ne 'blocked' -or $denied.reason -ne 'split_not_allowed') { throw 'Missing split consent' }
$request.allow_split = $true
$split = Get-ContextPlan $request
if ($split.action -ne 'split_input' -or ($split.units.item_ids -join ',') -ne 'A,B') { throw 'Unexpected split coverage' }
$request.history = @($old) + $pinned
$combined = Get-ContextPlan $request
if ($combined.action -ne 'summarize_and_split' -or ($combined.units.item_ids -join ',') -ne 'A,B' -or
    ($combined.summary_turn_ids -join ',') -ne 'old') { throw 'Bad combined plan' }
$request.history = $pinned
$request.items[1].text = ' apple' * ($room + 100)
$blocked = Get-ContextPlan $request
if ($blocked.action -ne 'blocked' -or $blocked.blocking_item_id -ne 'B' -or $blocked.units.Count) { throw 'Partial result returned' }
$request.Remove('items')
$request.question = ' apple' * ($room + 200)
$fixed = Get-ContextPlan $request
if ($fixed.action -ne 'blocked' -or $fixed.reason -ne 'protected_input_too_large') { throw 'Mandatory content not protected' }
foreach ($result in @($direct,$summary,$denied,$split,$combined,$blocked,$fixed)) {
    [pscustomobject]@{
        action=$result.action; reason=$result.reason; prompt=$result.full_budget.prompt_tokens
        summary=$result.summary_turn_ids -join ','; units=$result.units.Count; blocked_item=$result.blocking_item_id
    }
}
