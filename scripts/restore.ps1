param(
    [Parameter(Mandatory = $true)][string]$BackupDir,
    [Parameter(Mandatory = $true)][string]$TargetDataRoot,
    [switch]$Overwrite,
    [switch]$SourceIsolated
)
$ErrorActionPreference = "Stop"
$extra = @()
if ($Overwrite) { $extra += "--overwrite" }
if ($SourceIsolated) { $extra += "--source-isolated" }
dotnet run --no-build --project src/TaskOrchestration.Api -- restore --backup $BackupDir --target $TargetDataRoot @extra
if ($LASTEXITCODE -ne 0) {
    dotnet run --project src/TaskOrchestration.Api -- restore --backup $BackupDir --target $TargetDataRoot @extra
    exit $LASTEXITCODE
}
