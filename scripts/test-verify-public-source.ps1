[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:VerifierPath = Join-Path $PSScriptRoot 'verify-public-source.ps1'
$script:PowerShellExecutable = (Get-Process -Id $PID).Path
$script:TemporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("FastXImageBridge-public-source-tests-{0}" -f [guid]::NewGuid().ToString('N'))
$script:Failures = New-Object 'System.Collections.Generic.List[string]'
$script:RepositoryNumber = 0
$script:Utf8WithoutBom = New-Object System.Text.UTF8Encoding($false)

function Invoke-Git {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Repository,
        [Parameter(Mandatory = $true)]
        [string[]] $Arguments
    )

    $output = @(& git -C $Repository @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed in '$Repository':`n$($output -join [Environment]::NewLine)"
    }

    return $output
}

function New-TestRepository {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name
    )

    $script:RepositoryNumber++
    $safeName = $Name -replace '[^A-Za-z0-9_.-]', '-'
    $repository = Join-Path $script:TemporaryRoot ("{0:D2}-{1}" -f $script:RepositoryNumber, $safeName)
    New-Item -ItemType Directory -Path $repository -Force | Out-Null
    Invoke-Git -Repository $repository -Arguments @('init', '-q') | Out-Null
    Invoke-Git -Repository $repository -Arguments @('config', 'user.name', 'Public Source Tests') | Out-Null
    Invoke-Git -Repository $repository -Arguments @('config', 'user.email', 'public-source-tests@example.invalid') | Out-Null
    return $repository
}

function Add-TrackedTextFile {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Repository,
        [Parameter(Mandatory = $true)]
        [string] $RelativePath,
        [Parameter(Mandatory = $true)]
        [string] $Content
    )

    $filePath = Join-Path $Repository ($RelativePath -replace '/', [System.IO.Path]::DirectorySeparatorChar)
    $parent = Split-Path -Parent $filePath
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    [System.IO.File]::WriteAllText($filePath, $Content, $script:Utf8WithoutBom)
    Invoke-Git -Repository $Repository -Arguments @('add', '--', $RelativePath) | Out-Null
}

function Invoke-PublicSourceVerifier {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Repository
    )

    $previousErrorActionPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = @(& $script:PowerShellExecutable -NoProfile -ExecutionPolicy Bypass -File $script:VerifierPath -RepositoryRoot $Repository 2>&1)
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }

    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = ($output -join [Environment]::NewLine)
    }
}

function Assert-PolicyOutcome {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,
        [Parameter(Mandatory = $true)]
        [string] $Repository,
        [Parameter(Mandatory = $true)]
        [bool] $ShouldPass
    )

    $result = Invoke-PublicSourceVerifier -Repository $Repository
    $didPass = $result.ExitCode -eq 0
    $hasSuccessMessage = $result.Output -match 'Public source verification passed\.'

    if ($didPass -ne $ShouldPass) {
        $expected = if ($ShouldPass) { 'pass' } else { 'fail' }
        $script:Failures.Add("$Name expected $expected but exited $($result.ExitCode). Output:`n$($result.Output)")
        Write-Host "FAIL: $Name"
        return
    }

    if ($ShouldPass -and -not $hasSuccessMessage) {
        $script:Failures.Add("$Name passed without the required success message. Output:`n$($result.Output)")
        Write-Host "FAIL: $Name"
        return
    }

    Write-Host "PASS: $Name"
}

