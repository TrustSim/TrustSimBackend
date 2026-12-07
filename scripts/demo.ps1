[CmdletBinding()]
param(
    [ValidateSet('Seed', 'Serve')]
    [string]$Mode = 'Seed',
    [ValidatePattern('^trustsim_demo_[a-z0-9_]+$')]
    [string]$Database = 'trustsim_demo_recording',
    [ValidateRange(1, 15)]
    [int]$RedisDatabase = 2
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$env:ASPNETCORE_ENVIRONMENT = 'Demo'
$env:DOTNET_ENVIRONMENT = 'Demo'
$env:ConnectionStrings__DefaultConnection = "Host=localhost;Port=55432;Database=$Database;Username=postgres;Password=trustsim-demo-local"
$env:ConnectionStrings__Redis = "localhost:56379,defaultDatabase=$RedisDatabase"
$env:JwtSettings__SecretKey = 'trustsim-demo-local-secret-key-not-for-deployment'
$env:SoftHsm__BaseUrl = 'http://localhost:58080'
$env:SoftHsm__ApiKey = 'trustsim-demo-crypto-local'
$env:SoftHsm__EnableRemoteHsm = 'true'
$env:Minio__Endpoint = 'http://localhost:59000'
$env:Minio__PublicUrl = 'http://localhost:59000'
$env:Minio__AccessKey = 'trustsimdemo'
$env:Minio__SecretKey = 'trustsim-demo-storage'
$env:Minio__Bucket = 'trustsim-demo-files'
$env:Logging__LogLevel__Default = 'Warning'
$env:DigitalSignature__TsaUrl = 'http://127.0.0.1:1/demo-tsa'
$env:DigitalSignature__CertPath = Join-Path ([System.IO.Path]::GetTempPath()) "trustsim-demo-$Database.pfx"
$env:ASPNETCORE_URLS = 'http://localhost:5192'

$arguments = @('run', '--project', (Join-Path $repo 'TrustSimBackend.API'), '--no-launch-profile')
if ($Mode -eq 'Seed') {
    $arguments += @('--', '--seed-demo')
}

& dotnet @arguments
exit $LASTEXITCODE
