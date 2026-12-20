#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory,Position=0)]
    [ValidateSet('Inspect','Initialize','Validate','Install','Start','Stop','Restart','Status','Uninstall')]
    [string]$Action,
    [string]$LlamaExe,
    [string]$ModelFile,
    [string]$RuntimeDirectory,
    [int]$ContextSize = 8192,
    [int]$GpuLayers = 99,
    [int]$Port = 8091,
    [int]$LlamaPort = 18081,
    [int]$WaitSeconds = 120
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$name = 'ContextManager'
$root = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $root 'ContextManager.Api.exe'
$settingsDir = Join-Path $env:ProgramData 'ContextManager'
$config = Join-Path $settingsDir 'service.local.json'
$command = '"{0}" --service "{1}"' -f $exe,$config

function Test-Package {
    $manifest = Join-Path $root 'SHA256SUMS.txt'
    $expected = @{}
    foreach ($line in Get-Content -LiteralPath $manifest -Encoding UTF8) {
        if ($line -notmatch '^([a-fA-F0-9]{64})  (.+)$') { throw 'Invalid package manifest.' }
        $part = $Matches[2]
        if ($expected.ContainsKey($part)) { throw 'Duplicate manifest entry.' }
        $expected[$part] = $Matches[1]
    }
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -File -Force) {
        if ($item.FullName -eq $manifest) { continue }
        $part = $item.FullName.Substring($root.Length + 1).Replace('\','/')
        if (!$expected.ContainsKey($part) -or (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ne $expected[$part]) {
            throw "Unexpected or modified file: $part"
        }
        $expected.Remove($part)
    }
    if ($expected.Count -or !(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Incomplete package.' }
    Write-Host 'Package files verified.'
}

function Invoke-ServiceControl {
    & "$env:SystemRoot\System32\sc.exe" @args
    if ($LASTEXITCODE) { throw "Service configuration failed ($LASTEXITCODE)." }
}

function Get-Registration {
    $registration = Get-CimInstance -ClassName Win32_Service -Filter "Name='ContextManager'"
    if ($registration -and ($registration.PathName -ne $command -or $registration.StartName -ne 'NT AUTHORITY\LocalService')) {
        throw 'An unrelated service or another installation uses this name. No changes made.'
    }
    return $registration
}

function Set-PrivateAccess([switch]$ServiceRead) {
    if ((Get-Item -LiteralPath $settingsDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Refusing to change permissions on a linked directory.'
    }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in 'S-1-5-18','S-1-5-32-544') {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ($ServiceRead) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            'NT SERVICE\ContextManager','ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $settingsDir -AclObject $acl
}

function Test-LocalFile {
    if (!(Test-Path -LiteralPath $config -PathType Leaf)) { throw 'Initialize or provision service.local.json first.' }
    foreach ($entry in $settingsDir,$config) {
        $item = Get-Item -LiteralPath $entry -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked settings paths are not allowed.' }
        $acl = Get-Acl -LiteralPath $entry
        $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin @('S-1-5-18','S-1-5-32-544',[Security.Principal.WindowsIdentity]::GetCurrent().User.Value)) {
            throw 'Check settings ownership.'
        }
        if ($entry -eq $config -and $acl.AreAccessRulesProtected) { throw 'Settings must inherit the private directory permissions.' }
        foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -ne 'Allow') { continue }
            if ($rule.IdentityReference.Value -in 'S-1-5-18','S-1-5-32-544') { continue }
            if ($rule.IdentityReference.Value -eq $script:serviceSid -and
                !($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::Write)) { continue }
            throw 'Unexpected settings access. Only SYSTEM, Administrators and the service may read configuration.'
        }
    }
    & $exe --validate $config
    if ($LASTEXITCODE) { throw 'Invalid service settings.' }
    $parsed = Get-Content -Raw -LiteralPath $config -Encoding UTF8 | ConvertFrom-Json
    if (!$parsed.PSObject.Properties['Port'] -or !$parsed.PSObject.Properties['LlamaPort']) {
        throw 'Set Port and LlamaPort explicitly in the service configuration.'
    }
}

function Wait-Api {
    $settings = Get-Content -Raw -LiteralPath $config -Encoding UTF8 | ConvertFrom-Json
    $deadline = [DateTime]::UtcNow.AddSeconds($WaitSeconds)
    $state = 'starting'
    do {
        Start-Sleep -Seconds 1
        $registration = Get-Registration
        if (!$registration -or $registration.State -eq 'Stopped') { throw 'Service stopped. Inspect the Windows Application log.' }
        $listener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $settings.Port -State Listen -ErrorAction SilentlyContinue
        if (!$listener -or $listener.OwningProcess -ne $registration.ProcessId) { continue }
        $request = [Net.HttpWebRequest]::Create("http://127.0.0.1:$($settings.Port)/v1/status")
        $request.Proxy = $null
        $request.AllowAutoRedirect = $false
        $request.Timeout = 8000
        $request.Headers['Authorization'] = "Bearer $($settings.ClientKey)"
        try {
            $response = $request.GetResponse()
            try {
                $reader = [IO.StreamReader]::new($response.GetResponseStream())
                try { $state = ($reader.ReadToEnd() | ConvertFrom-Json).status } finally { $reader.Dispose() }
            } finally { $response.Dispose() }
        } catch [Net.WebException] { $state = 'unreachable' }
        if ($state -in 'available','busy') { Write-Host "ContextManager: $state"; return }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Service started but model state is $state. Check model files, access rights, runtime and ports."
}

if ($Action -eq 'Inspect') { Test-Package; return }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run in an elevated PowerShell session on the deployment machine.'
}
if ($root -ne (Join-Path $env:ProgramFiles 'ContextManager\app')) {
    throw 'Extract the package directly into Program Files\ContextManager\app before service setup.'
}
if ($WaitSeconds -lt 1) { throw 'WaitSeconds must be positive.' }
$installed = Get-Registration
$serviceSid = ''
if ($installed) {
    $serviceSid = [Security.Principal.NTAccount]::new('NT SERVICE\ContextManager').Translate([Security.Principal.SecurityIdentifier]).Value
}
if ($Action -in 'Initialize','Validate','Install','Start','Restart') { Test-Package }
if ($Action -eq 'Initialize') {
    if ($installed -or (Test-Path -LiteralPath $settingsDir)) { throw 'Existing service or settings directory. Nothing overwritten.' }
    if (!$LlamaExe -or !$ModelFile) { throw 'Supply -LlamaExe and -ModelFile.' }
    $managed = [ordered]@{
        Executable=(Resolve-Path -LiteralPath $LlamaExe).Path
        ModelFile=(Resolve-Path -LiteralPath $ModelFile).Path
        ContextSize=$ContextSize; GpuLayers=$GpuLayers; DisableReasoning=$true
    }
    if ($RuntimeDirectory) { $managed.RuntimeDirectory = (Resolve-Path -LiteralPath $RuntimeDirectory).Path }
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $settings = [ordered]@{
        Port=$Port; LlamaPort=$LlamaPort; ClientKey=[BitConverter]::ToString($bytes).Replace('-','')
        Model='local-chat'; Alias='local-chat'; TimeoutSeconds=120; SafetyMarginTokens=256; ManagedLlama=$managed
    }
    $null = New-Item -Path $settingsDir -ItemType Directory
    Set-PrivateAccess
    $settings | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $config -Encoding UTF8
    Write-Host "Private settings created at $config"
    Test-LocalFile
    return
}
if ($Action -in 'Validate','Install','Start','Restart') { Test-LocalFile }
if ($Action -eq 'Validate') { return }
if ($Action -eq 'Install') {
    if ($installed) { throw 'Already installed. Use Start or Restart.' }
    $settings = Get-Content -Raw -LiteralPath $config -Encoding UTF8 | ConvertFrom-Json
    $ports = @($settings.Port)
    if ($settings.PSObject.Properties['ManagedLlama'] -and $settings.ManagedLlama) { $ports += $settings.LlamaPort }
    if (Get-NetTCPConnection -State Listen -LocalPort $ports -ErrorAction SilentlyContinue) { throw 'Deployment port already in use.' }
    $created = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
        Name=$name; DisplayName='ContextManager'; PathName=$command; ServiceType=[uint32]16
        ErrorControl=[uint32]1; StartMode='Manual'; StartName='NT AUTHORITY\LocalService'
    }
    if ($created.ReturnValue -ne 0) { throw "Service registration failed ($($created.ReturnValue))." }
    try {
        Invoke-ServiceControl sidtype $name unrestricted
        Set-PrivateAccess -ServiceRead
        if (![Diagnostics.EventLog]::SourceExists($name)) { [Diagnostics.EventLog]::CreateEventSource($name,'Application') }
        Invoke-ServiceControl failure $name reset= 86400 actions= restart/5000/restart/15000/restart/60000
        Invoke-ServiceControl failureflag $name 1
        Invoke-ServiceControl config $name start= delayed-auto
    } catch {
        Invoke-ServiceControl delete $name
        Set-PrivateAccess
        throw
    }
    Start-Service -Name $name
    Wait-Api
    return
}
if (!$installed) { throw 'ContextManager is not installed.' }
switch ($Action) {
    'Start' { Start-Service -Name $name; Wait-Api }
    'Restart' { Restart-Service -Name $name; Wait-Api }
    'Stop' { Stop-Service -Name $name }
    'Status' {
        Get-Service -Name $name | Select-Object Name,Status
        if ($installed.State -eq 'Running') { Test-LocalFile; Wait-Api }
    }
    'Uninstall' {
        Stop-Service -Name $name
        Invoke-ServiceControl delete $name
        Set-PrivateAccess
        Write-Host 'Service removed. Package, event log source, settings and models retained.'
    }
}
