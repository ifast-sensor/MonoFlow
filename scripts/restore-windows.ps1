#requires -Version 7.0
# Works with a published Windows application; service/IIS control stays manual.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$AppDirectory,
    [Parameter(Mandatory=$true)][string]$Bundle,
    [string]$OutputDirectory,
    [string]$DotNet = 'dotnet',
    [switch]$Execute
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'Run this entry point on Windows with PowerShell 7 or later.' }
$app = (Resolve-Path -LiteralPath $AppDirectory).ProviderPath
$backup = (Resolve-Path -LiteralPath $Bundle).ProviderPath
$dll = Join-Path $app 'MonoFlow.Web.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'MonoFlow.Web.dll was not found in AppDirectory.' }
$names = @('Recovery__Bundle', 'Recovery__Directory')
$previous = @{}
foreach ($name in $names) { $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
Push-Location -LiteralPath $app
try {
    $env:Recovery__Bundle = $backup
    if (-not $Execute) {
        & $DotNet $dll --check-recovery-bundle
        if ($LASTEXITCODE -ne 0) { throw 'Backup integrity check failed; nothing was restored.' }
        Write-Host 'Check only. Use -Execute -OutputDirectory <protected directory> to restore into a NEW database and file directory.'
        return
    }
    if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { throw 'Execute requires OutputDirectory.' }
    if ([string]::IsNullOrWhiteSpace($env:Recovery__AdminConnection) -or [string]::IsNullOrWhiteSpace($env:ConnectionStrings__MonoFlow)) {
        throw 'Set process-only Recovery__AdminConnection and ConnectionStrings__MonoFlow (runtime account) first. Do not pass passwords as script arguments.'
    }
    Get-Command pg_restore -ErrorAction Stop | Out-Null
    $env:Recovery__Directory = [IO.Path]::GetFullPath($OutputDirectory)
    & $DotNet $dll --restore-recovery
    if ($LASTEXITCODE -ne 0) { throw 'Recovery failed. Keep recovery-incomplete.json and partial output for diagnosis; do not switch the application.' }
    Write-Host 'Prepared for manual switch. Read restore-result.json and arrange a maintenance window (see scripts/RECOVERY.md), stop ALL application instances, update the database name and Storage__Root together, grant the runtime identity access to the new files, preserve the matching key ring/configuration, then start and check /health/ready and attachments before reopening public access.'
    Write-Host 'The script did not stop/start the application, change its configuration, or replace the old database/files.'
}
finally {
    Pop-Location
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
    # The recovery administrator credential is temporary and must not be inherited by a later application start.
    Remove-Item Env:Recovery__AdminConnection -ErrorAction SilentlyContinue
}
