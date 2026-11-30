param(
    [Parameter(Mandatory = $true)][string]$OutputDir,
    [string]$DataRoot = "data"
)
$ErrorActionPreference = "Stop"
dotnet run --no-build --project src/TaskOrchestration.Api -- backup --source $DataRoot --output $OutputDir
if ($LASTEXITCODE -ne 0) {
    dotnet run --project src/TaskOrchestration.Api -- backup --source $DataRoot --output $OutputDir
    exit $LASTEXITCODE
}
