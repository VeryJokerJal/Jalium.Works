[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $CliPath,
    [string] $ManifestPath = (Join-Path $PSScriptRoot 'compatibility/corpus.json'),
    [string] $EvidenceDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$manifestFile = Get-Item -LiteralPath $ManifestPath
$corpusRoot = $manifestFile.Directory.FullName
$manifestHash = (Get-FileHash -LiteralPath $manifestFile.FullName).Hash
$manifest = Get-Content -LiteralPath $manifestFile.FullName -Raw | ConvertFrom-Json -AsHashtable
$repo = Split-Path -Parent $PSScriptRoot
$matrixPath = Join-Path $repo 'docs/requirements.csv'
$matrixHash = (Get-FileHash -LiteralPath $matrixPath).Hash
$requirements = @(Import-Csv -LiteralPath $matrixPath)
$matrixIds = @($requirements.id | Sort-Object -Unique)
$matrixIdHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($matrixIds -join "`n"))))
if ($manifest.schemaVersion -ne 1 -or !$manifest.corpusVersion -or !$manifest.expectationBaseline) {
    throw 'The corpus manifest is missing a supported schema, corpus version or expectation baseline.'
}
if ($requirements.Count -ne $manifest.requirementMatrix.idCount -or $matrixIds.Count -ne $requirements.Count -or
    $matrixIdHash -cne $manifest.requirementMatrix.idSetSha256) {
    throw 'The corpus is not bound to the requirement ID set in the source matrix.'
}

$cli = Get-Item -LiteralPath (Resolve-Path -LiteralPath $CliPath).Path
if ($cli.PSIsContainer) { throw 'CliPath must be an executable or managed CLI assembly.' }
$candidateFiles = @($cli)
$managed = $cli.Extension -ieq '.dll'
$launcher = if ($managed) { (Get-Command dotnet -CommandType Application).Source } else { $cli.FullName }
$candidateFiles += @(Get-ChildItem -LiteralPath $cli.Directory.FullName -File | Where-Object {
    $_.FullName -ne $cli.FullName -and $_.Name -in @('Jalium.Works.Engine.dll', 'Jalium.Works.Output.dll', 'SkiaSharp.dll',
        'Jalium.Works.Cli.deps.json', 'Jalium.Works.Cli.runtimeconfig.json', 'libSkiaSharp.dll', 'libSkiaSharp.so', 'libSkiaSharp.dylib')
})
$candidateHashes = foreach ($file in $candidateFiles) {
    [ordered]@{ name = $file.Name; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
}

function Get-VerifiedFile([string] $relative, [string] $digest) {
    if ($relative -notmatch '^(?:[a-z0-9][a-z0-9.-]*/)*[a-z0-9][a-z0-9.-]*$' -or $digest -cnotmatch '^[0-9A-F]{64}$') {
        throw "Invalid relative path or SHA-256 for corpus asset '$relative'."
    }
    $file = Get-Item -LiteralPath (Join-Path $corpusRoot $relative)
    $expectedParent = $corpusRoot + [IO.Path]::DirectorySeparatorChar
    if ($file.PSIsContainer -or !$file.FullName.StartsWith($expectedParent, [StringComparison]::Ordinal) -or
        ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Corpus asset must be a regular file under the manifest directory: $relative"
    }
    for ($folder = $file.Directory; $folder.FullName -ne $corpusRoot; $folder = $folder.Parent) {
        if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked corpus asset directory: $relative" }
    }
    if ((Get-FileHash -LiteralPath $file.FullName).Hash -cne $digest) { throw "Corpus digest mismatch: $relative" }
    $file
}

function Invoke-Candidate([string[]] $arguments, [int] $expectedExitCode) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $launcher
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    if ($managed) { $start.ArgumentList.Add($cli.FullName) }
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw 'The candidate exceeded the 30-second corpus step budget.'
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne $expectedExitCode) {
            throw "Expected exit $expectedExitCode, found $($process.ExitCode). $stderr $stdout"
        }
        $json = if ($expectedExitCode -eq 0) { $stdout } else { $stderr }
        $other = if ($expectedExitCode -eq 0) { $stderr } else { $stdout }
        if (!$json.Trim() -or $other.Trim()) { throw 'The candidate did not emit exactly one JSON result on the expected stream.' }
        [pscustomobject]@{ exitCode = $process.ExitCode; result = (ConvertFrom-Json -InputObject $json -AsHashtable -NoEnumerate) }
    } finally { $process.Dispose() }
}

