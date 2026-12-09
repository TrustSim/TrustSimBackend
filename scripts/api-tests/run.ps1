param(
  [ValidateSet('Smoke','Security','Workflow','All')][string]$Suite = 'All',
  [switch]$KeepOnFailure
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$runId = 'r' + [guid]::NewGuid().ToString('N').Substring(0,12)
$pgName = 'trustsim-apitests-pg-' + $runId
$redisName = 'trustsim-apitests-redis-' + $runId
$dbName = 'trustsim_apitests_' + $runId
$report = Join-Path $repo ('artifacts/api-tests/' + $runId)
New-Item -ItemType Directory -Path $report -Force | Out-Null
$failed = $false
$original = @{}
foreach ($name in @('TRUSTSIM_TEST_POSTGRES_CONNECTION','TRUSTSIM_TEST_REDIS_CONNECTION','TRUSTSIM_API_REPORT_DIR')) { $original[$name] = [Environment]::GetEnvironmentVariable($name) }
function Check-Native([string]$step) { if ($LASTEXITCODE -ne 0) { throw "$step failed with exit code $LASTEXITCODE" } }
function Run-Tests([string]$project,[string]$file,[string]$filter,[string]$timeout = '2m') {
  $arguments = @('test',$project,'--results-directory',$report,'--logger',("trx;LogFileName="+$file),'--verbosity','quiet','--blame-hang','--blame-hang-timeout',$timeout,'--blame-hang-dump-type','none')
  if ($filter) { $arguments += @('--filter',$filter) }
  & dotnet @arguments *> (Join-Path $report ($file+'.log'))
  if ($LASTEXITCODE -ne 0) { $script:failed = $true }
}
Push-Location $repo
try {
  & docker info *> $null; Check-Native 'Docker preflight'
  $meta = [ordered]@{ runId=$runId; suite=$Suite; commit=(& git rev-parse HEAD); branch=(& git branch --show-current); dirty=(@(& git status --porcelain).Count -gt 0); startedAt=[DateTime]::UtcNow.ToString('o'); realProviders=$false }
  $meta | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $report 'run.json')
  & docker run --rm -d --name $pgName -p '127.0.0.1::5432' -e 'POSTGRES_PASSWORD=isolated-local-tests-only' -e "POSTGRES_DB=$dbName" pgvector/pgvector:pg16 | Out-Null; Check-Native 'PostgreSQL startup'
  & docker run --rm -d --name $redisName -p '127.0.0.1::6379' redis:7-alpine | Out-Null; Check-Native 'Redis startup'
  $pg = (& docker inspect $pgName | ConvertFrom-Json)[0].NetworkSettings.Ports.'5432/tcp'[0].HostPort
  $redis = (& docker inspect $redisName | ConvertFrom-Json)[0].NetworkSettings.Ports.'6379/tcp'[0].HostPort
  $healthy = $false
  for ($i=0; $i -lt 40; $i++) { & docker exec $pgName pg_isready -U postgres -d $dbName *> $null; if ($LASTEXITCODE -eq 0) { $healthy=$true; break }; Start-Sleep -Milliseconds 500 }
  if (!$healthy) { throw 'PostgreSQL readiness timed out' }
  $env:TRUSTSIM_TEST_POSTGRES_CONNECTION="Host=127.0.0.1;Port=$pg;Database=$dbName;Username=postgres;Password=isolated-local-tests-only"
  $env:TRUSTSIM_TEST_REDIS_CONNECTION="127.0.0.1:$redis"
  $env:TRUSTSIM_API_REPORT_DIR=$report
  # Explicit public extension + schema fixture for legacy PostgreSQL tests; migration is a separate gate.
  Run-Tests 'TrustSimBackend.ApiTests/TrustSimBackend.ApiTests.csproj' 'bootstrap.trx' 'FullyQualifiedName~BootstrapTests'
  if ($failed) { throw 'Test schema bootstrap failed; see bootstrap.trx' }
  $filter = switch ($Suite) {
    'Smoke' { 'FullyQualifiedName~RuntimeInventory|FullyQualifiedName~ValidListRequests|FullyQualifiedName~Login_Pin' }
    'Security' { 'FullyQualifiedName~RuntimeInventory|FullyQualifiedName~Cors_|FullyQualifiedName~ExistingToken|FullyQualifiedName~DisabledAccount|FullyQualifiedName~ReviewAuthorizationTests|FullyQualifiedName~MalformedAndExpiredJwt' }
    'Workflow' { 'FullyQualifiedName~BusinessTests|FullyQualifiedName~HttpConcurrencyTests|FullyQualifiedName~FailureRecoveryTests|FullyQualifiedName~ReviewAuthorizationTests|FullyQualifiedName~InvalidContractTests|FullyQualifiedName~RuntimeInventory' }
    default { 'FullyQualifiedName!~BootstrapTests' }
  }
  Run-Tests 'TrustSimBackend.ApiTests/TrustSimBackend.ApiTests.csproj' 'http.trx' $filter
  if ($Suite -eq 'All' -or $Suite -eq 'Workflow') {
    $existingFilter = if ($Suite -eq 'Workflow') { 'FullyQualifiedName~EscrowSettlementTests|FullyQualifiedName~DisputeWorkflowTests|FullyQualifiedName~InAppContractSigningAndAuctionEligibilityTests|FullyQualifiedName~TransferProofReviewQueueTests|FullyQualifiedName~EkycReviewTests' } else { 'Category!=AuctionAlertLoad' }
    Run-Tests 'TrustSimBackend.Tests/TrustSimBackend.Tests.csproj' 'existing.trx' $existingFilter
    if ($Suite -eq 'All') { Run-Tests 'TrustSimBackend.Tests/TrustSimBackend.Tests.csproj' 'load.trx' 'Category=AuctionAlertLoad' '7m' }
  }
  & python (Join-Path $PSScriptRoot 'report.py') $report
  Check-Native 'Report generation'
  if ($Suite -eq 'All') {
    & python (Join-Path $PSScriptRoot 'coverage_gate.py') $report
    if ($LASTEXITCODE -ne 0) { $failed = $true }
  }
} catch {
  $failed = $true
  $_.Exception.Message | Set-Content -Encoding utf8 (Join-Path $report 'runner-error.txt')
  Write-Host $_.Exception.Message
} finally {
  if (!$failed -or !$KeepOnFailure) {
    & docker stop $pgName $redisName *> $null
  } else { Write-Host "Preserved isolated resources: $pgName $redisName" }
  foreach ($name in $original.Keys) { [Environment]::SetEnvironmentVariable($name,$original[$name]) }
  Pop-Location
}
Write-Host "Reports: $report"
if ($failed) { exit 1 }
exit 0
