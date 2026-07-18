[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:WrapperPath = Join-Path $PSScriptRoot 'audit-vulnerable-packages.ps1'
$script:PowerShellExecutable = (Get-Process -Id $PID).Path
$script:TemporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("nuget-audit-tests-{0}" -f [guid]::NewGuid().ToString('N'))
$script:Failures = New-Object 'System.Collections.Generic.List[string]'
$script:Utf8WithoutBom = New-Object System.Text.UTF8Encoding($false)

function Write-Fixture {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path,
        [Parameter(Mandatory = $true)]
        [string] $Content
    )

    [System.IO.File]::WriteAllText($Path, $Content, $script:Utf8WithoutBom)
}

function Invoke-AuditCase {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,
        [Parameter(Mandatory = $true)]
        [string] $Json,
        [Parameter(Mandatory = $true)]
        [int] $CliExitCode,
        [Parameter(Mandatory = $true)]
        [bool] $ShouldPass,
        [Parameter()]
        [string] $ExpectedOutputPattern
    )

    $fixturePath = Join-Path $script:TemporaryRoot 'audit-result.json'
    $argumentsPath = Join-Path $script:TemporaryRoot 'audit-arguments.txt'
    Write-Fixture -Path $fixturePath -Content $Json
    if (Test-Path -LiteralPath $argumentsPath) {
        Remove-Item -LiteralPath $argumentsPath -Force
    }

    $previousFixture = $env:NUGET_AUDIT_FIXTURE
    $previousExitCode = $env:NUGET_AUDIT_EXIT_CODE
    $previousArguments = $env:NUGET_AUDIT_ARGUMENTS
    try {
        $env:NUGET_AUDIT_FIXTURE = $fixturePath
        $env:NUGET_AUDIT_EXIT_CODE = [string] $CliExitCode
        $env:NUGET_AUDIT_ARGUMENTS = $argumentsPath
        $previousErrorActionPreference = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            $output = @(
                & $script:PowerShellExecutable -NoProfile -ExecutionPolicy Bypass -File $script:WrapperPath `
                    -Solution 'Fixture.sln' -DotNetExecutable $script:FakeDotNet 2>&1
            )
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousErrorActionPreference
        }
    }
    finally {
        $env:NUGET_AUDIT_FIXTURE = $previousFixture
        $env:NUGET_AUDIT_EXIT_CODE = $previousExitCode
        $env:NUGET_AUDIT_ARGUMENTS = $previousArguments
    }

    $text = $output -join [Environment]::NewLine
    $didPass = $exitCode -eq 0
    if ($didPass -ne $ShouldPass) {
        $expected = if ($ShouldPass) { 'pass' } else { 'fail' }
        $script:Failures.Add("$Name expected $expected but exited $exitCode. Output:`n$text")
        Write-Host "FAIL: $Name"
        return
    }
    if ($ExpectedOutputPattern -and $text -notmatch $ExpectedOutputPattern) {
        $script:Failures.Add("$Name output did not match '$ExpectedOutputPattern'. Output:`n$text")
        Write-Host "FAIL: $Name"
        return
    }

    if ($ShouldPass) {
        $actualArguments = [System.IO.File]::ReadAllText($argumentsPath).Trim()
        $expectedArguments = 'list Fixture.sln package --vulnerable --include-transitive --format json --output-version 1'
        if ($actualArguments -ne $expectedArguments) {
            $script:Failures.Add("$Name invoked unexpected arguments: '$actualArguments'")
            Write-Host "FAIL: $Name"
            return
        }
    }

    Write-Host "PASS: $Name"
}

$cleanReport = @'
{
  "version": 1,
  "projects": [
    {
      "path": "Fixture.csproj",
      "frameworks": [
        {
          "framework": "net8.0",
          "topLevelPackages": [],
          "transitivePackages": []
        }
      ]
    }
  ]
}
'@

