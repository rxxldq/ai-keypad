param([string] $Output = 'dist')
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$localSettings = Join-Path $PSScriptRoot 'build.local.json'
$sdk = $env:AIKEYPAD_DOTNET
if (-not $sdk -and (Test-Path -LiteralPath $localSettings)) {
    $sdk = (Get-Content -LiteralPath $localSettings -Raw | ConvertFrom-Json).dotnet
}
if (-not $sdk) {
    $sdk = Get-Command dotnet.exe -All -CommandType Application | Where-Object {
        Test-Path (Join-Path (Split-Path -Parent $_.Source) 'sdk/10.*') -PathType Container
    } | Select-Object -First 1 -ExpandProperty Source
    if (-not $sdk) { throw '.NET 10 SDK not found. Set AIKEYPAD_DOTNET or install .NET 10 on PATH.' }
}
if (Test-Path -LiteralPath $sdk -PathType Container) { $sdk = Join-Path $sdk 'dotnet.exe' }
$sdk = (Resolve-Path -LiteralPath $sdk).Path
$env:DOTNET_ROOT = Split-Path -Parent $sdk
if (-not $env:DOTNET_CLI_HOME) {
    $localHome = Join-Path $env:DOTNET_ROOT 'home'
    if (Test-Path -LiteralPath $localHome -PathType Container) { $env:DOTNET_CLI_HOME = $localHome }
}
if (-not $env:NUGET_PACKAGES) {
    $localCache = Join-Path $env:DOTNET_ROOT 'nuget'
    if (Test-Path -LiteralPath $localCache -PathType Container) { $env:NUGET_PACKAGES = $localCache }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$testProject = Join-Path $PSScriptRoot 'tests\AiKeypad.Tests\AiKeypad.Tests.csproj'
$appProject = Join-Path $PSScriptRoot 'src\AiKeypad\AiKeypad.csproj'
$logDirectory = Join-Path $PSScriptRoot '.artifacts'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$buildLog = Join-Path $logDirectory 'build.log'
[System.IO.File]::WriteAllText($buildLog, '', (New-Object System.Text.UTF8Encoding($false)))

function Invoke-Dotnet([string[]] $Arguments) {
    $previousErrorAction = $ErrorActionPreference
    try {
        # Windows PowerShell wraps native stderr in ErrorRecord; preserve the full test
        # report and judge success by the native exit code, not the output stream.
        $ErrorActionPreference = 'Continue'
        & $sdk @Arguments 2>&1 | Tee-Object -FilePath $buildLog -Append | Out-Host
        $nativeExitCode = $LASTEXITCODE
    } finally { $ErrorActionPreference = $previousErrorAction }
    if ($nativeExitCode -ne 0) { throw "dotnet failed with exit code $nativeExitCode" }
}

Push-Location $PSScriptRoot
try {
    $restoreOptions = @('-p:NuGetAudit=false')
    if ($env:NUGET_PACKAGES -and (Test-Path -LiteralPath $env:NUGET_PACKAGES -PathType Container)) {
        $restoreOptions += @('--source', $env:NUGET_PACKAGES)
    }
    Invoke-Dotnet (@('restore', $testProject) + $restoreOptions)
    $previousLocal = $env:LOCALAPPDATA
    try {
        # Tests of logging must stay inside this checkout.
        $env:LOCALAPPDATA = Join-Path $logDirectory 'test-localappdata'
        $trxName = 'tests-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.trx'
        Invoke-Dotnet @('test', $testProject, '-c', 'Release', '--no-restore', '--logger', 'console;verbosity=normal', '--logger', ('trx;LogFileName=' + $trxName), '--results-directory', (Join-Path $logDirectory 'test-results'))
    } finally { $env:LOCALAPPDATA = $previousLocal }
    Invoke-Dotnet (@('restore', $appProject, '-r', 'win-x64', '-p:SelfContained=true', '-p:PublishReadyToRun=true') + $restoreOptions)
    $publishDirectory = Join-Path $PSScriptRoot $Output
    Invoke-Dotnet @('publish', $appProject, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--no-restore', '-o', $publishDirectory, '-p:PublishReadyToRun=true', '-p:PublishTrimmed=false', '-p:PublishSingleFile=false', '-p:SatelliteResourceLanguages=zh-Hans')
    $previousCheck = $env:AIKEYPAD_TEXT_CHECK_OUTPUT
    try {
        $env:AIKEYPAD_TEXT_CHECK_OUTPUT = $publishDirectory
        Invoke-Dotnet @('test', $testProject, '-c', 'Release', '--no-build', '--no-restore', '--filter', 'FullyQualifiedName~SourceAndPackageTextContainNoMachineContent')
    } finally { $env:AIKEYPAD_TEXT_CHECK_OUTPUT = $previousCheck }
    Write-Output "Build completed: tests passed; self-contained win-x64 ReadyToRun output: $Output\"
} finally { Pop-Location }
