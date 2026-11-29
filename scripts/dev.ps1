param([Parameter(Mandatory = $true)][ValidateSet('Api', 'Runner', 'Web')][string]$Service)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$target = switch ($Service) {
    'Api' { Join-Path $repoRoot 'src/TaskOrchestration.Api' }
    'Runner' { Join-Path $repoRoot 'src/TaskOrchestration.Runner' }
    'Web' { Join-Path $repoRoot 'web' }
}
Push-Location $target
try {
    if ($Service -eq 'Web') { & npm.cmd run dev }
    else { & dotnet run }
    if ($LASTEXITCODE -ne 0) { throw "$Service exited with code $LASTEXITCODE" }
}
finally { Pop-Location }
