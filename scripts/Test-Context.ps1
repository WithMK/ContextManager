param([int]$Port = 8091, [string]$Model = 'local-chat')
$ErrorActionPreference = 'Stop'
$root = "http://127.0.0.1:$Port/v1"
$headers = @{}
if ($env:CONTEXT_MANAGER_API_KEY) { $headers.Authorization = "Bearer $env:CONTEXT_MANAGER_API_KEY" }

function Invoke-ContextTest($path, $payload, [int]$expected = 200) {
    $body = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Depth 8 -Compress))
    $r = Invoke-WebRequest "$root/$path" -Method Post -NoProxy -Headers $headers -TimeoutSec 150 -SkipHttpErrorCheck -ContentType 'application/json; charset=utf-8' -Body $body
    if ($r.StatusCode -ne $expected) { throw "Unexpected HTTP $($r.StatusCode) for $path" }
    return ($r.Content | ConvertFrom-Json)
}

$sample = @{
    model = $Model
    messages = @(
        @{role='system';content='한국어로 답하고 사용한 근거 번호를 [S1] 형식으로 인용하세요.'}
        @{role='user';content='은하수 기록실을 이용하고 싶습니다.'}
        @{role='assistant';content='열람 신청이 필요합니다.'}
        @{role='user';content='[S1] 은하수 기록실의 열람 신청 코드는 별빛나루입니다. 열람 신청 코드를 한 문장으로 알려주세요. 문장 끝에 근거 번호 [S1]을 반드시 붙이세요.'}
    )
    session_id = 'test-context'
    temperature = 0
}
$short = (Invoke-ContextTest 'context/preview' $sample).budget
if (!$short.fits -or $short.reserved_completion_tokens -ne 1200) { throw 'Default reservation failed' }
$reply = Invoke-ContextTest 'chat/completions' $sample
if ($reply.usage.prompt_tokens -ne $short.prompt_tokens) { throw 'Multi-turn token count differs from usage' }
if ($reply.choices[0].message.content -notmatch '별빛나루' -or $reply.choices[0].message.content -notmatch '\[S1\]') { throw 'Missing answer or citation' }

# Adjust the answer reservation against the actual tokenizer. Never rely on a
# fixed word-to-token ratio for acceptance or for the one-token overflow.
$long = @{
    model = $Model
    messages = @(
        @{role='system';content='마지막 요청에 한 단어로만 답하세요.'}
        @{role='user';content=(' apple' * [Math]::Min(6600, [int]($short.input_limit * 0.9))) + " 끝. '확인'이라고만 답하세요."}
    )
    max_tokens = 32
    temperature = 0
}
$measure = (Invoke-ContextTest 'context/preview' $long).budget
if (!$measure.fits) { throw 'Sample requires a larger context window' }
$long.max_tokens = $measure.context_window - $measure.safety_margin_tokens - $measure.prompt_tokens
$exact = (Invoke-ContextTest 'context/preview' $long).budget
if (!$exact.fits -or $exact.remaining_tokens -ne 0) { throw 'Exact boundary rejected' }
$atLimit = Invoke-ContextTest 'chat/completions' $long
if ($atLimit.usage.prompt_tokens -ne $exact.prompt_tokens) { throw 'Long prompt count differs from usage' }

$long.max_tokens++
$over = (Invoke-ContextTest 'context/preview' $long).budget
$rejected = Invoke-ContextTest 'chat/completions' $long 400
if ($over.fits -or $over.excess_tokens -ne 1 -or $rejected.error.code -ne 'context_length_exceeded' -or $rejected.error.budget.excess_tokens -ne 1) { throw 'Single-token overflow not detected' }
[ordered]@{
    short_prompt = $short.prompt_tokens
    short_actual = $reply.usage.prompt_tokens
    answer = $reply.choices[0].message.content
    at_limit = $exact
    long_actual = $atLimit.usage.prompt_tokens
    excess_tokens = $over.excess_tokens
    rejection = $rejected.error.code
}
