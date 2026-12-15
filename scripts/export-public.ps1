param(
    [Parameter(Mandatory = $true)][string] $Output,
    [switch] $SkipTests
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$publicImages = @(
    'docs/images/panel-en.png','docs/images/panel-zh.png',
    'docs/images/shot-list-en.png','docs/images/shot-progress-en.png','docs/images/shot-approval-en.png',
    'docs/images/shot-newchat-en.png','docs/images/shot-guide-en.png',
    'docs/images/shot-list-zh.png','docs/images/shot-progress-zh.png','docs/images/shot-approval-zh.png',
    'docs/images/shot-newchat-zh.png','docs/images/shot-guide-zh.png'
)

function Assert-EmptyOutput {
    if (Test-Path -LiteralPath $Output) {
        $item = Get-Item -LiteralPath $Output -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Output must be a regular directory: $Output"
        }
        if (@(Get-ChildItem -LiteralPath $Output -Force).Count -gt 0) { throw "Output directory is not empty: $Output" }
    }
}

function Assert-ListedFiles([string] $folder, [string] $relative) {
    foreach ($item in Get-ChildItem -LiteralPath $folder -Force) {
        $entry = "$relative/$($item.Name)"
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            $issues.Add("Redirected path in public source: $entry")
        } elseif ($item.PSIsContainer) {
            if ($relative -notin 'src/AiKeypad','tests/AiKeypad.Tests' -or $item.Name -notin 'bin','obj') {
                Assert-ListedFiles $item.FullName $entry
            }
        } elseif (-not $listed.Contains($entry)) {
            $issues.Add("File outside the public allow-list: $entry")
        }
    }
}

function Test-PublicFile([string] $relative) {
    if ($relative -cin '.gitattributes','.gitignore','build.ps1','Directory.Build.props','global.json','LICENSE','NOTICE','NuGet.Config',
        'README.md','README.zh-CN.md','SOURCE.md','Version.props','assets/AiKeypad.ico',
        'scripts/export-public.ps1','scripts/generate-icon.ps1','scripts/public-files.txt','scripts/release-check.ps1') { return $true }
    if ($relative -cin $publicImages) { return $true }
    if ($relative -cmatch '^skills/(manager-worker-policy|manager-worker-policy-nimbalyst)/(?:[^/]+/)*(?:LICENSE|[^/]+\.(?:md|json|cjs))$') { return $true }
    if ($relative -cmatch '^docs/quota-setup[^/]*\.md$') { return $true }
    return $relative -cmatch '^(?:src/AiKeypad|tests/AiKeypad\.Tests)/(?!bin/|obj/)(?:[^/]+/)*[^/]+\.(?:cs|xaml|json|txt|csproj|manifest)$'
}

function Get-Sdk {
    $sdk = $env:AIKEYPAD_DOTNET
    $localSettings = Join-Path $repo 'build.local.json'
    if (-not $sdk -and (Test-Path -LiteralPath $localSettings)) { $sdk = (Get-Content -LiteralPath $localSettings -Raw | ConvertFrom-Json).dotnet }
    if (-not $sdk) {
        $sdk = Get-Command dotnet.exe -All -CommandType Application | Where-Object {
            Test-Path (Join-Path (Split-Path -Parent $_.Source) 'sdk/10.*') -PathType Container
        } | Select-Object -First 1 -ExpandProperty Source
        if (-not $sdk) { throw '.NET 10 SDK not found. Set AIKEYPAD_DOTNET or install .NET 10 on PATH.' }
    }
    if (Test-Path -LiteralPath $sdk -PathType Container) { $sdk = Join-Path $sdk 'dotnet.exe' }
    (Resolve-Path -LiteralPath $sdk).Path
}

function Invoke-Dotnet([string[]] $Arguments) {
    $previous = $ErrorActionPreference
    try { $ErrorActionPreference = 'Continue'; & $sdk @Arguments 2>&1 | Out-Host; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = $previous }
    if ($code -ne 0) { throw "dotnet failed with exit code $code" }
}

# The names of internal documents live in a local file that is not exported. A checkout that holds non-public documents under docs
# must have it, so that a missing file cannot silently weaken the check; a clone of the public repository holds none of them and may export without it.
$checker = Join-Path $PSScriptRoot 'release-check.ps1'
$wordList = Join-Path $PSScriptRoot 'release-check.local.json'
$privateCheckout = @(Get-ChildItem -LiteralPath (Join-Path $repo 'docs') -Force | Where-Object { $_.Name -notmatch '^quota-setup(\.en)?\.md$' -and $_.Name -ne 'images' }).Count -gt 0
$hasWordList = Test-Path -LiteralPath $wordList -PathType Leaf

