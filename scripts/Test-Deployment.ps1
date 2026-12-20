#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$LlamaExe,
    [Parameter(Mandatory)][string]$ModelFile,
    [string]$RuntimeDirectory,
    [int]$Port = 18092,
    [int]$LlamaPort = 18082
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $Port -eq $LlamaPort) { throw 'Windows and two distinct ports required.' }
foreach ($number in $Port,$LlamaPort) {
    if (Get-NetTCPConnection -State Listen -LocalPort $number -ErrorAction SilentlyContinue) {
        throw "Test port $number is occupied."
    }
}
$AppPath = (Resolve-Path -LiteralPath $AppPath).Path
$LlamaExe = (Resolve-Path -LiteralPath $LlamaExe).Path
$base = "http://127.0.0.1:$Port"
$key = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$headers = @{Authorization="Bearer $key"}
$directory = Join-Path ([IO.Path]::GetTempPath()) ("CM test " + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $directory
$config = Join-Path $directory 'service.local.json'
$settings = @{
    Port=$Port; LlamaPort=$LlamaPort; ClientKey=$key; Model='qwen3-4b'
    ManagedLlama=@{ Executable=$LlamaExe; ModelFile=(Resolve-Path -LiteralPath $ModelFile).Path }
}
if ($RuntimeDirectory) { $settings.ManagedLlama.RuntimeDirectory=(Resolve-Path -LiteralPath $RuntimeDirectory).Path }
function Start-TestHost([string]$tag) {
    Start-Process -FilePath $AppPath -ArgumentList @('--console',('"'+$config+'"')) -WorkingDirectory $directory -WindowStyle Hidden -PassThru -RedirectStandardOutput "$directory\$tag.log" -RedirectStandardError "$directory\$tag.err"
}
function Wait-ManagedModel($parent) {
    foreach ($attempt in 1..90) {
        if ($parent.HasExited) { throw "API exited with $($parent.ExitCode)" }
        Start-Sleep -Milliseconds 500
        try { $state = Invoke-RestMethod "$base/v1/status" -Headers $headers -NoProxy -TimeoutSec 5 }
        catch { continue }
        if (!$state.available) { continue }
        $apiListener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $Port -State Listen
        $listener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $LlamaPort -State Listen
        $child = Get-Process -Id $listener.OwningProcess
        if ($apiListener.OwningProcess -ne $parent.Id -or $child.Parent.Id -ne $parent.Id -or $child.Path -ne $LlamaExe) {
            throw 'Unexpected process ownership. No model will be stopped.'
        }
        return $child
    }
    throw 'Timed out waiting for model.'
}
function Stop-TestHost($parent, $child) {
    if ($parent -and !$parent.HasExited) {
        Stop-Process -InputObject $parent
        if (!$parent.WaitForExit(8000)) { throw 'API still running.' }
    }
    if ($child -and !$child.WaitForExit(8000)) { throw 'Managed model survived API termination.' }
}
$parentProcess = $null
$childProcess = $null
$oldKey = $env:CONTEXT_MANAGER_API_KEY
try {
    $settings | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $config -Encoding utf8
    & $AppPath --validate $config
    if ($LASTEXITCODE) { throw 'Configuration validation failed.' }
    $parentProcess = Start-TestHost 'first'
    $childProcess = Wait-ManagedModel $parentProcess
    if ((Invoke-WebRequest "$base/health" -SkipHttpErrorCheck -NoProxy).StatusCode -ne 401) { throw 'Missing auth protection.' }
    $env:CONTEXT_MANAGER_API_KEY = $key
    $first = & "$PSScriptRoot\Test-Llama.ps1" -Port $Port
    Write-Host "PASS: authenticated inference, $($first.usage.total_tokens) tokens"
    $oldPid = $childProcess.Id
    Stop-Process -InputObject $childProcess
    if (!$childProcess.WaitForExit(8000)) { throw 'Test model did not stop.' }
    $ready = Invoke-WebRequest "$base/ready" -Headers $headers -NoProxy -SkipHttpErrorCheck
    if ($ready.StatusCode -ne 503) { throw 'Model loss not detected.' }
    $childProcess = Wait-ManagedModel $parentProcess
    if ($oldPid -eq $childProcess.Id) { throw 'No replacement model.' }
    Write-Host 'PASS: model exit -> 503 -> automatic restart'
    Stop-TestHost $parentProcess $childProcess
    Write-Host 'PASS: API exit released the managed model'
    $parentProcess = Start-TestHost 'second'
    $childProcess = Wait-ManagedModel $parentProcess
    $last = & "$PSScriptRoot\Test-Llama.ps1" -Port $Port
    Write-Host "PASS: restart and inference, $($last.usage.total_tokens) tokens"
    foreach ($file in Get-ChildItem -LiteralPath $directory -File -Exclude '*.json') {
        if (Select-String -LiteralPath $file.FullName -Pattern $key,'별빛나루' -SimpleMatch -Quiet) {
            throw 'Sensitive data found in test logs.'
        }
    }
} finally {
    $env:CONTEXT_MANAGER_API_KEY = $oldKey
    try { Stop-TestHost $parentProcess $childProcess }
    finally {
        if (Test-Path -LiteralPath $config) { Remove-Item -LiteralPath $config -Force }
        Write-Host "Test logs: $directory"
    }
}
