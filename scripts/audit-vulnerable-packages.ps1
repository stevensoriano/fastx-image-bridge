[CmdletBinding()]
param(
    [Parameter()]
    [string] $Solution = 'FastXImageBridge.sln',
    [Parameter()]
    [string] $DotNetExecutable = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$findings = New-Object 'System.Collections.Generic.List[string]'

function Get-RequiredArray {
    param(
        [Parameter(Mandatory = $true)]
        [object] $InputObject,
        [Parameter(Mandatory = $true)]
        [string] $PropertyName,
        [Parameter(Mandatory = $true)]
        [string] $Location
    )

    $property = $InputObject.PSObject.Properties[$PropertyName]
    if ($null -eq $property -or -not ($property.Value -is [System.Array])) {
        throw "NuGet audit JSON does not contain a valid $PropertyName array at $Location."
    }
    return $property.Value
}

try {
    $arguments = @(
        'list',
        $Solution,
        'package',
        '--vulnerable',
        '--include-transitive',
        '--format',
        'json',
        '--output-version',
        '1'
    )

    try {
        $output = @(& $DotNetExecutable @arguments 2>&1)
        $exitCode = $LASTEXITCODE
    }
    catch {
        throw 'NuGet vulnerability audit command could not be started.'
    }

    if ($exitCode -ne 0) {
        throw "NuGet vulnerability audit command failed with exit code $exitCode."
    }

    $json = $output -join [Environment]::NewLine
    if ([string]::IsNullOrWhiteSpace($json)) {
        throw 'NuGet vulnerability audit command returned no JSON.'
    }
    try {
        $report = $json | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw 'NuGet vulnerability audit command did not return valid JSON.'
    }

    $versionProperty = $report.PSObject.Properties['version']
    if ($null -eq $versionProperty -or $versionProperty.Value -ne 1) {
        throw 'NuGet audit JSON does not use output version 1.'
    }

    $projects = @(Get-RequiredArray -InputObject $report -PropertyName 'projects' -Location 'the report root')
    if ($projects.Count -eq 0) {
        throw 'NuGet audit JSON contains an empty projects array.'
    }

    foreach ($project in $projects) {
        $projectPath = [string] $project.path
        if ([string]::IsNullOrWhiteSpace($projectPath)) {
            throw 'NuGet audit JSON does not contain a valid project path.'
        }
        $frameworksProperty = $project.PSObject.Properties['frameworks']
        if ($null -eq $frameworksProperty) {
            continue
        }
        $frameworks = @(Get-RequiredArray -InputObject $project -PropertyName 'frameworks' -Location $projectPath)
        foreach ($framework in $frameworks) {
            $frameworkName = [string] $framework.framework
            if ([string]::IsNullOrWhiteSpace($frameworkName)) {
                $frameworkName = '<unknown framework>'
            }

            foreach ($collectionName in @('topLevelPackages', 'transitivePackages')) {
                $collectionProperty = $framework.PSObject.Properties[$collectionName]
                if ($null -eq $collectionProperty) {
                    continue
                }
                if (-not ($collectionProperty.Value -is [System.Array])) {
                    throw "NuGet audit JSON does not contain a valid $collectionName array for $projectPath ($frameworkName)."
                }

                foreach ($package in @($collectionProperty.Value)) {
                    $vulnerabilitiesProperty = $package.PSObject.Properties['vulnerabilities']
                    if ($null -eq $vulnerabilitiesProperty) {
                        throw "NuGet audit JSON does not contain a vulnerabilities array for $projectPath ($frameworkName)."
                    }
                    if (-not ($vulnerabilitiesProperty.Value -is [System.Array])) {
                        throw "NuGet audit JSON contains a malformed vulnerabilities array for $projectPath ($frameworkName)."
                    }

                    $vulnerabilities = @($vulnerabilitiesProperty.Value)
                    if ($vulnerabilities.Count -eq 0) {
                        throw "NuGet audit JSON contains an empty vulnerabilities array for $projectPath ($frameworkName)."
                    }
                    $packageId = [string] $package.id
                    if ([string]::IsNullOrWhiteSpace($packageId)) {
                        $packageId = '<unknown package>'
                    }
                    $resolvedVersion = [string] $package.resolvedVersion
                    if ([string]::IsNullOrWhiteSpace($resolvedVersion)) {
                        $resolvedVersion = '<unknown version>'
                    }
                    $findings.Add(
                        "$packageId $resolvedVersion in $projectPath ($frameworkName): $($vulnerabilities.Count) advisory record(s)"
                    )
                }
            }
        }
    }

    if ($findings.Count -gt 0) {
        foreach ($finding in $findings) {
            Write-Error -Message "Vulnerable package detected: $finding" -ErrorAction Continue
        }
        exit 1
    }
}
catch {
    Write-Error -Message $_.Exception.Message -ErrorAction Continue
    exit 1
}

Write-Output 'NuGet vulnerability audit passed.'
exit 0
