[CmdletBinding()]
param(
    [Parameter(Mandatory)][version] $ReleaseVersion,
    [Parameter(Mandatory)][string] $OutputPath,
    [string] $CliPath,
    [string] $EvidenceDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'),
    [switch] $VerifyVisual,
    [switch] $VerifyCorpus,
    [switch] $RequireCompleteMatrix
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$requirements = Join-Path $root 'docs/requirements.csv'
$rows = @(Import-Csv -LiteralPath $requirements)
$idBytes = [Text.Encoding]::UTF8.GetBytes((($rows.id | Sort-Object -Unique) -join "`n"))
$idDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($idBytes))
if ($rows.Count -ne 450 -or $idDigest -ne 'B14D7EAB73112B977740C45CD1976754811E2DE95B1B0FDE411F91CBACD64EDA') {
    throw 'The coverage matrix must match the 450 unique IDs in the functional specification.'
}
$operations = 'read', 'render', 'edit', 'calculate', 'execute', 'export', 'roundTrip'
$requirementStates = '已实现', '有限支持', '未实现'
$operationStates = '支持', '有限支持', '未支持', '原样保留'
foreach ($row in $rows) {
    if ($row.id -notmatch '^[A-Z]+-[0-9]{3}$' -or $row.priority -notin 'P0', 'P1', 'P2', 'P3' -or
        $row.status -notin $requirementStates -or [string]::IsNullOrWhiteSpace($row.acceptance)) {
        throw "Invalid requirement at $($row.id)."
    }
    foreach ($operation in $operations) {
        if ($row.$operation -notin $operationStates) { throw "Invalid $operation coverage at $($row.id)." }
    }
    if ($row.status -eq '已实现' -and ([string]::IsNullOrWhiteSpace($row.implementation) -or [string]::IsNullOrWhiteSpace($row.profile))) {
        throw "Evidence is required for completed requirement $($row.id)."
    }
}

$visual = [ordered]@{ Status = 'not-provided' }
if ($VerifyVisual -or $RequireCompleteMatrix) {
    if (!$CliPath) { throw 'CliPath is needed to bind visual evidence to the binary being packaged.' }
    $VisualReportPath = & (Join-Path $PSScriptRoot 'Test-PowerPointVisualBaseline.ps1') -CliPath $CliPath -EvidenceDirectory $EvidenceDirectory -ReportOnly
    $profilePath = Join-Path $PSScriptRoot 'compatibility/powerpoint-20625.zh-CN.json'
    $profile = Get-Content -LiteralPath $profilePath -Raw | ConvertFrom-Json
    $report = Get-Content -LiteralPath $VisualReportPath -Raw | ConvertFrom-Json
    $candidateImage = Join-Path (Split-Path -Parent (Resolve-Path -LiteralPath $VisualReportPath).Path) 'works.png'
    $reportKeys = @($report.Measurements.Region)
    $runtimePaths = @(Get-ChildItem -LiteralPath (Split-Path -Parent (Resolve-Path -LiteralPath $CliPath).Path) -File | Where-Object {
        $_.Name -in @('Jalium.Works.Cli.dll', 'Jalium.Works.Engine.dll', 'Jalium.Works.Output.dll',
            'Jalium.Works.Cli.deps.json', 'Jalium.Works.Cli.runtimeconfig.json')
    })
    $runtimeReport = @($report.CliRuntimeSha256.PSObject.Properties)
    if ($runtimeReport.Count -ne $runtimePaths.Count -or @($runtimePaths | Where-Object {
        $report.CliRuntimeSha256.($_.Name) -ne (Get-FileHash -LiteralPath $_.FullName).Hash
    }).Count -ne 0) {
        throw 'The CLI runtime files differ from the visual evidence.'
    }
    if ($report.CliSha256 -ne (Get-FileHash -LiteralPath $CliPath).Hash -or
        $report.BaselineSha256 -ne (Get-FileHash -LiteralPath $profilePath).Hash -or
        $report.Baseline -ne $profile.id -or $report.FixtureSha256 -ne $profile.fixtureSha256 -or
        $report.ReferenceSha256 -ne $profile.referenceSha256 -or
        $report.CandidateSha256 -ne (Get-FileHash -LiteralPath $candidateImage).Hash -or
        (Compare-Object $profile.regions.key $reportKeys) -or $report.TotalRegions -ne $profile.regions.Count) {
        throw 'The visual evidence belongs to another binary, fixture, or baseline.'
    }
    $failed = @($report.Measurements | Where-Object { $_.Difference.Outcome -notin 'matched-bounds', 'matched-ink', 'edge-noise' })
    if ($report.PassedRegions -ne $profile.regions.Count - $failed.Count) { throw 'Visual evidence has inconsistent results.' }
    $visual = [ordered]@{
        Status = if ($failed.Count) { 'differences' } else { 'matched-regions' }
        Baseline = $report.Baseline
        ReferenceRecaptured = $report.ReferenceRecaptured
        Matches = $report.PassedRegions
        Total = $report.TotalRegions
        ReportSha256 = (Get-FileHash -LiteralPath $VisualReportPath).Hash
        CliSha256 = $report.CliSha256
        CliRuntimeSha256 = $report.CliRuntimeSha256
        Exceptions = @($failed | ForEach-Object {
            [ordered]@{ Region = $_.Region; Requirement = $_.Requirement; Result = $_.Difference.Outcome; EdgeDelta = $_.Difference.EdgeDelta }
        })
    }
}

