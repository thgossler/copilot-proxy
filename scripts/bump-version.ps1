# (c) Copyright Thomas Gossler, 2026
# SPDX-License-Identifier: MIT
# Increments the repository VERSION and verifies project version properties reference it.
# Usage: ./scripts/bump-version.ps1 -Patch | -Minor | -Major
# Choose exactly one parameter; the script modifies VERSION but does not commit or tag changes.

[CmdletBinding(DefaultParameterSetName = 'Patch')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Patch')]
    [switch] $Patch,

    [Parameter(Mandatory = $true, ParameterSetName = 'Minor')]
    [switch] $Minor,

    [Parameter(Mandatory = $true, ParameterSetName = 'Major')]
    [switch] $Major
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$versionPath = Join-Path $repositoryRoot 'VERSION'
$currentVersion = [System.IO.File]::ReadAllText($versionPath).Trim()

if ($currentVersion -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
    throw "VERSION must contain a stable semantic version in X.Y.Z form. Found '$currentVersion'."
}

$version = [System.Version]::new($Matches[1], $Matches[2], $Matches[3])

if ($Major) {
    $newVersion = '{0}.0.0' -f ($version.Major + 1)
}
elseif ($Minor) {
    $newVersion = '{0}.{1}.0' -f $version.Major, ($version.Minor + 1)
}
else {
    $newVersion = '{0}.{1}.{2}' -f $version.Major, $version.Minor, ($version.Build + 1)
}

$projectFiles = Get-ChildItem -Path $repositoryRoot -Recurse -Filter '*.csproj' |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
    Sort-Object FullName

$requiredProperties = @('Version', 'AssemblyVersion', 'FileVersion', 'InformationalVersion', 'PackageVersion')
foreach ($projectFile in $projectFiles) {
    $content = [System.IO.File]::ReadAllText($projectFile.FullName)
    foreach ($property in $requiredProperties) {
        if ($content -notmatch "<$property>\`$\(CopilotProxy(?:Assembly)?Version\)</$property>") {
            throw "${property} in '$($projectFile.FullName)' must reference the central CopilotProxy version property."
        }
    }
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($versionPath, "$newVersion`n", $utf8NoBom)

Write-Host "Version updated: $currentVersion -> $newVersion"
Write-Host "Tag command: git tag v$newVersion"