function Invoke-ReleaseCheck([string[]] $Extra) {
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $checker) + $Extra
    if ($hasWordList) { $arguments += @('-WordList', $wordList) }
    if ($privateCheckout) { $arguments += '-RequireWordList' }
    $lines = @(& powershell @arguments)
    $code = $LASTEXITCODE
    $lines | Out-Host
    if ($code -ne 0) { return $false }
    # With the list required, a pass that did not say it used the list is not accepted.
    if ($privateCheckout -and -not ($lines -match '^internal-name list: used')) { throw 'release check passed without using the internal-name list' }
    return $true
}

# Text files are exported with LF, PowerShell scripts with CRLF; the bytes of the text and its BOM are otherwise kept.
function Convert-LineEndings([string] $file, [string] $relative) {
    if ($relative -match '\.(?:png|ico)$') { return }
    $bytes = [IO.File]::ReadAllBytes($file)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $strict = New-Object Text.UTF8Encoding($false, $true)
    $text = $strict.GetString($bytes, $(if ($bom) { 3 } else { 0 }), $bytes.Length - $(if ($bom) { 3 } else { 0 })).Replace("`r`n", "`n")
    if ($relative -like '*.ps1') { $text = $text.Replace("`n", "`r`n") }
    $body = $strict.GetBytes($text)
    if ($bom) { $body = [byte[]](0xEF, 0xBB, 0xBF) + $body }
    [IO.File]::WriteAllBytes($file, $body)
}
function Assert-LineEndings([string] $folder) {
    foreach ($file in Get-ChildItem -LiteralPath $folder -Recurse -File -Force) {
        if ($file.Extension -in '.png', '.ico') { continue }
        $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($file.FullName))
        if ($file.Extension -eq '.ps1') { if ($text -match '(?<!\r)\n') { throw "Line endings: $($file.Name) must use CRLF" } }
        elseif ($text.Contains("`r`n")) { throw "Line endings: $($file.Name) must use LF" }
    }
}

Assert-EmptyOutput
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$listed = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
$issues = New-Object 'Collections.Generic.List[string]'
foreach ($relative in Get-Content -LiteralPath (Join-Path $PSScriptRoot 'public-files.txt') -Encoding UTF8) {
    if ($relative -notmatch '^[A-Za-z0-9._-]+(?:/[A-Za-z0-9._-]+)*$' -or ($relative -split '/') -match '^\.\.?$') {
        $issues.Add("Invalid public file entry: $relative")
        continue
    }
    if (-not (Test-PublicFile $relative)) {
        $issues.Add("File outside the public export scope: $relative")
        continue
    }
    if (-not $listed.Add($relative)) { $issues.Add("Duplicate public file entry: $relative") }
    $from = Join-Path $repo $relative
    if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { $issues.Add("Allow-listed file is missing: $relative"); continue }
    $current = Get-Item -LiteralPath $from -Force
    while ($current.FullName -ne $repo) {
        if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { $issues.Add("Allow-listed file is redirected: $relative"); break }
        $current = Get-Item -LiteralPath (Split-Path -Parent $current.FullName) -Force
    }
}
foreach ($folder in 'src/AiKeypad','tests/AiKeypad.Tests','skills') {
    if ($folder -eq 'skills' -and -not (Test-Path -LiteralPath (Join-Path $repo $folder))) { continue }
    $root = Get-Item -LiteralPath (Join-Path $repo $folder) -Force
    if ($root.Attributes -band [IO.FileAttributes]::ReparsePoint) { $issues.Add("Redirected directory in public source: $folder"); continue }
    Assert-ListedFiles $root.FullName $folder
}
if ($issues.Count) { throw ($issues -join [Environment]::NewLine) }
if ($privateCheckout -and -not $hasWordList) { throw 'scripts/release-check.local.json is missing. This checkout holds non-public documents, so the export needs the local list of internal document names to check against.' }
if (-not $hasWordList) { Write-Output 'Note: no scripts/release-check.local.json here, so internal document names will not be checked (a public clone has none).' }

