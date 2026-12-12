$ErrorActionPreference = 'Stop'
Set-Location (Resolve-Path (Join-Path $PSScriptRoot '..'))
$root = (Get-Location).Path
$env:DOTNET_ROLL_FORWARD = if ($env:DOTNET_ROLL_FORWARD) { $env:DOTNET_ROLL_FORWARD } else { 'Major' }
$results = Join-Path $root ('TestResults/lr3-{0}-{1}' -f (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ'), $PID)
New-Item -ItemType Directory -Path $results -Force | Out-Null
Write-Host "Results: $results"

function Invoke-Checked {
    param([string]$Name, [string[]]$Arguments)
    & $Name @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

function Test-PortAvailable {
    param([int]$Port)
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
    try { $listener.Start() } finally { $listener.Stop() }
}

function Wait-ForUrl {
    param([string]$Url, [System.Diagnostics.Process]$Api, [System.Diagnostics.Process]$Frontend)
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if ($Api.HasExited -or $Frontend.HasExited) {
            throw "API or frontend stopped. See $results/api.log and $results/frontend.log."
        }
        try {
            Invoke-WebRequest -Uri $Url -TimeoutSec 5 -UseBasicParsing | Out-Null
            return
        } catch {
            Start-Sleep -Seconds 2
        }
    }
    throw "Timed out waiting for $Url"
}

$architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
$env:EVENTPLATFORM_LR3_CONTAINER_PLATFORM = switch ($architecture) {
    'Arm64' { 'linux/arm64' }
    'X64' { 'linux/amd64' }
    default { throw "Unsupported container architecture: $architecture" }
}
$compose = @('compose', '-p', "eventplatform-lr3-$PID", '-f', 'tests/docker-compose.lr3.yml')
$apiPort = if ($env:EVENTPLATFORM_LR3_API_PORT) { [int]$env:EVENTPLATFORM_LR3_API_PORT } else { 35220 }
$frontendPort = if ($env:EVENTPLATFORM_LR3_FRONTEND_PORT) { [int]$env:EVENTPLATFORM_LR3_FRONTEND_PORT } else { 33000 }
if ($apiPort -eq $frontendPort) { throw 'API and frontend ports must differ.' }
Test-PortAvailable $apiPort
Test-PortAvailable $frontendPort
$apiUrl = "http://127.0.0.1:$apiPort"
$env:EVENTPLATFORM_E2E_URL = "http://127.0.0.1:$frontendPort"
$env:EVENTPLATFORM_E2E_SCREENSHOTS = Join-Path $results 'screenshots'
$api = $null
$frontend = $null
$composeStarted = $false

try {
    Invoke-Checked dotnet @('test', 'tests/EventPlatform.UnitTests/EventPlatform.UnitTests.csproj', '-m:1', '--settings', 'tests/lr3.runsettings', '--collect', 'XPlat Code Coverage', '--logger', 'trx;LogFileName=unit.trx', '--results-directory', $results)

    $python = if ($IsWindows) { if (Get-Command py -ErrorAction SilentlyContinue) { 'py' } else { 'python' } } else { 'python3' }
    $pythonArgs = if ($python -eq 'py') { @('-3', 'tests/check-lr3-coverage.py', $results) } else { @('tests/check-lr3-coverage.py', $results) }
    & $python @pythonArgs | Tee-Object -FilePath (Join-Path $results 'coverage.txt')
    if ($LASTEXITCODE -ne 0) { throw "Coverage check failed with exit code $LASTEXITCODE" }

    Invoke-Checked docker @('info', '--format', '{{.ServerVersion}}')
    if (-not (Test-Path 'frontend/node_modules/next/dist/bin/next')) {
        $npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
        Invoke-Checked $npm @('--prefix', 'frontend', 'ci')
    }
    $composeStarted = $true
    Invoke-Checked docker ($compose + @('up', '-d', '--wait', '--wait-timeout', '120'))
    $postgresAddress = & docker @compose port postgres 5432
    if ($LASTEXITCODE -ne 0) { throw 'Could not find PostgreSQL port.' }
    $redisAddress = & docker @compose port redis 6379
    if ($LASTEXITCODE -ne 0) { throw 'Could not find Redis port.' }
    $postgresPort = ($postgresAddress.Trim() -split ':')[-1]
    $redisPort = ($redisAddress.Trim() -split ':')[-1]

    Invoke-Checked dotnet @('build', 'src/EventPlatform.API/EventPlatform.API.csproj', '-m:1')
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:ConnectionStrings__DefaultConnection = "Host=127.0.0.1;Port=$postgresPort;Database=eventplatform;Username=postgres;Password=postgres"
    $env:ConnectionStrings__Redis = "127.0.0.1:$redisPort"
    $env:JwtSettings__Secret = 'local-eventplatform-lr3-test-secret-only'
    $env:JwtSettings__Issuer = 'EventPlatform'
    $env:JwtSettings__Audience = 'EventPlatform'
    $env:JwtSettings__ExpiresInMinutes = '60'
    $env:JwtSettings__RefreshTokenExpiresInDays = '7'
    $env:StripeSettings__SecretKey = 'sk_test_eventplatform_lr3'
    $env:StripeSettings__WebhookSecret = 'whsec_eventplatform_lr3'
    $env:EmailSettings__SmtpHost = '127.0.0.1'
    $env:EmailSettings__SmtpPort = '1'
    $env:EmailSettings__SenderName = 'EventPlatform'
    $env:EmailSettings__SenderEmail = 'lab@example.com'
    $env:GoogleSettings__ClientId = ''
    $apiDll = Join-Path $root 'src/EventPlatform.API/bin/Debug/net10.0/EventPlatform.API.dll'
    $api = Start-Process -FilePath (Get-Command dotnet).Source -ArgumentList @("`"$apiDll`"", '--urls', $apiUrl) -WorkingDirectory $root -RedirectStandardOutput (Join-Path $results 'api.log') -RedirectStandardError (Join-Path $results 'api-error.log') -PassThru

    $env:NEXT_PUBLIC_API_URL = $apiUrl
    $env:NEXT_TELEMETRY_DISABLED = '1'
    $next = Join-Path $root 'frontend/node_modules/next/dist/bin/next'
    $frontend = Start-Process -FilePath (Get-Command node).Source -ArgumentList @("`"$next`"", 'dev', 'frontend', '--hostname', '127.0.0.1', '--port', "$frontendPort") -WorkingDirectory $root -RedirectStandardOutput (Join-Path $results 'frontend.log') -RedirectStandardError (Join-Path $results 'frontend-error.log') -PassThru

    Wait-ForUrl "$apiUrl/api/events" $api $frontend
    Wait-ForUrl $env:EVENTPLATFORM_E2E_URL $api $frontend

    Invoke-Checked dotnet @('build', 'tests/EventPlatform.PlaywrightTests/EventPlatform.PlaywrightTests.csproj', '-m:1')
    $playwright = Join-Path $root 'tests/EventPlatform.PlaywrightTests/bin/Debug/net10.0/playwright.ps1'
    Invoke-Checked pwsh @('-File', $playwright, 'install', 'chromium')
    Invoke-Checked dotnet @('test', 'tests/EventPlatform.PlaywrightTests/EventPlatform.PlaywrightTests.csproj', '--no-build', '-m:1', '--logger', 'trx;LogFileName=playwright.trx', '--results-directory', $results)
    Write-Host "Results: $results"
} finally {
    foreach ($process in @($frontend, $api)) {
        if ($null -ne $process -and -not $process.HasExited) {
            if ($IsWindows) {
                & taskkill /PID $process.Id /T /F | Out-Null
            } else {
                $process.Kill($true)
            }
            $process.WaitForExit()
        }
    }
    if ($composeStarted) {
        & docker @compose down --volumes --remove-orphans
    }
}