function Assert-Expectation($actual, $expected, [string] $name) {
    if ($expected -is [System.Collections.IDictionary]) {
        if ($actual -isnot [System.Collections.IDictionary]) { throw "Expected a JSON object at $name." }
        foreach ($key in $expected.Keys) {
            if (!$actual.Contains($key)) { throw "Missing expected field $name.$key." }
            Assert-Expectation $actual[$key] $expected[$key] "$name.$key"
        }
        return
    }
    if ($expected -is [array]) {
        if ($actual -isnot [array] -or $actual.Count -ne $expected.Count) { throw "Unexpected JSON array length at $name." }
        for ($index = 0; $index -lt $expected.Count; $index++) {
            Assert-Expectation $actual[$index] $expected[$index] "$name[$index]"
        }
        return
    }
    if (($null -eq $expected) -ne ($null -eq $actual) -or ($expected -is [string]) -ne ($actual -is [string]) -or
        ($expected -is [bool]) -ne ($actual -is [bool]) -or $expected -cne $actual) {
        throw "Unexpected value at $name. Expected '$expected', found '$actual'."
    }
}

function Assert-OutputFormat([string] $file, [string] $operation, $observed) {
    if ($operation -cnotin 'render-png', 'convert-pdf') { return }
    $bytes = [byte[]]::new($(if ($operation -ceq 'render-png') { 24 } else { 5 }))
    $stream = [IO.File]::OpenRead($file)
    try { $stream.ReadExactly($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    if ($operation -ceq 'convert-pdf') {
        if ([Text.Encoding]::ASCII.GetString($bytes) -cne '%PDF-') { throw 'The output does not have a PDF header.' }
        return
    }
    if ([Convert]::ToHexString([byte[]]$bytes[0..15]) -cne '89504E470D0A1A0A0000000D49484452') {
        throw 'The image does not have a valid PNG header and IHDR chunk.'
    }
    $width = ($bytes[16] * 16777216) + ($bytes[17] * 65536) + ($bytes[18] * 256) + $bytes[19]
    $height = ($bytes[20] * 16777216) + ($bytes[21] * 65536) + ($bytes[22] * 256) + $bytes[23]
    if ($width -ne $observed.image.pixelWidth -or $height -ne $observed.image.pixelHeight) {
        throw 'The PNG pixel dimensions disagree with the CLI receipt.'
    }
}

function Invoke-CaseStep($step, [string] $file, [string] $directory, [string] $extension, [string] $digest) {
    $output = $null
    $pdf = Join-Path $directory 'output.pdf'
    switch -CaseSensitive ($step.operation) {
        'inspect' { $arguments = @('inspect', $file) }
        'copy-original' {
            $output = Join-Path $directory "copy.$extension"
            $arguments = @('convert', $file, $output)
        }
        'convert-pdf' {
            $output = $pdf
            $arguments = @('convert', $file, $output)
        }
        'cell' { $arguments = @('cell', $file, $step.sheet, $step.address) }
        'find-pdf' {
            $source = switch -CaseSensitive ($step['source']) {
                { $null -eq $_ } { $file }
                'output-pdf' { $pdf }
                default { throw 'Unknown search source in corpus step.' }
            }
            if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw 'The PDF search source is unavailable.' }
            $arguments = @('find-pdf', $source, $step.query)
        }
        'render-png' {
            $output = Join-Path $directory "page-$($step.page).png"
            $arguments = @('render-png', $file, $output, '--page', [string]$step.page, '--dpi', [string]$step.dpi)
        }
        default { throw "Unknown corpus operation '$($step.operation)'." }
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $observed = Invoke-Candidate $arguments ([int]$step['exitCode'])
    $clock.Stop()
    Assert-Expectation $observed.result $step.expected $step.operation
    $evidence = [ordered]@{
        operation = $step.operation; exitCode = $observed.exitCode; elapsedMs = [math]::Round($clock.Elapsed.TotalMilliseconds, 2)
        observed = $observed.result
    }
    if ($output) {
        if ($observed.exitCode -ne 0) {
            if (Test-Path -LiteralPath $output) { throw 'A rejected conversion wrote its output target.' }
        } else {
            $artifact = Get-Item -LiteralPath $output
            $artifactHash = (Get-FileHash -LiteralPath $artifact.FullName).Hash
            if ($artifact.Length -eq 0) { throw 'The candidate wrote an empty output.' }
            if ($step.operation -ceq 'copy-original' -and $digest -cne $artifactHash) { throw 'The original copy has different bytes.' }
            Assert-OutputFormat $artifact.FullName $step.operation $observed.result
            $evidence.artifact = [ordered]@{ name = $artifact.Name; bytes = $artifact.Length; sha256 = $artifactHash }
        }
    }
    $evidence
}

$assets = @{}
foreach ($assetId in $manifest.assets.Keys) {
    $asset = $manifest.assets[$assetId]
    $source = $manifest.sources[$asset.source]
    if (!$source -or $source.classification -cne 'synthetic' -or !$source.producer -or !$source.origin) {
        throw "Asset '$assetId' must have a versioned synthetic provenance record in this corpus."
    }
    if ($source['sourceAsset'] -and !$manifest.assets.Contains($source.sourceAsset)) { throw "Unknown parent asset for '$assetId'." }
    $assets[$assetId] = Get-VerifiedFile $asset.path $asset.sha256
}

foreach ($profile in $manifest.referenceProfiles) {
    $profileFile = Get-VerifiedFile $profile.path $profile.sha256
    $null = Get-VerifiedFile $profile.referenceImage $profile.referenceSha256
    $visual = Get-Content -LiteralPath $profileFile.FullName -Raw | ConvertFrom-Json
    if ($visual.id -cne $profile.id -or $visual.fixture -cne $manifest.assets[$profile.asset].path -or
        $visual.fixtureSha256 -cne $manifest.assets[$profile.asset].sha256 -or
        $visual.referenceImage -cne $profile.referenceImage -or $visual.referenceSha256 -cne $profile.referenceSha256) {
        throw "Inconsistent pinned visual profile '$($profile.id)'."
    }
}

$formats = @{ DOCX = 'docx'; XLSX = 'xlsx'; PPTX = 'pptx'; PDF = 'pdf' }
$categories = @('normal', 'boundary', 'malformed')
$caseIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($definition in $manifest.cases) {
    if ($definition.id -cnotmatch '^[a-z0-9]+(-[a-z0-9]+)*$' -or !$caseIds.Add($definition.id) -or
        !$formats.ContainsKey($definition.format) -or $definition.category -cnotin $categories -or !$definition.scope -or
        !$assets.ContainsKey($definition.asset) -or $definition.requirements.Count -eq 0 -or $definition.steps.Count -eq 0) {
        throw "Invalid case definition for '$($definition.id)'."
    }
    $inputName = $definition['inputName'] ?? $assets[$definition.asset].Name
    if ($inputName -cnotmatch '^[a-z0-9][a-z0-9.-]*$') { throw "Invalid corpus input name '$inputName'." }
    if ($assets[$definition.asset].Extension -cne ".$($formats[$definition.format])") { throw "Fixture format mismatch for '$($definition.id)'." }
    foreach ($id in $definition.requirements) {
        if ($id -cnotin $matrixIds) { throw "Unknown requirement '$id' in case '$($definition.id)'." }
    }
    foreach ($step in $definition.steps) {
        if (!$step.operation -or !$step.Contains('expected') -or [int]$step['exitCode'] -notin 0, 1, 3, 4 -or
            ($step.operation -ceq 'render-png' -and ($step.page -isnot [long] -or $step.page -lt 1 -or $step.page -gt 1000 -or
             $step.dpi -isnot [long] -or $step.dpi -lt 36 -or $step.dpi -gt 600))) {
            throw "Invalid step in case '$($definition.id)'."
        }
    }
    if ($definition.category -ceq 'malformed' -and !($definition.steps | Where-Object { $_['exitCode'] -eq 1 })) {
        throw "Malformed case '$($definition.id)' must assert a parser rejection."
    }
}
if (!$manifest.cases.Count) { throw 'The corpus has no cases.' }

$run = Join-Path $EvidenceDirectory ('compatibility-corpus-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($run)
$results = foreach ($definition in $manifest.cases) {
    $asset = $manifest.assets[$definition.asset]
    $casePath = Join-Path $run $definition.id
    $null = [IO.Directory]::CreateDirectory($casePath)
    $inputName = $definition['inputName'] ?? $assets[$definition.asset].Name
    $fixture = Join-Path $casePath $inputName
    [IO.File]::Copy($assets[$definition.asset].FullName, $fixture, $false)
    $evidence = [Collections.Generic.List[object]]::new()
    $record = [ordered]@{
        id = $definition.id; format = $definition.format; category = $definition.category; scope = $definition.scope
        requirements = $definition.requirements; asset = $definition.asset; sha256 = $asset.sha256; source = $asset.source
        status = 'passed'; steps = $evidence; failure = $null
    }
    try {
        if ((Get-FileHash -LiteralPath $fixture).Hash -cne $asset.sha256) { throw 'The copied fixture digest does not match.' }
        foreach ($step in $definition.steps) {
            $evidence.Add((Invoke-CaseStep $step $fixture $casePath $formats[$definition.format] $asset.sha256))
        }
        if ((Get-FileHash -LiteralPath $fixture).Hash -cne $asset.sha256) { throw 'The candidate changed its input fixture.' }
    } catch {
        $record.status = 'failed'
        $record.failure = $_.Exception.Message
    }
    $record
}

for ($i = 0; $i -lt $candidateFiles.Count; $i++) {
    if ((Get-FileHash -LiteralPath $candidateFiles[$i].FullName).Hash -cne $candidateHashes[$i].sha256) {
        throw 'A candidate component changed while its corpus cases were running.'
    }
}
if ((Get-FileHash -LiteralPath $manifestFile.FullName).Hash -cne $manifestHash -or
    (Get-FileHash -LiteralPath $matrixPath).Hash -cne $matrixHash) {
    throw 'The corpus manifest or requirement matrix changed while its cases were running.'
}

$passed = @($results | Where-Object status -eq 'passed')
$failed = @($results | Where-Object status -eq 'failed')
$byRequirement = @{}
foreach ($result in $passed) {
    foreach ($id in $result.requirements) {
        if (!$byRequirement.ContainsKey($id)) { $byRequirement[$id] = @{} }
        $byRequirement[$id][$result.category] = @($byRequirement[$id][$result.category] + $result.id)
    }
}
$coverage = foreach ($row in $requirements) {
    $map = $byRequirement[$row.id]
    [ordered]@{
        id = $row.id; priority = $row.priority
        normal = @(if ($map -and $map.ContainsKey('normal')) { $map['normal'] })
        boundary = @(if ($map -and $map.ContainsKey('boundary')) { $map['boundary'] })
        malformed = @(if ($map -and $map.ContainsKey('malformed')) { $map['malformed'] })
    }
}
$triplets = @($coverage | Where-Object { $_.normal.Count -and $_.boundary.Count -and $_.malformed.Count })
$highPriority = @($requirements | Where-Object priority -in 'P0', 'P1')
$report = [ordered]@{
    corpusVersion = $manifest.corpusVersion; expectationBaseline = $manifest.expectationBaseline; manifestSha256 = $manifestHash
    candidate = [ordered]@{
        kind = if ($managed) { 'managed-assembly' } else { 'executable' }; productVersion = $cli.VersionInfo.ProductVersion
        files = @($candidateHashes)
    }
    runAt = [DateTimeOffset]::UtcNow.ToString('O')
    matrix = [ordered]@{ total = $requirements.Count; idSetSha256 = $matrixIdHash; sha256 = $matrixHash }
    caseCount = $manifest.cases.Count; passedCases = $passed.Count; failedCases = $failed.Count
    requirementTags = $byRequirement.Count
    highPriorityRequirementCount = $highPriority.Count
    highPriorityRequirementsWithPassingTriplets = @($triplets | Where-Object priority -in 'P0', 'P1').Count
    referenceProfiles = $manifest.referenceProfiles
    requirements = @($coverage); cases = @($results)
}
$reportPath = Join-Path $run 'report.json'
$report | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $reportPath -Encoding utf8NoBOM
if ($failed.Count) { throw "$($failed.Count) corpus case(s) failed. See $reportPath." }
$reportPath
