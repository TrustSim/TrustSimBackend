param(
    [ValidatePattern('^trustsim_(db|demo_[a-z0-9_]+)$')]
    [string]$Database = 'trustsim_demo_recording'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    & dotnet ef database update --project TrustSimBackend.Infrastructure --startup-project TrustSimBackend.API --connection "Host=localhost;Port=5433;Database=$Database;Username=postgres;Password=postgres"
    if ($LASTEXITCODE -ne 0) { throw 'Local Docker database update failed.' }
}
finally {
    Pop-Location
}
