param(
    [string]$OutputDir = "artifacts/publish",
    [string]$Configuration = "Release",
    [switch]$SkipFrontendBuild
)
$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$TargetRoot = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $RepoRoot $OutputDir }

if (-not $SkipFrontendBuild) {
    Push-Location $RepoRoot
    try {
        npm --prefix web ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed" }
        npm --prefix web run build
        if ($LASTEXITCODE -ne 0) { throw "frontend build failed" }
    } finally {
        Pop-Location
    }
}

$ApiOut = Join-Path $TargetRoot "api"
$RunnerOut = Join-Path $TargetRoot "runner"
New-Item -ItemType Directory -Force -Path $ApiOut, $RunnerOut, (Join-Path $TargetRoot "data") | Out-Null

dotnet publish (Join-Path $RepoRoot "src/TaskOrchestration.Api/TaskOrchestration.Api.csproj") -c $Configuration -o $ApiOut --no-restore
if ($LASTEXITCODE -ne 0) {
    dotnet publish (Join-Path $RepoRoot "src/TaskOrchestration.Api/TaskOrchestration.Api.csproj") -c $Configuration -o $ApiOut
    if ($LASTEXITCODE -ne 0) { throw "API publish failed" }
}

dotnet publish (Join-Path $RepoRoot "src/TaskOrchestration.Runner/TaskOrchestration.Runner.csproj") -c $Configuration -o $RunnerOut --no-restore
if ($LASTEXITCODE -ne 0) {
    dotnet publish (Join-Path $RepoRoot "src/TaskOrchestration.Runner/TaskOrchestration.Runner.csproj") -c $Configuration -o $RunnerOut
    if ($LASTEXITCODE -ne 0) { throw "Runner publish failed" }
}

$WwwRoot = Join-Path $ApiOut "wwwroot"
if (Test-Path $WwwRoot) { Remove-Item -Recurse -Force $WwwRoot }
New-Item -ItemType Directory -Force -Path $WwwRoot | Out-Null
Copy-Item -Recurse -Force (Join-Path $RepoRoot "web/dist/*") $WwwRoot

$ApiProdCfg = @{
    Urls = "http://0.0.0.0:5080"
    Storage = @{ Root = "../data" }
    RunnerTiming = @{ HeartbeatSeconds = 5; OnlineTimeoutSeconds = 20; LeaseSeconds = 60 }
    Logging = @{ LogLevel = @{ Default = "Information"; "Microsoft.AspNetCore" = "Warning" } }
    AllowedHosts = "*"
} | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $ApiOut "appsettings.Production.json"), $ApiProdCfg, (New-Object System.Text.UTF8Encoding($false)))

$RunnerProdCfg = @{
    Runner = @{ ApiBaseUrl = "http://127.0.0.1:5080"; MaxLocalSlots = 16 }
    Storage = @{ Root = "../data" }
    RunnerTiming = @{ HeartbeatSeconds = 5; OnlineTimeoutSeconds = 20; LeaseSeconds = 60 }
    Repositories = @{ GitExecutable = "git"; SvnExecutable = "svn"; CommandTimeoutSeconds = 300 }
    Logging = @{ LogLevel = @{ Default = "Information" } }
} | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $RunnerOut "appsettings.Production.json"), $RunnerProdCfg, (New-Object System.Text.UTF8Encoding($false)))

$StartApiPs1 = @'
param([string]$Environment = "Production")
$env:ASPNETCORE_ENVIRONMENT = $Environment
Set-Location $PSScriptRoot
& "$PSScriptRoot\TaskOrchestration.Api.exe" @args
'@
[System.IO.File]::WriteAllText((Join-Path $ApiOut "start-api.ps1"), $StartApiPs1, (New-Object System.Text.UTF8Encoding($false)))

$StartRunnerPs1 = @'
param([string]$Environment = "Production")
$env:DOTNET_ENVIRONMENT = $Environment
Set-Location $PSScriptRoot
& "$PSScriptRoot\TaskOrchestration.Runner.exe" @args
'@
[System.IO.File]::WriteAllText((Join-Path $RunnerOut "start-runner.ps1"), $StartRunnerPs1, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Packaged TaskOrchestration successfully at $TargetRoot"
