param(
    [Parameter(Mandatory = $true)][string]$BackupDir,
    [Parameter(Mandatory = $true)][string]$TargetDataRoot,
    [switch]$Overwrite
)
$ErrorActionPreference = "Stop"
$extra = @()
if ($Overwrite) { $extra += "--overwrite" }
dotnet run --no-build --project src/TaskOrchestration.Api -- restore --backup $BackupDir --target $TargetDataRoot @extra
if ($LASTEXITCODE -ne 0) {
    dotnet run --project src/TaskOrchestration.Api -- restore --backup $BackupDir --target $TargetDataRoot @extra
    exit $LASTEXITCODE
}
