[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string] $Tag,
    [Parameter(Mandatory)] [string] $FrameworkDependentPath,
    [Parameter(Mandatory)] [string] $SelfContainedPath,
    [Parameter(Mandatory)] [string] $OutputPath,
    [Parameter()] [string] $RepositoryRoot = (Get-Location).Path
)

$ErrorActionPreference = 'Stop'
$utf8WithoutBom = New-Object System.Text.UTF8Encoding($false)

function Get-NormalizedFullPath {
    param([Parameter(Mandatory = $true)] [string] $Path)
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Release paths must not be empty.' }
    if (-not [System.IO.Path]::IsPathRooted($Path)) { $Path = Join-Path (Get-Location).Path $Path }
    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $rootPath = [System.IO.Path]::GetPathRoot($fullPath)
    if ($fullPath.Equals($rootPath, [System.StringComparison]::OrdinalIgnoreCase)) { return $rootPath }
    return $fullPath.TrimEnd('\', '/')
}

function Test-PathAtOrBelow {
    param(
        [Parameter(Mandatory = $true)] [string] $Candidate,
        [Parameter(Mandatory = $true)] [string] $Parent
    )
    if ($Candidate.Equals($Parent, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
    $prefix = $Parent.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    return $Candidate.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
}

function Assert-Directory {
    param(
        [Parameter(Mandatory = $true)] [string] $Path,
        [Parameter(Mandatory = $true)] [string] $Description
    )
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "$Description directory is required: $Path" }
}

$repository = Get-NormalizedFullPath $RepositoryRoot
$frameworkDependent = Get-NormalizedFullPath $FrameworkDependentPath
$selfContained = Get-NormalizedFullPath $SelfContainedPath
$output = Get-NormalizedFullPath $OutputPath

Assert-Directory $repository 'Repository root'
Assert-Directory $frameworkDependent 'Framework-dependent publish input'
Assert-Directory $selfContained 'Self-contained publish input'

foreach ($requiredName in @('LICENSE', 'README.md', 'settings.example.json')) {
    $requiredPath = Join-Path $repository $requiredName
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) { throw "Required repository file is missing: $requiredName" }
}
foreach ($inputPath in @($frameworkDependent, $selfContained)) {
    if (-not (Test-Path -LiteralPath (Join-Path $inputPath 'FastXImageBridge.exe') -PathType Leaf)) {
        throw "Required publish file is missing: FastXImageBridge.exe in $inputPath"
    }
}

if ((Test-PathAtOrBelow $frameworkDependent $selfContained) -or (Test-PathAtOrBelow $selfContained $frameworkDependent)) {
    throw 'Framework-dependent and self-contained publish inputs must not overlap.'
}
foreach ($inputPath in @($frameworkDependent, $selfContained)) {
    if ((Test-PathAtOrBelow $output $inputPath) -or (Test-PathAtOrBelow $inputPath $output)) {
        throw 'Release output must not overlap either publish input.'
    }
}
if (Test-PathAtOrBelow $repository $output) { throw 'Release output must not contain or equal the repository root.' }

$version = $Tag.Substring(1)
$packages = @(
    [pscustomobject]@{
        Source = $frameworkDependent
        FileName = "fastx-image-bridge-$version-win-x64-framework-dependent.zip"
        StageName = 'framework-dependent'
    },
    [pscustomobject]@{
        Source = $selfContained
        FileName = "fastx-image-bridge-$version-win-x64-self-contained.zip"
        StageName = 'self-contained'
    }
)
$expectedOutputNames = @($packages | ForEach-Object { $_.FileName }) + @('SHA256SUMS.txt')
$outputRoot = [System.IO.Path]::GetPathRoot($output)
if ($output.Equals($outputRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Release output must not be a filesystem root.'
}

if (Test-Path -LiteralPath $output) {
    $outputItem = Get-Item -LiteralPath $output -Force
    if (-not $outputItem.PSIsContainer) { throw 'Release output must be a directory.' }
    if (($outputItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Release output must not be a reparse point.'
    }

    $existingItems = @(Get-ChildItem -LiteralPath $output -Force)
    $unexpectedItems = @($existingItems | Where-Object { $_.PSIsContainer -or $expectedOutputNames -notcontains $_.Name })
    if ($unexpectedItems.Count -gt 0) {
        throw 'Release output must be empty or contain only prior generated release files.'
    }
    foreach ($item in $existingItems) { Remove-Item -LiteralPath $item.FullName -Force }
}
else {
    New-Item -ItemType Directory -Path $output -Force | Out-Null
}
$stagingRoot = Join-Path $output ('.staging-' + [guid]::NewGuid().ToString('N'))

try {
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    foreach ($package in $packages) {
        $stage = Join-Path $stagingRoot $package.StageName
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        foreach ($item in @(Get-ChildItem -LiteralPath $package.Source -Force)) {
            Copy-Item -LiteralPath $item.FullName -Destination $stage -Recurse -Force
        }

        $logDirectories = @(Get-ChildItem -LiteralPath $stage -Recurse -Force -Directory | Where-Object { $_.Name -ieq 'logs' } | Sort-Object { $_.FullName.Length } -Descending)
        foreach ($directory in $logDirectories) { Remove-Item -LiteralPath $directory.FullName -Recurse -Force }

        $forbiddenFiles = @(Get-ChildItem -LiteralPath $stage -Recurse -Force -File | Where-Object {
            $_.Name -ieq 'settings.json' -or
            $_.Extension -ieq '.log' -or
            $_.Extension -ieq '.pdb' -or
            $_.Extension -ieq '.zip'
        })
        foreach ($file in $forbiddenFiles) { Remove-Item -LiteralPath $file.FullName -Force }

        foreach ($requiredName in @('LICENSE', 'README.md', 'settings.example.json')) {
            Copy-Item -LiteralPath (Join-Path $repository $requiredName) -Destination (Join-Path $stage $requiredName) -Force
        }

        $archivePath = Join-Path $output $package.FileName
        Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archivePath -CompressionLevel Optimal -Force
    }

    $checksumLines = @(
        foreach ($package in $packages) {
            $hash = (Get-FileHash -LiteralPath (Join-Path $output $package.FileName) -Algorithm SHA256).Hash.ToUpperInvariant()
            "$hash  $($package.FileName)"
        }
    )
    [System.IO.File]::WriteAllText((Join-Path $output 'SHA256SUMS.txt'), ($checksumLines -join "`n") + "`n", $utf8WithoutBom)
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Output "Created release packages for $Tag in $output"
