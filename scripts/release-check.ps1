param(
    [Parameter(Mandatory = $true)][string] $Path,
    [string] $Zip = '',
    # A local, never exported JSON file {"internalDocumentNames": [regex, ...]}; by default scripts/release-check.local.json.
    [string] $WordList = '',
    # Turns a missing word list from a visible skip into a failure.
    [switch] $RequireWordList
)
# Fails hard (exit 1) when an exported tree, or the files inside a release zip, carry machine or private content:
# drive-letter paths, the current user name, e-mail addresses, personal-name placeholders, secret-looking strings,
# names of internal documents (from the local word list), or a GitHub account other than the two the project credits.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$textExtensions = '.cs', '.csproj', '.xaml', '.ps1', '.psd1', '.cmd', '.bat', '.json', '.jsonl', '.xml', '.config', '.ini', '.toml', '.md', '.txt', '.props', '.targets', '.editorconfig', '.manifest', '.cjs', '.yml', '.yaml', '.gitignore', '.gitattributes', '.resx'
$ownBinaries = 'AiKeypad.dll', 'AiKeypad.exe'
$allowedAccounts = 'rxxldq', 'gantrol'
$bundlePath = 'skills/manager-worker-policy(?:-nimbalyst)?/'
$publicSkillTerms = ('task' + '-card'), ('hand' + 'off')

$rules = @(
    @{ Name = 'drive-letter path'; Pattern = '(?<![\w])[A-Za-z]:[\\/]' },
    @{ Name = 'e-mail address'; Pattern = '[\w.+-]+@[\w-]+\.[\w.-]+' },
    @{ Name = 'personal-name placeholder'; Pattern = '(?i)\byour[ _-]?name\b|(?<!\?)<(real[ _-]?)?name>|\breal[ _-]name\b' },
    @{ Name = 'secret-looking string'; Pattern = '(?i)\bsk-[A-Za-z0-9_-]{20,}|\bghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|\bAKIA[0-9A-Z]{16}\b|-----BEGIN [A-Z ]*PRIVATE KEY|(api[_-]?key|secret|token|password)\s*[:=]\s*["''][^"'']{8,}["'']|\bBearer\s+[A-Za-z0-9._-]{20,}' }
)
# Names that belong to this machine: the Windows user, the user-profile folder and the git user name. A name shorter than
# three characters would match ordinary words, so it is not used. The two accounts the project credits are public by design.
$machineNames = New-Object System.Collections.Generic.List[string]
$profileFolder = [Environment]::GetFolderPath('UserProfile')
if ([Environment]::UserName) { $machineNames.Add([Environment]::UserName) }
if ($profileFolder) { $machineNames.Add((Split-Path -Leaf $profileFolder)) }
try { $gitName = (& git config --get user.name 2>$null); if ($gitName) { $machineNames.Add(([string]$gitName).Trim()) } } catch { }
foreach ($name in ($machineNames | Where-Object { $_.Length -ge 3 -and $allowedAccounts -notcontains $_.ToLowerInvariant() } | Sort-Object -Unique)) {
    $rules += @{ Name = 'current user name'; Pattern = '(?i)(?<![\w])' + [regex]::Escape($name) + '(?![\w])' }
}

# The names of internal documents are themselves private, so they are not written here. They are read from a local file that is not exported.
if (-not $WordList) { $WordList = Join-Path $PSScriptRoot 'release-check.local.json' }
if (Test-Path -LiteralPath $WordList -PathType Leaf) {
    $internal = @((Get-Content -LiteralPath $WordList -Raw -Encoding UTF8 | ConvertFrom-Json).internalDocumentNames | Where-Object { $_ })
    if ($internal.Count -eq 0) { Write-Output 'internal-name list: empty'; exit 1 }
    foreach ($word in $internal) { try { [void][regex]::new($word) } catch { Write-Output 'internal-name list: an entry is not a valid pattern'; exit 1 } }
    $rules += @{ Name = 'internal document name'; Pattern = '(?i)' + (($internal | ForEach-Object { '(?:' + $_ + ')' }) -join '|') }
    Write-Output "internal-name list: used ($($internal.Count) entries)"
} elseif ($RequireWordList) {
    Write-Output 'internal-name list: required but missing'; exit 1
} else {
    Write-Output 'internal-name list: skipped (no local list on this machine, so internal document names were not checked)'
}

$violations = New-Object System.Collections.Generic.List[string]

function Test-Rule([string] $text, $rule, [bool] $bundled = $false) {
    # These exact generic terms occur in the upstream public skill documentation and examples.
    if ($bundled -and $rule.Name -eq 'internal document name') {
        foreach ($match in [regex]::Matches($text, $rule.Pattern)) {
            if ($match.Value -cnotin $publicSkillTerms) { return $true }
        }
        return $false
    }
    if ($rule.Name -ne 'e-mail address') { return $text -match $rule.Pattern }
    foreach ($address in [regex]::Matches($text, $rule.Pattern)) {
        if ($address.Value -cne 'rxxldq@gmail.com') { return $true }
    }
    return $false
}

