param([int]$Port = 8091, [string]$Model = 'local-chat')
$ErrorActionPreference = 'Stop'
$root = "http://127.0.0.1:$Port/v1"
$headers = @{}
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$client = [Net.Http.HttpClient]::new($handler)
if ($env:CONTEXT_MANAGER_API_KEY) {
    $headers.Authorization = "Bearer $env:CONTEXT_MANAGER_API_KEY"
    $client.DefaultRequestHeaders.Add('Authorization', $headers.Authorization)
}
function Wait-CmState($expected) {
    foreach ($poll in 1..80) {
        $value = Invoke-RestMethod "$root/status" -NoProxy -Headers $headers -TimeoutSec 8
        if ($value.status -eq $expected) {return $value.status}
        Start-Sleep -Milliseconds 100
    }
    throw "Expected $expected, got $($value.status)"
}
function Send-CmCancel($key) {
    $auth = $headers.Clone()
    $auth['X-CM-Cancel-Token'] = $key
    (Invoke-WebRequest "$root/cancel" -Method Post -NoProxy -Headers $auth -SkipHttpErrorCheck -TimeoutSec 8).StatusCode
}
try {
    $null = Wait-CmState 'available'
    $key = [guid]::NewGuid().ToString('N')
    $client.DefaultRequestHeaders.Add('X-CM-Cancel-Token', $key)
    $payload = @{
        model = $Model
        messages = @(@{role='user';content='1부터 500까지 각 숫자를 한글로 읽는 방법을 하나씩 줄마다 적어 주세요.'})
        max_tokens = 1800
        temperature = 0
    } | ConvertTo-Json -Depth 5 -Compress
    $body = [Net.Http.StringContent]::new($payload, [Text.Encoding]::UTF8, 'application/json')
    $first = $client.PostAsync("$root/chat/completions", $body)
    $null = Wait-CmState 'busy'
    Start-Sleep -Milliseconds 450
    $wrong = Send-CmCancel ([guid]::NewGuid().ToString('N'))
    $second = Invoke-WebRequest "$root/chat/completions" -Method Post -Headers $headers -NoProxy -SkipHttpErrorCheck -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($payload)) -TimeoutSec 5
    if ($wrong -ne 404 -or $second.StatusCode -ne 429 -or ($second.Content | ConvertFrom-Json).error.code -ne 'model_busy' -or $first.IsCompleted) {throw 'Concurrent submission or key isolation failed'}
    $valid = Send-CmCancel $key
    $stopped = $first.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    $errorCode = ($stopped.Content.ReadAsStringAsync().Result | ConvertFrom-Json).error.code
    if ($valid -ne 202 -or [int]$stopped.StatusCode -ne 409 -or $errorCode -ne 'generation_cancelled') {throw 'Cancel failed'}
    $state = Wait-CmState 'available'
    if ((Send-CmCancel $key) -ne 404) {throw 'Stale key accepted'}
    $answer = & "$PSScriptRoot/Test-Llama.ps1" -Port $Port -Model $Model
    [ordered]@{busy=$second.StatusCode; wrong_key=$wrong; cancel=$valid; original=$errorCode; after=$state; answer=$answer.choices[0].message.content}
} finally {
    $client.Dispose()
}
