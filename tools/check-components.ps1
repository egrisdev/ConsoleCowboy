<#
.SYNOPSIS
  Lists every third-party component inside an installer and reports the ones with a known security problem.

.DESCRIPTION
  Give it the released installer, the installer built from main, or both. With both, the verdict says what to do:
  cut a release (main already has the fix) or patch main first.

  Needs Windows (msiexec), npm and internet access. The report is markdown.

  Exit code: 0 = nothing found, 1 = something needs a release or a patch, 2 = the check could not be done.

.EXAMPLE
  ./tools/check-components.ps1 -Release ConsoleCowboy-1.8.4-x64.msi -Main artifacts\installer\ConsoleCowboy-1.8.4-x64.msi
#>
param(
    [string]$Release,
    [string]$Main
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
# A field that is missing from someone else's JSON is then an error, not a silent "nothing found".
# Where a field may be missing, the code below reads it as $x['field'] instead of $x.field.
Set-StrictMode -Version Latest

enum Verdict { Clean; ReleaseNeeded; PatchNeeded }

class Component {
    [ValidateSet("NuGet", "npm")][string]$Ecosystem
    [ValidateNotNullOrEmpty()][string]$Name
    [ValidateNotNullOrEmpty()][string]$Version
    [ValidateSet("package", "runtime", "vendored", "installer")][string]$Origin

    [string] Key() { return "$($this.Ecosystem) $($this.Name) $($this.Version)" }
}

class Finding {
    [Component]$Component
    [ValidateNotNullOrEmpty()][string]$Id
    [string]$Summary
    [string]$Severity
    [string]$FixedIn
    [ValidateSet("osv", "dotnet-index")][string]$Source
    [bool]$InRelease
    [bool]$InMain

    # Without the version: a problem that main's newer version still has is the same finding, and a release wouldn't fix it.
    [string] Key() { return "$($this.Component.Name) $($this.Id)" }
    # What a new release would fix.
    [bool] OnlyInRelease() { return $this.InRelease -and -not $this.InMain }
}

# ---- Data in, data out ----

function Get-DepsComponents($deps) {
    foreach ($key in $deps.libraries.Keys) {
        $name, $version = $key -split "/", 2
        switch ($deps.libraries[$key].type) {
            "package" { [Component]@{ Ecosystem = "NuGet"; Name = $name; Version = $version; Origin = "package" } }
            "runtimepack" { [Component]@{ Ecosystem = "NuGet"; Name = $name -replace "^runtimepack\."; Version = $version; Origin = "runtime" } }
            { $_ -in "project", "reference" } { }
            default { throw "deps.json lists $key as '$_', a kind of library this check doesn't know." }
        }
    }
}

function Get-ToolsetComponents([string]$createdBy) {
    if ($createdBy -notmatch '^WiX Toolset \((\d+\.\d+\.\d+)(\.\d+)?\)$') { throw "The installer says it was made by '$createdBy', not a WiX version this check knows." }
    # Only the toolset's own version is recorded in the installer. The extensions are assumed to match it, as they do in the .wixproj.
    foreach ($name in "wix", "WixToolset.Sdk", "WixToolset.Util.wixext", "WixToolset.UI.wixext") {
        [Component]@{ Ecosystem = "NuGet"; Name = $name; Version = $Matches[1]; Origin = "installer" }
    }
}

function Get-OsvFinding([Component]$component, $advisory) {
    $fixed = foreach ($affected in $advisory['affected']) {
        if ($affected['package']?['name'] -ne $component.Name) { continue }
        foreach ($range in $affected['ranges']) {
            foreach ($change in $range['events']) { $change['fixed'] }
        }
    }
    [Finding]@{
        Component = $component
        Id        = $advisory.id
        Summary   = $advisory['summary']
        Severity  = $advisory['database_specific']?['severity']
        FixedIn   = ($fixed | Where-Object { $_ } | Select-Object -Unique) -join ", "
        Source    = "osv"
    }
}

# Microsoft's own release list, because it knows about a security update on the day it ships.
function Get-DotnetFindings([Component]$runtime, $index) {
    foreach ($newer in $index.releases) {
        if (-not $newer.security -or [semver]$newer.runtime.version -le [semver]$runtime.Version) { continue }
        [Finding]@{
            Component = $runtime
            Id        = "dotnet-$($newer.runtime.version)"
            Summary   = "Security update of $($newer.'release-date'), fixes $($newer.'cve-list'.Count) CVEs"
            FixedIn   = $newer.runtime.version
            Source    = "dotnet-index"
        }
    }
    if ($index.'support-phase' -eq "eol") {
        [Finding]@{
            Component = $runtime
            Id        = "dotnet-$($index.'channel-version')-eol"
            Summary   = ".NET $($index.'channel-version') has been out of support since $($index.'eol-date') and gets no more security updates"
            FixedIn   = "a supported .NET version"
            Source    = "dotnet-index"
        }
    }
}

# One finding per key, marked with where it was found.
function Join-Findings([Finding[]]$inRelease, [Finding[]]$inMain) {
    $joined = [ordered]@{}
    foreach ($finding in $inRelease) {
        $joined[$finding.Key()] = $finding
        $finding.InRelease = $true
    }
    foreach ($finding in $inMain) {
        if (-not $joined.Contains($finding.Key())) { $joined[$finding.Key()] = $finding }
        $joined[$finding.Key()].InMain = $true
    }
    $joined.Values
}

function Get-Verdict([Finding[]]$findings) {
    if (-not $findings) { return [Verdict]::Clean }
    if ($findings | Where-Object { $_.OnlyInRelease() }) { return [Verdict]::ReleaseNeeded }
    return [Verdict]::PatchNeeded
}

function ConvertTo-Cell([string]$text) {
    $text.Trim() -replace '\s+', ' ' -replace '([\\|<\[\]`*])', '\$1'
}

function ConvertTo-Report([Verdict]$verdict, [Finding[]]$findings, $inventories, $newerVersions) {
    $releaseOnly = @($findings | Where-Object { $_.OnlyInRelease() }).Count
    $inMain = @($findings | Where-Object InMain).Count
    $mainChecked = $inventories.Contains("Main")

    "## Security check"
    ""
    switch ($verdict) {
        "Clean" { "**Clean**: nothing to do, no component has a known security problem." }
        "PatchNeeded" { "**PatchNeeded**: patch main first. It still has $inMain known security problem(s), so a new release wouldn't fix them." }
        "ReleaseNeeded" {
            if (-not $mainChecked) { "**ReleaseNeeded**: the released installer has $releaseOnly known security problem(s). Main wasn't checked, so make sure it has the fixes before cutting a release." }
            elseif ($inMain) { "**ReleaseNeeded**: cut a release. $releaseOnly known security problem(s) in the released installer are not in main's; $inMain more are still in main and need a patch there." }
            else { "**ReleaseNeeded**: cut a release. The released installer has $releaseOnly known security problem(s) that main no longer has." }
        }
    }

    if ($findings) {
        ""
        "| Component | Version | Advisory | Severity | Fixed in | In release | In main |"
        "|---|---|---|---|---|---|---|"
        foreach ($finding in $findings) {
            $component = $finding.Component
            $url = switch ($finding.Source) {
                "osv" { "https://osv.dev/vulnerability/$($finding.Id)" }
                "dotnet-index" { "https://dotnet.microsoft.com/download/dotnet/$(([version]$component.Version).ToString(2))" }
            }
            $sides = @{ Name = "Release"; Found = $finding.InRelease }, @{ Name = "Main"; Found = $finding.InMain }
            $where = foreach ($side in $sides) {
                if (-not $inventories.Contains($side.Name)) { "not checked" } elseif ($side.Found) { "yes" } else { "no" }
            }
            # The release and main can have the same problem in different versions.
            $versions = foreach ($side in $sides | Where-Object { $_.Found }) {
                ($inventories[$side.Name].Components | Where-Object Name -eq $component.Name).Version
            }
            $cells = $component.Name, (($versions | Select-Object -Unique) -join ", "), "[$($finding.Id)]($url) $(ConvertTo-Cell $finding.Summary)",
                ($finding.Severity ? $finding.Severity.ToLowerInvariant() : "not rated"), ($finding.FixedIn ? $finding.FixedIn : "no fix yet")
            "| $(($cells + $where) -join ' | ') |"
        }
    }

    foreach ($side in $inventories.Keys) {
        ""
        "### ${side}: $($inventories[$side].File)"
        ""
        "| Component | Version | Origin |"
        "|---|---|---|"
        foreach ($component in $inventories[$side].Components) { "| $($component.Name) | $($component.Version) | $($component.Origin) |" }
    }

    if ($newerVersions) {
        ""
        "### Newer versions of vendored libraries"
        ""
        "For information only: nothing updates these by itself, and a newer version is not a security problem."
        ""
        foreach ($newer in $newerVersions) { "- $($newer.Component.Name) $($newer.Component.Version): $($newer.Latest) is on npm" }
    }
}

# ---- Files, programs and web services ----

function Get-Json([string]$uri, $body) {
    $request = @{ Uri = $uri; TimeoutSec = 60; MaximumRetryCount = 3; RetryIntervalSec = 5 }
    if ($body) { $request += @{ Method = "Post"; ContentType = "application/json"; Body = ConvertTo-Json $body -Depth 10 } }
    try { (Invoke-WebRequest @request).Content | ConvertFrom-Json -AsHashtable } catch { throw "$uri didn't answer as expected: $($_.Exception.Message)" }
}

function Invoke-Npm {
    # npm.cmd, because npm's PowerShell wrapper evaluates its arguments a second time.
    $output = npm.cmd --loglevel=error @args
    if ($LASTEXITCODE -ne 0) { throw "npm $args failed (exit $LASTEXITCODE)" }
    $output
}

function Get-NpmPackage([string]$name, [string]$version, [string]$workDir) {
    $dir = Join-Path $workDir ("$name@$version" -replace "/", "-")
    if (-not (Test-Path $dir)) {
        $null = New-Item -ItemType Directory $dir
        Push-Location $dir
        try {
            $null = Invoke-Npm pack "$name@$version"
            tar -xf (Get-ChildItem *.tgz).Name
            if ($LASTEXITCODE -ne 0) { throw "Couldn't unpack $name@$version (tar exit $LASTEXITCODE)" }
        } finally { Pop-Location }
    }
    Join-Path $dir "package"
}

# Same bytes, apart from line endings: git checks text files out with CRLF on the machine that builds the release, and npm has LF.
function Test-SameFile([string]$a, [string]$b) {
    if (-not (Test-Path $a) -or -not (Test-Path $b)) { return $false }
    $textA, $textB = $a, $b | ForEach-Object { [IO.File]::ReadAllText($_, [Text.Encoding]::Latin1).Replace("`r`n", "`n") }
    # Not -ceq: that compares as language does, and skips characters it thinks don't matter.
    [string]::Equals($textA, $textB)
}

# The declared version counts only if the shipped files are the ones npm has for it.
# While the release still ships an older version than main, declare both: each installer has to match one of them.
function Get-VendoredComponents([string]$appDir, $declared, [string]$workDir) {
    $declaredFiles = @()
    foreach ($library in $declared | Group-Object { $_.name }) {
        $match = $library.Group | Where-Object {
            if ($_.ecosystem -cne "npm" -or $_.files.Count -eq 0) { throw "vendored-components.json: $($_.name) must be an npm package with at least one file." }
            $package = Get-NpmPackage $_.name $_.version $workDir
            $files = $_.files
            -not ($files.Keys | Where-Object { -not (Test-SameFile (Join-Path $appDir $_) (Join-Path $package $files[$_])) })
        } | Select-Object -First 1
        if (-not $match) {
            throw "The installer's copy of $($library.Name) is not the declared version ($($library.Group.version -join ', ')). Correct tools/vendored-components.json."
        }
        $declaredFiles += $match.files.Keys
        [Component]@{ Ecosystem = $match.ecosystem; Name = $match.name; Version = $match.version; Origin = "vendored" }
    }

    # Everything in wwwroot/lib is someone else's code. A file there that nothing declares would never be looked up.
    $undeclared = @(Get-ChildItem (Join-Path $appDir "wwwroot/lib") -Recurse -File -ErrorAction Ignore |
        ForEach-Object { [IO.Path]::GetRelativePath($appDir, $_.FullName).Replace("\", "/") } |
        Where-Object { $_ -notin $declaredFiles })
    if ($undeclared) { throw "wwwroot/lib has files that tools/vendored-components.json doesn't declare: $($undeclared -join ', ')." }
}

function Get-MsiCreator([string]$msi) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.GetType().InvokeMember("OpenDatabase", "InvokeMethod", $null, $installer, @($msi, 0))
    $summary = $database.GetType().InvokeMember("SummaryInformation", "GetProperty", $null, $database, @(0))
    $summary.GetType().InvokeMember("Property", "GetProperty", $null, $summary, @(18))
}

function Get-InstallerComponents([string]$msi, $declared, [string]$workDir) {
    $dir = Join-Path $workDir ([guid]::NewGuid())
    $unpack = Start-Process msiexec.exe -ArgumentList "/a", "`"$msi`"", "/qn", "TARGETDIR=`"$dir`"" -Wait -PassThru
    if ($unpack.ExitCode -ne 0) { throw "Couldn't unpack $msi (msiexec exit $($unpack.ExitCode))" }

    $deps = @(Get-ChildItem $dir -Recurse -Filter *.deps.json)
    if ($deps.Count -ne 1) { throw "Expected one deps.json in $msi, found $($deps.Count)." }

    Get-DepsComponents (Get-Content -Raw $deps[0] | ConvertFrom-Json -AsHashtable)
    Get-VendoredComponents $deps[0].DirectoryName $declared $workDir
    Get-ToolsetComponents (Get-MsiCreator $msi)
}

# The advisory ids OSV has for each component, by component key.
function Find-OsvAdvisories([Component[]]$components) {
    $ids = @{}
    $questions = @(foreach ($component in $components) {
        $ids[$component.Key()] = @()
        @{ Key = $component.Key(); Query = @{ package = @{ ecosystem = $component.Ecosystem; name = $component.Name }; version = $component.Version } }
    })
    while ($questions) {
        $results = @((Get-Json "https://api.osv.dev/v1/querybatch" @{ queries = @($questions.Query) }).results)
        if ($results.Count -ne $questions.Count) { throw "OSV answered $($results.Count) of $($questions.Count) questions." }
        # A long answer comes in pages: ask again for the ones that have more.
        $questions = @(for ($i = 0; $i -lt $results.Count; $i++) {
            $ids[$questions[$i].Key] += @(foreach ($advisory in $results[$i]['vulns']) { $advisory.id })
            if ($results[$i]['next_page_token']) {
                $questions[$i].Query.page_token = $results[$i].next_page_token
                $questions[$i]
            }
        })
    }
    $ids
}

function Write-Report([string[]]$lines) {
    $lines
    if ($env:GITHUB_STEP_SUMMARY) { $lines | Add-Content $env:GITHUB_STEP_SUMMARY -Encoding utf8 }
}

# ---- The check ----

$workDir = Join-Path ([IO.Path]::GetTempPath()) "check-components-$([guid]::NewGuid())"
try {
    if (-not $Release -and -not $Main) { throw "Give it -Release, -Main or both." }
    $null = New-Item -ItemType Directory $workDir
    $declared = @(Get-Content -Raw (Join-Path $PSScriptRoot "vendored-components.json") | ConvertFrom-Json -AsHashtable)

    $inventories = [ordered]@{}
    foreach ($side in @{ Name = "Release"; Msi = $Release }, @{ Name = "Main"; Msi = $Main }) {
        if (-not $side.Msi) { continue }
        $msi = Get-Item $side.Msi
        $inventories[$side.Name] = @{ File = $msi.Name; Components = @(Get-InstallerComponents $msi.FullName $declared $workDir) }
    }
    $components = @($inventories.Values.Components | Sort-Object { $_.Key() } -Unique)

    # Old versions with a published advisory. If OSV calls either of them clean, its other answers mean nothing either.
    $canaries = @(
        @{ Component = [Component]@{ Ecosystem = "npm"; Name = "xterm"; Version = "3.8.0"; Origin = "package" }; Expected = "GHSA-mc23-976p-j42x" }
        @{ Component = [Component]@{ Ecosystem = "NuGet"; Name = "Microsoft.NETCore.App.Runtime.win-x64"; Version = "8.0.0"; Origin = "runtime" }; Expected = "*" }
    )
    $ids = Find-OsvAdvisories (@($components) + $canaries.Component | Sort-Object { $_.Key() } -Unique)
    foreach ($canary in $canaries) {
        if (-not ($ids[$canary.Component.Key()] -like $canary.Expected)) {
            throw "The check is blind: OSV no longer reports the known problem in $($canary.Component.Name) $($canary.Component.Version)."
        }
    }

    $advisories = @{}
    foreach ($id in $components | ForEach-Object { $ids[$_.Key()] } | Sort-Object -Unique) {
        $advisories[$id] = Get-Json "https://api.osv.dev/v1/vulns/$id"
    }
    $dotnetIndexes = @{}
    foreach ($runtime in $components | Where-Object Name -like "Microsoft.NETCore.App.Runtime.*") {
        $channel = ([version]$runtime.Version).ToString(2)
        $dotnetIndexes[$runtime.Key()] = Get-Json "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json"
    }

    $found = @{ Release = @(); Main = @() }
    foreach ($side in $inventories.Keys) {
        $found[$side] = @(foreach ($component in $inventories[$side].Components) {
            foreach ($id in $ids[$component.Key()]) { Get-OsvFinding $component $advisories[$id] }
            if ($dotnetIndexes.Contains($component.Key())) { Get-DotnetFindings $component $dotnetIndexes[$component.Key()] }
        })
    }
    $findings = @(Join-Findings $found.Release $found.Main)
    $verdict = Get-Verdict $findings

    $newerVersions = @(foreach ($component in $components | Where-Object Origin -eq "vendored") {
        $latest = Invoke-Npm view $component.Name version
        if ([semver]$latest -gt [semver]$component.Version) { @{ Component = $component; Latest = $latest } }
    })

    Write-Report (ConvertTo-Report $verdict $findings $inventories $newerVersions)
    exit ($verdict -eq [Verdict]::Clean ? 0 : 1)
} catch {
    [Console]::Error.WriteLine($_.ScriptStackTrace)
    Write-Report "## Security check", "", "**Could not check**: $($_.Exception.Message)", "", "This says nothing about the installer: it may or may not have a problem. Fix the cause and run the check again."
    exit 2
} finally {
    Remove-Item $workDir -Recurse -Force -ErrorAction Ignore
}