function Test-Text([string] $label, [string] $text, [bool] $isTest) {
    $bundled = $label -match ('^(?:zip:[^/]+/)?' + $bundlePath)
    $number = 0
    foreach ($line in ($text -split "`r?`n")) {
        $number++
        $checked = $line
        # The tests use an intentionally fictitious Example tree to exercise Windows path parsing.
        if ($isTest) { $checked = [regex]::Replace($checked, '(?i)\bC:[\\/]+Example(?=[\\/]|[^\w]|$)', 'EXAMPLE') }
        $bundleEntry = $label -ceq 'scripts/public-files.txt' -and $checked -cmatch ('^' + $bundlePath + '[a-zA-Z0-9._/-]+$')
        foreach ($rule in $rules) {
            if (Test-Rule $checked $rule ($bundled -or $bundleEntry)) { $violations.Add("${label}:${number}: $($rule.Name)") }
        }
        foreach ($m in [regex]::Matches($checked, '(?i)github\.com[/:](?:repos/)?([\w.-]+)')) {
            $bundledReference = $bundled -and
                $checked.Substring($m.Index) -match '^github\.com/(?:cursor/plugins|nimbalyst/nimbalyst|KKKKhazix/khazix-skills)(?![\w.-])'
            if (-not $bundledReference -and $allowedAccounts -notcontains $m.Groups[1].Value.ToLowerInvariant()) { $violations.Add("${label}:${number}: GitHub account $($m.Groups[1].Value)") }
        }
        if ($checked -match '(?i)[\w-]+\.github\.io') { $violations.Add("${label}:${number}: GitHub Pages address") }
    }
}
function Test-Bytes([string] $label, [byte[]] $bytes) {
    $binaryRules = $rules | Where-Object { $_.Name -in 'current user name','e-mail address','internal document name','secret-looking string' }
    $encodings = @([Text.Encoding]::UTF8.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes))
    if ($bytes.Length -gt 1) { $encodings += [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) }
    $findings = New-Object 'Collections.Generic.HashSet[string]'
    foreach ($text in $encodings) {
        # The .NET application host stub carries the build path of Microsoft's own runtime build agent; it is not from this machine.
        $text = [regex]::Replace($text, '(?<![\w])[A-Za-z]:\\a\\_work\\[^\x00]*', '')
        if ($text -match '(?<![\w])[A-Za-z]:\\[\w .-]+\\') { [void]$findings.Add('drive-letter path') }
        foreach ($rule in $binaryRules) {
            if (Test-Rule $text $rule) { [void]$findings.Add($rule.Name) }
        }
    }
    foreach ($finding in $findings) { $violations.Add("${label}: $finding inside binary") }
}

function Test-EntryName([string] $label, [string] $name) {
    if ($name -match '(^/|:|\\|(^|/)\.\.?(/|$)|[\x00-\x1f])') { $violations.Add("${label}: invalid relative path") }
    Test-Text $label $name $false
}

function Test-Resources([IO.FileInfo] $project, [string] $relative) {
    $xml = [xml][IO.File]::ReadAllText($project.FullName)
    foreach ($resource in $xml.SelectNodes("//*[local-name()='EmbeddedResource' and @Include]")) {
        foreach ($item in $resource.Include -split ';') {
            $name = $item.Trim()
            Test-EntryName "$relative resource $name" ($name.Replace('\', '/'))
            if ($name -match '[*?$(%:]' -or [IO.Path]::IsPathRooted($name)) {
                $violations.Add("${relative}: embedded resource must name a local file: $name")
                continue
            }
            $resourcePath = [IO.Path]::GetFullPath((Join-Path $project.DirectoryName $name))
            if (-not $resourcePath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
                -not (Test-Path -LiteralPath $resourcePath -PathType Leaf)) {
                $violations.Add("${relative}: embedded resource is missing or outside the source export: $name")
                continue
            }
            $label = $resourcePath.Substring($rootPrefix.Length).Replace('\', '/')
            if ($textExtensions -notcontains ([IO.Path]::GetExtension($label).ToLowerInvariant())) {
                Test-Bytes $label ([IO.File]::ReadAllBytes($resourcePath))
            }
        }
    }
}

$root = (Resolve-Path -LiteralPath $Path).Path
$rootPrefix = $root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$count = 0
foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -Force) {
    $relative = $file.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
    Test-EntryName $relative $relative
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { $violations.Add("${relative}: redirected path"); continue }
    if ($file.PSIsContainer) { continue }
    if ($textExtensions -contains $file.Extension.ToLowerInvariant() -or $file.Name -eq '.gitignore' -or $file.Name -eq '.gitattributes' -or $file.Name -in 'LICENSE','NOTICE') {
        $count++
        Test-Text $relative ([IO.File]::ReadAllText($file.FullName)) ($relative -like 'tests/*')
        if ($file.Extension -eq '.csproj') { Test-Resources $file $relative }
    } elseif ($ownBinaries -contains $file.Name) { $count++; Test-Bytes $relative ([IO.File]::ReadAllBytes($file.FullName)) }
}
if ($Zip) {
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Zip).Path)
    try {
        $entries = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            Test-EntryName ('zip:' + $entry.FullName) $entry.FullName
            if (-not $entries.Add($entry.FullName.TrimEnd('/'))) { $violations.Add("zip entry name $($entry.FullName): duplicate") }
            if ($entry.FullName.EndsWith('/')) { continue }
            $extension = [IO.Path]::GetExtension($entry.Name).ToLowerInvariant()
            $isText = $textExtensions -contains $extension -or $entry.Name -in 'LICENSE','NOTICE'
            if (-not ($isText -or $ownBinaries -contains $entry.Name)) { continue }
            $count++
            $stream = $entry.Open(); $memory = New-Object IO.MemoryStream
            try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
            if ($isText) { Test-Text ('zip:' + $entry.FullName) ([Text.Encoding]::UTF8.GetString($memory.ToArray())) $false }
            else { Test-Bytes ('zip:' + $entry.FullName) $memory.ToArray() }
        }
    } finally { $archive.Dispose() }
}
if ($violations.Count -gt 0) {
    $violations | Select-Object -First 80 | ForEach-Object { Write-Output $_ }
    Write-Output "release check FAILED: $($violations.Count) finding(s) in $count scanned file(s)."
    exit 1
}
Write-Output "release check passed: $count file(s) scanned, no machine or private content found."
exit 0
