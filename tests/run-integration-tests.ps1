# Runs the Identity integration tests against the isolated test database.
# Server credentials come from the Web project's user secrets (ConnectionStrings:DefaultConnection);
# only the database name is swapped. The test-account password is read from the git-ignored
# tests/identity-test.local.env file (ERP_IDENTITY_TEST_PASSWORD=...). Nothing is printed or persisted.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$testDatabase = 'enterprise_erp_identity_test_20261110'

$envFile = Join-Path $PSScriptRoot 'identity-test.local.env'
if (-not (Test-Path $envFile)) { throw "Create $envFile containing ERP_IDENTITY_TEST_PASSWORD=<test password>." }
$password = (Get-Content $envFile | Where-Object { $_ -like 'ERP_IDENTITY_TEST_PASSWORD=*' } | Select-Object -First 1) -replace '^ERP_IDENTITY_TEST_PASSWORD=', ''
if (-not $password) { throw "ERP_IDENTITY_TEST_PASSWORD is missing from $envFile." }

$secret = dotnet user-secrets list --project (Join-Path $root 'src/EnterpriseERP.Web') | Where-Object { $_ -like 'ConnectionStrings:DefaultConnection = *' }
if (-not $secret) { throw 'ConnectionStrings:DefaultConnection is not set in user secrets.' }
$connection = ($secret -split ' = ', 2)[1] -replace '(?i)(^|;)\s*Database\s*=[^;]*', "`$1Database=$testDatabase"

$env:ERP_IDENTITY_TEST_CONNECTION = $connection
$env:ERP_IDENTITY_TEST_PASSWORD = $password
try { dotnet test (Join-Path $root 'tests/EnterpriseERP.IntegrationTests') @args }
finally { Remove-Item Env:ERP_IDENTITY_TEST_CONNECTION, Env:ERP_IDENTITY_TEST_PASSWORD -ErrorAction SilentlyContinue }