$parent = Split-Path -Parent $Output
$stage = Join-Path $parent ('.aikeypad-export-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $ready = Join-Path $stage 'ready'
    $source = Join-Path $ready 'source'
    New-Item -ItemType Directory -Path $source | Out-Null
    foreach ($relative in $listed) {
        $to = Join-Path $source $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repo $relative) -Destination $to
        Convert-LineEndings $to $relative
    }
    Assert-LineEndings $source
    if (-not (Invoke-ReleaseCheck @('-Path', $source))) { throw 'release check failed on the exported source tree' }

    $sdk = Get-Sdk
    $env:DOTNET_ROOT = Split-Path -Parent $sdk
    if (-not $env:DOTNET_CLI_HOME) { $h = Join-Path $env:DOTNET_ROOT 'home'; if (Test-Path -LiteralPath $h -PathType Container) { $env:DOTNET_CLI_HOME = $h } }
    if (-not $env:NUGET_PACKAGES) { $n = Join-Path $env:DOTNET_ROOT 'nuget'; if (Test-Path -LiteralPath $n -PathType Container) { $env:NUGET_PACKAGES = $n } }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $restore = @('-p:NuGetAudit=false')
    if ($env:NUGET_PACKAGES -and (Test-Path -LiteralPath $env:NUGET_PACKAGES -PathType Container)) { $restore += @('--source', $env:NUGET_PACKAGES) }

    $version = ([xml](Get-Content -LiteralPath (Join-Path $source 'Version.props') -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^[0-9][A-Za-z0-9.+-]*$') { throw 'Invalid version in Version.props' }
    $name = 'AiKeypad-' + $version + '-win-x64'
    if ($SkipTests) { $name += '-untested' }
    $publish = Join-Path $stage $name
    $build = Join-Path $stage 'build'
    Copy-Item -LiteralPath $source -Destination $build -Recurse
    Push-Location $build
    try {
        $app = Join-Path $build 'src/AiKeypad/AiKeypad.csproj'
        if (-not $SkipTests) {
            $test = Join-Path $build 'tests/AiKeypad.Tests/AiKeypad.Tests.csproj'
            $previousLocal = $env:LOCALAPPDATA
            $previousTemp = $env:TEMP
            $previousTmp = $env:TMP
            try {
                $env:LOCALAPPDATA = Join-Path $stage 'localappdata'
                $env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path (Join-Path $stage 'temp')).FullName
                Invoke-Dotnet (@('restore', $test) + $restore)
                Invoke-Dotnet @('test', $test, '-c', 'Release', '--no-restore', '--logger', 'console;verbosity=minimal')
            } finally {
                $env:LOCALAPPDATA = $previousLocal
                $env:TEMP = $previousTemp
                $env:TMP = $previousTmp
            }
        }
        Invoke-Dotnet (@('restore', $app, '-r', 'win-x64', '-p:SelfContained=true', '-p:PublishReadyToRun=true') + $restore)
        Invoke-Dotnet @('publish', $app, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--no-restore', '-o', $publish,
            '-p:PublishReadyToRun=true', '-p:PublishTrimmed=false', '-p:PublishSingleFile=false', '-p:SatelliteResourceLanguages=zh-Hans', '-p:DebugType=none', '-p:DebugSymbols=false')
    } finally { Pop-Location }

    $publicDocs = @('LICENSE','SOURCE.md','README.md','README.zh-CN.md','docs/quota-setup.md','docs/quota-setup.en.md')
    foreach ($file in $publicDocs + @($publicImages | Where-Object { $listed.Contains($_) })) {
        $target = Join-Path $publish $file
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $target
    }
    $zip = Join-Path $ready ($name + '.zip')
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $publish -Recurse -File) {
            $entry = $name + '/' + $file.FullName.Substring($publish.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $archive.Dispose() }

    if (-not (Invoke-ReleaseCheck @('-Path', $source, '-Zip', $zip))) { throw 'release check failed on the zip' }
    $lines = New-Object 'Collections.Generic.List[string]'
    $lines.Add(((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()) + '  ' + (Split-Path -Leaf $zip))
    foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File -Force | Sort-Object FullName) {
        $relative = $file.FullName.Substring($source.Length + 1).Replace('\', '/')
        $lines.Add(((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()) + '  source/' + $relative)
    }
    [IO.File]::WriteAllText((Join-Path $ready 'SHA256SUMS.txt'), (($lines -join [char]10) + [char]10), (New-Object Text.UTF8Encoding($false)))

    Assert-EmptyOutput
    if (Test-Path -LiteralPath $Output) { [IO.Directory]::Delete($Output) }
    try { [IO.Directory]::Move($ready, $Output) }
    catch { if (-not (Test-Path -LiteralPath $Output)) { New-Item -ItemType Directory -Path $Output | Out-Null }; throw }
    Write-Output "Exported to $Output"
} finally {
    $resolvedStage = Get-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue
    if ($resolvedStage -and $resolvedStage.FullName -eq $stage -and
        (Split-Path -Parent $resolvedStage.FullName) -eq $parent -and
        -not ($resolvedStage.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $resolvedStage.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