try {
    New-Item -ItemType Directory -Path $script:TemporaryRoot -Force | Out-Null

    if (-not (Test-Path -LiteralPath $script:VerifierPath -PathType Leaf)) {
        throw "Verifier script is absent: $script:VerifierPath"
    }

    $repository = New-TestRepository -Name 'source-only'
    Add-TrackedTextFile -Repository $repository -RelativePath 'src/Program.cs' -Content 'internal static class Program { }'
    Assert-PolicyOutcome -Name 'small source-only repository passes' -Repository $repository -ShouldPass $true

    $repository = New-TestRepository -Name 'application-name'
    Add-TrackedTextFile -Repository $repository -RelativePath 'README.md' -Content 'FastXImageBridge moves clipboard images between trusted endpoints.'
    Assert-PolicyOutcome -Name 'normal application-name sentence passes' -Repository $repository -ShouldPass $true

    $forbiddenPaths = @(
        'settings.json',
        'diagnostics/session.log',
        'publish/FastXImageBridge.exe',
        'release/source.zip',
        'src/bin/output.txt',
        'src/obj/output.txt',
        'docs/superpowers/plan.md'
    )

    foreach ($relativePath in $forbiddenPaths) {
        $repository = New-TestRepository -Name ("forbidden-{0}" -f ($relativePath -replace '/', '-'))
        Add-TrackedTextFile -Repository $repository -RelativePath $relativePath -Content 'test content'
        Assert-PolicyOutcome -Name ("tracked path '$relativePath' fails") -Repository $repository -ShouldPass $false
    }

    $repository = New-TestRepository -Name 'oversized-file'
    $largeFilePath = Join-Path $repository 'large.dat'
    $largeFileStream = [System.IO.File]::OpenWrite($largeFilePath)
    try {
        $largeFileStream.SetLength(5MB + 1)
    }
    finally {
        $largeFileStream.Dispose()
    }
    Invoke-Git -Repository $repository -Arguments @('add', '--', 'large.dat') | Out-Null
    Assert-PolicyOutcome -Name 'tracked file larger than 5 MiB fails' -Repository $repository -ShouldPass $false

    $sensitiveContentCases = @(
        @{ Name = 'private-key marker'; Content = (('-----BEGIN {0} PRIVATE ' + 'KEY-----') -f 'OPENSSH') },
        @{ Name = 'GitHub classic token'; Content = (('g' + 'hp_') + '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ') },
        @{ Name = 'GitHub fine-grained token'; Content = ('github_' + 'pat_0123456789_ABCDEFGHIJKLMNOPQRSTUVWXYZ') },
        @{ Name = 'Windows user-profile path'; Content = ('C:' + '\Users\example-account\Documents\settings.txt') },
        @{ Name = 'Linux user-profile path'; Content = ('/' + 'home/example-account/project/settings.txt') },
        @{ Name = 'macOS user-profile path'; Content = ('/' + 'Users/example-account/project/settings.txt') }
    )

    foreach ($case in $sensitiveContentCases) {
        $repository = New-TestRepository -Name ("content-{0}" -f ($case.Name -replace ' ', '-'))
        Add-TrackedTextFile -Repository $repository -RelativePath 'notes.txt' -Content $case.Content
        Assert-PolicyOutcome -Name ("$($case.Name) fails") -Repository $repository -ShouldPass $false
    }

    $repository = New-TestRepository -Name 'commit-message'
    Add-TrackedTextFile -Repository $repository -RelativePath 'safe.txt' -Content 'safe tracked content'
    $sensitiveCommitMessage = 'Remove {0} before publication' -f (('g' + 'hp_') + '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ')
    Invoke-Git -Repository $repository -Arguments @('commit', '-q', '-m', $sensitiveCommitMessage) | Out-Null
    Assert-PolicyOutcome -Name 'reachable commit messages are scanned' -Repository $repository -ShouldPass $false
}
catch {
    $script:Failures.Add($_.Exception.Message)
}
finally {
    if (Test-Path -LiteralPath $script:TemporaryRoot) {
        Remove-Item -LiteralPath $script:TemporaryRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($script:Failures.Count -gt 0) {
    foreach ($failure in $script:Failures) {
        Write-Error $failure
    }
    Write-Host "$($script:Failures.Count) public source policy test(s) failed."
    exit 1
}

Write-Host 'All public source policy tests passed.'
exit 0
