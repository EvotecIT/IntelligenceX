#requires -Version 7.5
<#
.SYNOPSIS
Exports selected committed documents into a portable Ledger catalog.
.DESCRIPTION
Use a private enrollment file. Fetch desired refs separately. Copy knowledge/
before replacing project-catalog.json. No checkout or network access is needed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EnrollmentPath,
    [Parameter(Mandatory)][string]$DestinationDirectory
)

$ErrorActionPreference = 'Stop'
$git = (Get-Command git -CommandType Application | Select-Object -First 1).Source
function Read-LedgerGitBlob([string]$Directory, [string]$Spec, [int]$Length) {
    $start = [Diagnostics.ProcessStartInfo]::new($git)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    foreach ($arg in @('--no-replace-objects','cat-file','blob',$Spec)) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $bytes = [byte[]]::new($Length)
        $stream = $process.StandardOutput.BaseStream
        $stream.ReadExactly($bytes, 0, $Length)
        if ($stream.ReadByte() -ne -1 -or !$process.WaitForExit(30000) -or $process.ExitCode -ne 0) {
            throw 'Cannot read enrolled blob.'
        }
        return ,$bytes
    } finally { $process.Dispose() }
}

$spec = Get-Content -LiteralPath $EnrollmentPath -Raw | ConvertFrom-Json -DateKind String
$root = [IO.Path]::GetFullPath($DestinationDirectory, $PWD.ProviderPath)
$knowledge = [IO.Path]::Combine($root, 'knowledge')
for ($dir = [IO.DirectoryInfo]::new($knowledge); $null -ne $dir; $dir = $dir.Parent) {
    if ($dir.LinkTarget -or ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw 'Use an unlinked destination.'
    }
}
if (Test-Path -LiteralPath $root) { throw 'Choose a new directory for each export.' }
[void][IO.Directory]::CreateDirectory($knowledge)
if (!$spec.projects -or $spec.projects.Count -gt 128) { throw 'Expected 1 to 128 projects.' }
$total = 0L
$ids = [Collections.Generic.HashSet[string]]::new()
$projects = foreach ($project in $spec.projects) {
    if ($project.id -cnotmatch '^[a-z0-9][a-z0-9._-]{0,79}$' -or !$ids.Add($project.id) -or
        $project.repository -notmatch '^[a-z0-9_.-]+/[a-z0-9_.-]+$' -or !$project.name -or
        ![IO.Path]::IsPathFullyQualified($project.directory) -or !$project.ref -or $project.sources.Count -gt 64) {
        throw 'Invalid project enrollment.'
    }
    $revision = & $git --no-replace-objects -C $project.directory rev-parse --verify --end-of-options "$($project.ref)^{commit}"
    if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '^[a-f0-9]{40}(?:[a-f0-9]{24})?$') { throw 'Missing enrolled commit.' }
    $documents = [Collections.Generic.HashSet[string]]::new()
    $sources = foreach ($source in $project.sources) {
        $path = $source.relativePath
        if ($source.id -cnotmatch '^[a-z0-9][a-z0-9._-]{0,79}$' -or !$documents.Add($source.id) -or
            !$source.title -or !$path -or $path -match '[:\\\p{C}]|(^|/)(\.{0,2})(/|$)') { throw 'Invalid enrolled source.' }
        if ($source.title.Length -gt 160 -or [string]::IsNullOrWhiteSpace($source.title) -or
            ($source.outcome ?? 'reference') -cnotin @('reference','accepted','rejected','superseded') -or
            ($null -ne $source.supersededBy -and $source.supersededBy -cnotmatch '^[a-z0-9][a-z0-9._-]{0,79}$')) {
            throw 'Invalid source metadata.'
        }
        $blob = $revision + ':' + $path
        $length = & $git --no-replace-objects -C $project.directory cat-file -s $blob
        if ($LASTEXITCODE -ne 0 -or [long]$length -gt 1MB) { throw 'Missing or oversized enrolled source.' }
        $total += [long]$length
        if ($total -gt 16MB) { throw 'Source budget exceeded.' }
        $bytes = Read-LedgerGitBlob $project.directory $blob $length
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        $file = [IO.FileInfo]::new([IO.Path]::Combine($knowledge, "$hash.md"))
        if ($file.LinkTarget) { throw 'Linked snapshot.' }
        if ($file.Exists) {
            if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne $hash) { throw 'Damaged snapshot.' }
        } else {
            $stream = $file.Open([IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            try { $stream.Write($bytes) } finally { $stream.Dispose() }
        }
        $urlPath = ($path.Split('/') | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/'
        @{
            id = $source.id
            title = $source.title
            path = "knowledge/$hash.md"
            sha256 = $hash
            sourceRef = "https://github.com/$($project.repository)/blob/$revision/$urlPath"
            outcome = $source.outcome ?? 'reference'
            verifiedAtUtc = $source.verifiedAtUtc
            supersededBy = $source.supersededBy
        }
    }
    @{
        id = $project.id
        name = $project.name
        repository = $project.repository
        revision = $revision
        sources = @($sources)
        responsibilities = $project.responsibilities ?? @()
        dependencies = $project.dependencies ?? @()
        coverage = $project.coverage ?? @('responsibilities:not-enrolled')
    }
}
$catalog = @{
    schemaVersion = 1
    observedAtUtc = [DateTimeOffset]::UtcNow
    projects = @($projects)
    workLabels = $spec.workLabels ?? @()
} | ConvertTo-Json -Depth 16
if ([Text.Encoding]::UTF8.GetByteCount($catalog) -gt 1MB) { throw 'Catalog budget exceeded.' }
$destination = Join-Path $root 'project-catalog.json'
$pending = Join-Path $root ([guid]::NewGuid().ToString('N') + '.pending')
[IO.File]::WriteAllText($pending, $catalog)
[IO.File]::Move($pending, $destination, $false)
Get-Item -LiteralPath $destination
