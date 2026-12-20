#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Dotnet = 'dotnet',
    [string]$RestoreSource
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
$version = ([xml](Get-Content -LiteralPath "$root\Directory.Build.props" -Raw)).Project.PropertyGroup.Version
$name = "ContextManager-$version-win-x64"
$stage = Join-Path $output $name
$zip = "$stage.zip"
foreach ($target in $stage,$zip,"$zip.sha256") {
    if (Test-Path -LiteralPath $target) { throw "Use a fresh output folder. Already exists: $target" }
}
$null = New-Item -ItemType Directory -Path $stage
$restore = @()
if ($RestoreSource) { $restore += "-p:RestoreSources=$RestoreSource" }
Push-Location $root
try {
    & $Dotnet publish src/ContextManager.Api -r win-x64 -c Release --self-contained true --disable-build-servers -p:DebugType=None -p:DebugSymbols=false -o $stage @restore
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    $null = New-Item -ItemType Directory -Path "$stage\docs","$stage\scripts"
    foreach ($file in 'Manage-Service.ps1','Test-Llama.ps1','Test-Inference.ps1','Test-Context.ps1','Test-ContextPlan.ps1','Test-Deployment.ps1') {
        Copy-Item -LiteralPath "$root\scripts\$file" -Destination "$stage\scripts"
    }
    Copy-Item -LiteralPath "$root\README.md","$root\deploy\service.example.json" -Destination $stage
    Copy-Item -Path "$root\docs\PHASE_*.md" -Destination "$stage\docs"
    $null = New-Item -ItemType Directory -Path "$stage\design\phase2"
    foreach ($file in 'schema.sql','resume.sql','verify_schema.py','example.json') {
        Copy-Item -LiteralPath "$root\design\phase2\$file" -Destination "$stage\design\phase2"
    }
    $hashes = foreach ($file in Get-ChildItem -LiteralPath $stage -File -Force -Recurse | Sort-Object FullName) {
        $part = [IO.Path]::GetRelativePath($stage, $file.FullName).Replace('\','/')
        if ($part -match '\.(log|db|sqlite|gguf|key|pfx|env|local\.json)$') { throw "Unexpected private file: $part" }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        "$hash  $part"
    }
    $hashes | Set-Content -LiteralPath "$stage\SHA256SUMS.txt" -Encoding utf8
    & "$stage\scripts\Manage-Service.ps1" Inspect
    [IO.Compression.ZipFile]::CreateFromDirectory($stage,$zip)
    $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    "$digest  $name.zip" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
    Get-Item -LiteralPath $zip,"$zip.sha256" | Select-Object FullName,Length
} finally { Pop-Location }
