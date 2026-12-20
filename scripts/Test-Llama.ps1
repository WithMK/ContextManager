param([int]$Port = 8091, [string]$Model = 'local-chat')
$ErrorActionPreference = 'Stop'
$root = "http://127.0.0.1:$Port"
$headers = @{}
if ($env:CONTEXT_MANAGER_API_KEY) {
    $headers.Authorization = "Bearer $env:CONTEXT_MANAGER_API_KEY"
}
function Get-CmStatus($path) {
    Invoke-RestMethod "$root/$path" -NoProxy -TimeoutSec 10 -Headers $headers
}
if ((Get-CmStatus 'health').status -ne 'ok') { throw 'C/M health check failed.' }
if ((Get-CmStatus 'ready').status -ne 'ready') { throw 'C/M is not ready.' }
if ((Get-CmStatus 'v1/models').data.id -cnotcontains $Model) { throw 'Missing model alias.' }
$request = @{
    model = $Model
    messages = @(
        @{role='system'; content='제공된 근거로만 답하세요. 한국어 한 문장으로 답하고 사용한 출처 번호를 [S1] 형식으로 인용하세요.'}
        @{role='user'; content='[S1] 은하수 기록실의 열람 신청 코드는 별빛나루입니다. [S2] 솔바람 독서회의 모임 장소는 느티나무 도서관입니다. 질문은 은하수 기록실의 열람 신청 코드가 무엇인가요?'}
    )
    stream = $false
    temperature = 0
    max_tokens = 128
    session_id = 'cm-sample'
}
$body = [Text.Encoding]::UTF8.GetBytes(($request | ConvertTo-Json -Depth 6 -Compress))
$result = Invoke-RestMethod "$root/v1/chat/completions" -Method Post -Headers $headers -NoProxy -TimeoutSec 150 -ContentType 'application/json; charset=utf-8' -Body $body
$choice = $result.choices[0]
$answer = $choice.message.content
if ($result.model -cne $Model -or $choice.finish_reason -ne 'stop' -or $choice.message.role -ne 'assistant' -or
    $answer -notmatch '별빛나루' -or $answer -cnotmatch '\[S1\]' -or $answer -match '\[S2\]' -or
    $result.usage.prompt_tokens -le 0 -or $result.usage.completion_tokens -le 0 -or
    $result.usage.total_tokens -ne ($result.usage.prompt_tokens + $result.usage.completion_tokens)) {
    throw "Unexpected response. Answer was $answer"
}
$result