try {
    New-Item -ItemType Directory -Path $script:TemporaryRoot -Force | Out-Null
    if (-not (Test-Path -LiteralPath $script:WrapperPath -PathType Leaf)) {
        throw "Audit wrapper is absent: $script:WrapperPath"
    }

    $script:FakeDotNet = Join-Path $script:TemporaryRoot 'dotnet.cmd'
    Write-Fixture -Path $script:FakeDotNet -Content @'
@echo off
echo %* >"%NUGET_AUDIT_ARGUMENTS%"
type "%NUGET_AUDIT_FIXTURE%"
exit /b %NUGET_AUDIT_EXIT_CODE%
'@

    Invoke-AuditCase -Name 'clean report passes with the required CLI arguments' `
        -Json $cleanReport -CliExitCode 0 -ShouldPass $true `
        -ExpectedOutputPattern 'NuGet vulnerability audit passed\.'

    Invoke-AuditCase -Name 'path-only project passes when no vulnerable packages are reported' `
        -Json '{"version":1,"projects":[{"path":"Fixture.csproj"}]}' `
        -CliExitCode 0 -ShouldPass $true `
        -ExpectedOutputPattern 'NuGet vulnerability audit passed\.'

    Invoke-AuditCase -Name 'top-level vulnerability fails despite zero CLI exit' `
        -Json @'
{"version":1,"projects":[{"path":"Fixture.csproj","frameworks":[{"framework":"net8.0","topLevelPackages":[{"id":"Example.Top","resolvedVersion":"1.2.3","vulnerabilities":[{"severity":"High","advisoryUrl":"https://example.invalid/advisory"}]}],"transitivePackages":[]}]}]}
'@ -CliExitCode 0 -ShouldPass $false -ExpectedOutputPattern 'vulnerable\s+package'

    Invoke-AuditCase -Name 'transitive vulnerability fails despite zero CLI exit' `
        -Json @'
{"version":1,"projects":[{"path":"Fixture.csproj","frameworks":[{"framework":"net8.0","topLevelPackages":[],"transitivePackages":[{"id":"Example.Transitive","resolvedVersion":"4.5.6","vulnerabilities":[{"severity":"Moderate","advisoryUrl":"https://example.invalid/advisory"}]}]}]}]}
'@ -CliExitCode 0 -ShouldPass $false -ExpectedOutputPattern 'vulnerable\s+package'

    Invoke-AuditCase -Name 'failed CLI invocation fails closed' `
        -Json $cleanReport -CliExitCode 17 -ShouldPass $false `
        -ExpectedOutputPattern 'exit code 17'

    Invoke-AuditCase -Name 'malformed JSON fails closed' `
        -Json '{"version":1,' -CliExitCode 0 -ShouldPass $false `
        -ExpectedOutputPattern 'valid JSON'

    Invoke-AuditCase -Name 'missing projects array fails closed' `
        -Json '{"version":1}' -CliExitCode 0 -ShouldPass $false `
        -ExpectedOutputPattern 'projects array'

    Invoke-AuditCase -Name 'project without a path or frameworks fails closed' `
        -Json '{"version":1,"projects":[{}]}' -CliExitCode 0 -ShouldPass $false `
        -ExpectedOutputPattern 'project path'

    Invoke-AuditCase -Name 'top-level package missing vulnerabilities fails closed' `
        -Json @'
{"version":1,"projects":[{"path":"Fixture.csproj","frameworks":[{"framework":"net8.0","topLevelPackages":[{"id":"Example.Missing"}],"transitivePackages":[]}]}]}
'@ -CliExitCode 0 -ShouldPass $false -ExpectedOutputPattern 'vulnerabilities array'

    Invoke-AuditCase -Name 'transitive package with empty vulnerabilities fails closed' `
        -Json @'
{"version":1,"projects":[{"path":"Fixture.csproj","frameworks":[{"framework":"net8.0","topLevelPackages":[],"transitivePackages":[{"id":"Example.Empty","vulnerabilities":[]}]}]}]}
'@ -CliExitCode 0 -ShouldPass $false -ExpectedOutputPattern 'empty\s+vulnerabilities\s+array'

    Invoke-AuditCase -Name 'malformed vulnerabilities value fails closed' `
        -Json @'
{"version":1,"projects":[{"path":"Fixture.csproj","frameworks":[{"framework":"net8.0","topLevelPackages":[{"id":"Example.Bad","vulnerabilities":{"severity":"High"}}]}]}]}
'@ -CliExitCode 0 -ShouldPass $false -ExpectedOutputPattern 'vulnerabilities array'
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
    Write-Host "$($script:Failures.Count) NuGet vulnerability audit test(s) failed."
    exit 1
}

Write-Host 'All NuGet vulnerability audit tests passed.'
exit 0
