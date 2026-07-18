[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$script:Failures = New-Object 'System.Collections.Generic.List[string]'
$script:PowerShell = (Get-Process -Id $PID).Path
$script:Packager = Join-Path $PSScriptRoot 'package-release.ps1'
$script:TestRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("release-package-tests-{0}" -f [guid]::NewGuid().ToString('N'))
$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Add-Failure {
    param([Parameter(Mandatory = $true)] [string] $Message)
    $script:Failures.Add($Message)
}

function Write-TestFile {
    param(
        [Parameter(Mandatory = $true)] [string] $Path,
        [Parameter(Mandatory = $true)] [string] $Content
    )
    $parent = Split-Path -Parent $Path
    if ($parent) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    [System.IO.File]::WriteAllText($Path, $Content, $script:Utf8NoBom)
}

function Get-TreeSnapshot {
    param([Parameter(Mandatory = $true)] [string] $Root)
    $prefix = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    return @(
        Get-ChildItem -LiteralPath $Root -Recurse -Force -File | Sort-Object FullName | ForEach-Object {
            $relative = $_.FullName.Substring($prefix.Length).Replace('\', '/')
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            '{0}|{1}|{2}' -f $relative, $_.Length, $hash
        }
    )
}

function Invoke-PackagerChild {
    param([Parameter(Mandatory = $true)] [string[]] $Arguments)
    $oldPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = @(& $script:PowerShell -NoProfile -ExecutionPolicy Bypass -File $script:Packager @Arguments 2>&1)
        $exitCode = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $oldPreference }
    return [pscustomobject]@{ ExitCode = $exitCode; Text = ($output -join [Environment]::NewLine) }
}

function Assert-ExpectedFailure {
    param(
        [Parameter(Mandatory = $true)] [string] $Name,
        [Parameter(Mandatory = $true)] [string[]] $Arguments,
        [Parameter(Mandatory = $true)] [string] $Pattern
    )
    $result = Invoke-PackagerChild -Arguments $Arguments
    if ($result.ExitCode -eq 0) { Add-Failure "$Name unexpectedly passed."; return }
    if ($result.Text -notmatch $Pattern) { Add-Failure "$Name did not report '$Pattern'. Output: $($result.Text)" }
}

function Get-ZipEntries {
    param([Parameter(Mandatory = $true)] [string] $Path)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try { return @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') }) }
    finally { $archive.Dispose() }
}

try {
    if (-not (Test-Path -LiteralPath $script:Packager -PathType Leaf)) {
        throw "Release packager is absent: $script:Packager"
    }

    $repo = Join-Path $script:TestRoot 'repository'
    $fd = Join-Path $script:TestRoot 'framework-dependent'
    $sc = Join-Path $script:TestRoot 'self-contained'
    $output = Join-Path $script:TestRoot 'release'
    foreach ($directory in @($repo, $fd, $sc)) { New-Item -ItemType Directory -Path $directory -Force | Out-Null }

    Write-TestFile (Join-Path $repo 'LICENSE') 'license fixture'
    Write-TestFile (Join-Path $repo 'README.md') 'readme fixture'
    Write-TestFile (Join-Path $repo 'settings.example.json') '{"Configured":false}'
    foreach ($inputPath in @($fd, $sc)) {
        Write-TestFile (Join-Path $inputPath 'FastXImageBridge.exe') 'application'
        Write-TestFile (Join-Path $inputPath 'FastXImageBridge.dll') 'library'
        Write-TestFile (Join-Path $inputPath 'settings.json') 'private settings'
        Write-TestFile (Join-Path $inputPath 'bridge.log') 'private log'
        Write-TestFile (Join-Path $inputPath 'symbols.pdb') 'symbols'
        Write-TestFile (Join-Path $inputPath 'nested\input.zip') 'nested zip'
        Write-TestFile (Join-Path $inputPath 'logs\session.log') 'nested log'
    }

    $fdBefore = @(Get-TreeSnapshot $fd)
    $scBefore = @(Get-TreeSnapshot $sc)
    $validArguments = @('-Tag', 'v1.2.3', '-FrameworkDependentPath', $fd, '-SelfContainedPath', $sc, '-OutputPath', $output, '-RepositoryRoot', $repo)
    $valid = Invoke-PackagerChild -Arguments $validArguments
    if ($valid.ExitCode -ne 0) { throw "Valid packaging failed: $($valid.Text)" }

    $fdName = 'fastx-image-bridge-1.2.3-win-x64-framework-dependent.zip'
    $scName = 'fastx-image-bridge-1.2.3-win-x64-self-contained.zip'
    $expectedFiles = @($fdName, 'SHA256SUMS.txt', $scName) | Sort-Object
    $actualFiles = @(Get-ChildItem -LiteralPath $output -Force | ForEach-Object Name | Sort-Object)
    if ([string]::Join('|', $actualFiles) -ne [string]::Join('|', $expectedFiles)) {
        Add-Failure "Output files differ. Actual: $([string]::Join(', ', $actualFiles))"
    }

    foreach ($zipName in @($fdName, $scName)) {
        $entries = @(Get-ZipEntries (Join-Path $output $zipName))
        foreach ($required in @('LICENSE', 'README.md', 'settings.example.json')) {
            if ($entries -notcontains $required) { Add-Failure "$zipName is missing $required." }
        }
        $forbidden = @($entries | Where-Object { $_ -match '(?i)(^|/)(settings\.json|[^/]+\.log|[^/]+\.pdb|[^/]+\.zip)$' -or $_ -match '(?i)(^|/)logs(/|$)' })
        if ($forbidden.Count -gt 0) { Add-Failure "$zipName contains forbidden entries: $([string]::Join(', ', $forbidden))" }
    }

    $checksumPath = Join-Path $output 'SHA256SUMS.txt'
    $expectedChecksumLines = @(
        foreach ($zipName in @($fdName, $scName)) {
            $hash = (Get-FileHash -LiteralPath (Join-Path $output $zipName) -Algorithm SHA256).Hash.ToUpperInvariant()
            "$hash  $zipName"
        }
    )
    $expectedChecksumText = ($expectedChecksumLines -join "`n") + "`n"
    $actualChecksumText = [System.IO.File]::ReadAllText($checksumPath)
    if ($actualChecksumText -cne $expectedChecksumText) {
        Add-Failure 'SHA256SUMS.txt must contain exact uppercase hashes, two spaces, and one terminal LF.'
    }

    if ([string]::Join('|', @(Get-TreeSnapshot $fd)) -ne [string]::Join('|', $fdBefore)) { Add-Failure 'Framework-dependent input was mutated.' }
    if ([string]::Join('|', @(Get-TreeSnapshot $sc)) -ne [string]::Join('|', $scBefore)) { Add-Failure 'Self-contained input was mutated.' }

    Assert-ExpectedFailure 'invalid tag' (@('-Tag', '1.2.3', '-FrameworkDependentPath', $fd, '-SelfContainedPath', $sc, '-OutputPath', (Join-Path $script:TestRoot 'bad-tag'), '-RepositoryRoot', $repo)) 'Tag|pattern|ValidatePattern'

    $protectedOutput = Join-Path $repo 'docs'
    New-Item -ItemType Directory -Path $protectedOutput -Force | Out-Null
    $sentinelPath = Join-Path $protectedOutput 'sentinel.txt'
    Write-TestFile $sentinelPath 'must survive'
    Assert-ExpectedFailure 'nonempty existing output is protected' (@('-Tag', 'v1.2.3', '-FrameworkDependentPath', $fd, '-SelfContainedPath', $sc, '-OutputPath', $protectedOutput, '-RepositoryRoot', $repo)) 'output|empty|unrelated|existing'
    if (-not (Test-Path -LiteralPath $sentinelPath -PathType Leaf) -or [System.IO.File]::ReadAllText($sentinelPath) -ne 'must survive') {
        Add-Failure 'Packager removed or changed unrelated output content.'
    }

    $missingRepo = Join-Path $script:TestRoot 'missing-repository-file'
    New-Item -ItemType Directory -Path $missingRepo -Force | Out-Null
    Write-TestFile (Join-Path $missingRepo 'LICENSE') 'license fixture'
    Write-TestFile (Join-Path $missingRepo 'settings.example.json') '{}'
    Assert-ExpectedFailure 'missing repository file' (@('-Tag', 'v1.2.3', '-FrameworkDependentPath', $fd, '-SelfContainedPath', $sc, '-OutputPath', (Join-Path $script:TestRoot 'missing-repo-output'), '-RepositoryRoot', $missingRepo)) 'README\.md|required'

    $missingExe = Join-Path $script:TestRoot 'missing-executable'
    New-Item -ItemType Directory -Path $missingExe -Force | Out-Null
    Write-TestFile (Join-Path $missingExe 'FastXImageBridge.dll') 'library only'
    Assert-ExpectedFailure 'missing application executable' (@('-Tag', 'v1.2.3', '-FrameworkDependentPath', $missingExe, '-SelfContainedPath', $sc, '-OutputPath', (Join-Path $script:TestRoot 'missing-exe-output'), '-RepositoryRoot', $repo)) 'FastXImageBridge\.exe|required'
}
catch { Add-Failure $_.Exception.Message }
finally {
    if (Test-Path -LiteralPath $script:TestRoot) { Remove-Item -LiteralPath $script:TestRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

if ($script:Failures.Count -gt 0) {
    foreach ($failure in $script:Failures) { Write-Error $failure }
    Write-Host "$($script:Failures.Count) release packaging test(s) failed."
    exit 1
}

Write-Host 'All release packaging tests passed.'
exit 0