$unresolved = @($rows | Where-Object status -ne '已实现')
$corpus = [ordered]@{ Status = 'not-provided' }
if ($VerifyCorpus -or $RequireCompleteMatrix) {
    if (!$CliPath) { throw 'CliPath is needed to bind the compatibility corpus to the binary being packaged.' }
    $corpusReportPath = & (Join-Path $PSScriptRoot 'Test-CompatibilityCorpus.ps1') -CliPath $CliPath -EvidenceDirectory $EvidenceDirectory
    $result = Get-Content -LiteralPath $corpusReportPath -Raw | ConvertFrom-Json
    $cliName = [IO.Path]::GetFileName($CliPath)
    $recorded = $result.candidate.files | Where-Object name -eq $cliName
    $candidateVersion = ($result.candidate.productVersion -split '\+', 2)[0]
    if ($candidateVersion -ne $ReleaseVersion.ToString() -or $recorded.sha256 -ne (Get-FileHash -LiteralPath $CliPath).Hash -or
        $result.matrix.sha256 -ne (Get-FileHash -LiteralPath $requirements).Hash -or
        $result.manifestSha256 -ne (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'compatibility/corpus.json')).Hash -or
        $result.caseCount -ne ($result.passedCases + $result.failedCases)) {
        throw 'The compatibility corpus evidence belongs to another release or requirement matrix.'
    }
    $corpus = [ordered]@{
        Status = if ($result.failedCases) { 'differences' } else { 'matched-cases' }
        Version = $result.corpusVersion
        ManifestSha256 = $result.manifestSha256
        ReportSha256 = (Get-FileHash -LiteralPath $corpusReportPath).Hash
        CandidateFiles = $result.candidate.files
        PassedCases = $result.passedCases
        TotalCases = $result.caseCount
        RequirementTags = $result.requirementTags
        PassingTriplets = $result.highPriorityRequirementsWithPassingTriplets
        HighPriorityRequirements = $result.highPriorityRequirementCount
    }
}
$dimensions = [ordered]@{}
foreach ($operation in $operations) {
    $dimensions[$operation] = [ordered]@{}
    foreach ($state in $operationStates) {
        $dimensions[$operation][$state] = @($rows | Where-Object { $_.$operation -eq $state }).Count
    }
}
$priority = foreach ($tier in 'P0', 'P1', 'P2', 'P3') {
    $tierRows = @($rows | Where-Object priority -eq $tier)
    [ordered]@{
        Priority = $tier
        Total = $tierRows.Count
        Complete = @($tierRows | Where-Object status -eq '已实现').Count
        Limited = @($tierRows | Where-Object status -eq '有限支持').Count
        Unimplemented = @($tierRows | Where-Object status -eq '未实现').Count
    }
}
$complete = $unresolved.Count -eq 0 -and $visual.Status -eq 'matched-regions' -and
    $corpus.Status -eq 'matched-cases' -and $corpus.PassingTriplets -eq $corpus.HighPriorityRequirements
$coverage = [ordered]@{
    Release = $ReleaseVersion.ToString()
    RequirementsSha256 = (Get-FileHash -LiteralPath $requirements).Hash
    Matrix = [ordered]@{
        Total = $rows.Count
        Complete = $rows.Count - $unresolved.Count
        Limited = @($rows | Where-Object status -eq '有限支持').Count
        Unimplemented = @($rows | Where-Object status -eq '未实现').Count
        ByPriority = @($priority)
        ByOperation = $dimensions
        UnresolvedP0 = @($unresolved | Where-Object priority -eq 'P0' | Select-Object id, title, status)
    }
    VisualCheck = $visual
    CompatibilityCorpus = $corpus
    PlatformEvidence = [ordered]@{
        WindowsX64 = 'See the native executable and runtime records in Aot.md and DeliveryProfile.md.'
        LinuxX64 = 'See the WSL headless verification in Aot.md. Physical device coverage is tracked separately.'
    }
    CompleteMatrixGate = $complete
}
$coverage | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding utf8
if ($RequireCompleteMatrix -and !$complete) {
    throw "The complete matrix gate failed. See $OutputPath."
}
