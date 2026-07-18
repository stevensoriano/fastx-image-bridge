[CmdletBinding()]
param(
    [Parameter()]
    [string] $RepositoryRoot = (Get-Location).Path,
    [Parameter()]
    [int64] $MaximumTrackedBytes = 5MB
)

$ErrorActionPreference = 'Stop'
$findings = New-Object 'System.Collections.Generic.List[string]'

function Add-Finding {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Message
    )

    $findings.Add($Message)
}

function Test-SensitiveText {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Text,
        [Parameter(Mandatory = $true)]
        [string] $Location
    )

    $checks = @(
        @{
            Pattern = '-----BEGIN[ \t]+(?:[A-Z0-9]+[ \t]+)*PRIVATE[ \t]+KEY-----'
            Description = 'private-key marker'
        },
        @{
            Pattern = '(?<![A-Z0-9_])(?:GHP|GHO|GHU|GHS|GHR)_[A-Z0-9]{20,}'
            Description = 'GitHub token form'
        },
        @{
            Pattern = '(?<![A-Z0-9_])GITHUB' + '_PAT_[A-Z0-9_]{20,}'
            Description = 'GitHub token form'
        },
        @{
            Pattern = '(?<![A-Z0-9_])C:\\USERS\\[^\\\r\n]+\\'
            Description = 'Windows user-profile absolute path'
        },
        @{
            Pattern = '(?<![A-Z0-9_])/' + 'HOME/[^/\s]+/'
            Description = 'Linux user-profile absolute path'
        },
        @{
            Pattern = '(?<![A-Z0-9_])/' + 'USERS/[^/\s]+/'
            Description = 'macOS user-profile absolute path'
        }
    )

    foreach ($check in $checks) {
        if ([regex]::IsMatch($Text, $check.Pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
            Add-Finding "$Location contains a $($check.Description)."
        }
    }
}

try {
    $RepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)
    if (-not (Test-Path -LiteralPath $RepositoryRoot -PathType Container)) {
        throw "Repository root does not exist: $RepositoryRoot"
    }

    $trackedOutput = & git -C $RepositoryRoot ls-files -z
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to list tracked files in '$RepositoryRoot'."
    }

    $trackedFiles = @()
    if ($null -ne $trackedOutput) {
        $trackedFiles = @(([string] $trackedOutput) -split "`0" | Where-Object { $_.Length -gt 0 })
    }

    $pathChecks = @(
        @{
            Pattern = '(^|/)(?:\.superpowers|docs/superpowers)(?:/|$)'
            Description = 'private planning directory'
        },
        @{
            Pattern = '(^|/)(?:bin|obj|artifacts)(?:/|$)'
            Description = 'build-output directory'
        },
        @{
            Pattern = '(^|/)(?:settings\.json|[^/]+\.settings\.json|[^/]+\.user\.json)$'
            Description = 'settings file'
        },
        @{
            Pattern = '\.log$'
            Description = 'log file'
        },
        @{
            Pattern = '\.exe$'
            Description = 'executable'
        },
        @{
            Pattern = '\.dll$'
            Description = 'library'
        },
        @{
            Pattern = '\.pdb$'
            Description = 'symbol file'
        },
        @{
            Pattern = '\.(?:zip|nupkg)$'
            Description = 'archive'
        }
    )

    foreach ($trackedFile in $trackedFiles) {
        $normalizedPath = $trackedFile -replace '\\', '/'

        foreach ($check in $pathChecks) {
            if ($normalizedPath -match $check.Pattern) {
                Add-Finding "Tracked path '$normalizedPath' is a forbidden $($check.Description)."
            }
        }

        $fullPath = Join-Path $RepositoryRoot ($trackedFile -replace '/', [System.IO.Path]::DirectorySeparatorChar)
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            Add-Finding "Tracked path '$normalizedPath' is unavailable for inspection."
            continue
        }

        $fileInfo = Get-Item -LiteralPath $fullPath
        if ($fileInfo.Length -gt $MaximumTrackedBytes) {
            Add-Finding "Tracked path '$normalizedPath' is $($fileInfo.Length) bytes, exceeding the $MaximumTrackedBytes-byte limit."
            continue
        }

        try {
            $text = [System.IO.File]::ReadAllText($fullPath)
            Test-SensitiveText -Text $text -Location "Tracked path '$normalizedPath'"
        }
        catch {
            Add-Finding "Tracked path '$normalizedPath' could not be read for content inspection."
        }
    }

    & git -C $RepositoryRoot rev-parse --verify --quiet HEAD *> $null
    $hasHead = $LASTEXITCODE -eq 0
    if ($hasHead) {
        $commitMessageOutput = @(& git -C $RepositoryRoot log '--format=%B' 2>&1)
        if ($LASTEXITCODE -ne 0) {
            throw "Unable to inspect reachable commit messages in '$RepositoryRoot'."
        }

        Test-SensitiveText -Text ($commitMessageOutput -join [Environment]::NewLine) -Location 'Reachable commit messages'
    }
}
catch {
    Add-Finding $_.Exception.Message
}

if ($findings.Count -gt 0) {
    foreach ($finding in $findings) {
        Write-Error -Message $finding -ErrorAction Continue
    }
    exit 1
}

Write-Output 'Public source verification passed.'
exit 0
