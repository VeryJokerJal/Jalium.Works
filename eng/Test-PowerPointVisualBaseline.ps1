[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $CliPath,
    [string] $EvidenceDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'),
    [switch] $CaptureReference,
    [switch] $ReportOnly
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The PowerPoint baseline uses a Windows raster comparison profile.' }
$profileFolder = Join-Path $PSScriptRoot 'compatibility'
$profilePath = Join-Path $profileFolder 'powerpoint-20625.zh-CN.json'
$profile = Get-Content -LiteralPath $profilePath -Raw | ConvertFrom-Json -AsHashtable
$fixture = Join-Path $profileFolder $profile.fixture
$frozenImage = Join-Path $profileFolder $profile.referenceImage
$cli = (Resolve-Path -LiteralPath $CliPath).Path
$cliDigest = (Get-FileHash -LiteralPath $cli).Hash
$runtimePaths = @(Get-ChildItem -LiteralPath (Split-Path -Parent $cli) -File | Where-Object {
    $_.Name -in @('Jalium.Works.Cli.dll', 'Jalium.Works.Engine.dll', 'Jalium.Works.Output.dll',
        'Jalium.Works.Cli.deps.json', 'Jalium.Works.Cli.runtimeconfig.json')
})
$runtimeDigests = [ordered]@{}
foreach ($runtimeFile in $runtimePaths) {
    $runtimeDigests[$runtimeFile.Name] = (Get-FileHash -LiteralPath $runtimeFile.FullName).Hash
}

function Assert-Digest([string] $file, [string] $expected) {
    if ((Get-FileHash -LiteralPath $file).Hash -ne $expected) { throw "Baseline digest mismatch for $([IO.Path]::GetFileName($file))." }
}

function Read-Raster([string] $file) {
    $bitmap = [Drawing.Bitmap]::new($file)
    try {
        if ($bitmap.Width -ne $profile.width -or $bitmap.Height -ne $profile.height) {
            throw "Raster size mismatch for $([IO.Path]::GetFileName($file))."
        }
        $rect = [Drawing.Rectangle]::new(0, 0, $bitmap.Width, $bitmap.Height)
        $format = [Drawing.Imaging.PixelFormat]::Format32bppArgb
        $data = $bitmap.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly, $format)
        try {
            $rowSize = $bitmap.Width * 4
            $bytes = [byte[]]::new($rowSize * $bitmap.Height)
            for ($row = 0; $row -lt $bitmap.Height; $row++) {
                $address = [IntPtr]::Add($data.Scan0, $row * $data.Stride)
                [Runtime.InteropServices.Marshal]::Copy($address, $bytes, $row * $rowSize, $rowSize)
            }
            return ,$bytes
        } finally { $bitmap.UnlockBits($data) }
    } finally { $bitmap.Dispose() }
}

function Export-Reference([string] $output) {
    $office = Get-ItemProperty -LiteralPath 'HKLM:/SOFTWARE/Microsoft/Office/ClickToRun/Configuration'
    if ($office.Platform -ne $profile.reference.platform -or $office.VersionToReport -ne $profile.reference.version -or
        $office.ClientCulture -ne $profile.reference.clientCulture -or
        !$office.UpdateChannel.TrimEnd('/').EndsWith($profile.reference.channelId, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Installed Office does not match the frozen platform, version, channel and language.'
    }
    if (Get-Process -Name POWERPNT -ErrorAction SilentlyContinue) { throw 'PowerPoint is already in use.' }
    $app = New-Object -ComObject PowerPoint.Application
    $processes = @(Get-Process -Name POWERPNT -ErrorAction Stop)
    if ($processes.Count -ne 1 -or $app.Presentations.Count -ne 0) { throw 'PowerPoint reference instance is not isolated.' }
    $owner = $processes[0]
    $deck = $null
    try {
        Assert-Digest $owner.Path $profile.reference.binarySha256
        if ($app.LanguageSettings.LanguageID(2) -ne $profile.reference.uiLanguageId) { throw 'PowerPoint UI language mismatch.' }
        $deck = $app.Presentations.Open2007($fixture, -1, 0, 0, 0)
        if ($deck.Slides.Count -ne $profile.slideCount -or $deck.PageSetup.SlideWidth -ne $profile.width -or
            $deck.PageSetup.SlideHeight -ne $profile.height) { throw 'PowerPoint fixture geometry changed.' }
        $deck.Slides.Item([int]$profile.page).Export($output, 'PNG', [int]$profile.width, [int]$profile.height)
    } finally {
        if ($deck) { $deck.Close() }
        if ((Get-Process -Id $owner.Id -ErrorAction SilentlyContinue).ProcessName -eq 'POWERPNT' -and $app.Presentations.Count -eq 0) {
            $app.Quit()
        }
    }
}

Assert-Digest $fixture $profile.fixtureSha256
Assert-Digest $frozenImage $profile.referenceSha256
$windows = Get-ItemProperty -LiteralPath 'HKLM:/SOFTWARE/Microsoft/Windows NT/CurrentVersion'
if ("$($windows.CurrentBuild).$($windows.UBR)" -ne $profile.host.windowsBuild -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne $profile.host.architecture -or
    [cultureinfo]::CurrentCulture.Name -ne $profile.host.culture -or [cultureinfo]::CurrentUICulture.Name -ne $profile.host.uiCulture -or
    [TimeZoneInfo]::Local.Id -ne $profile.host.timeZone) {
    throw 'The Works session does not match the frozen Windows build, architecture, locale and time zone.'
}
foreach ($font in $profile.host.fontFiles.GetEnumerator()) {
    Assert-Digest (Join-Path $env:WINDIR "Fonts/$($font.Key)") $font.Value
}

Add-Type -AssemblyName System.Drawing.Common
if (!('Jalium.Works.Verification.VisualRegionDiff' -as [type])) {
    Add-Type -LiteralPath (Join-Path $profileFolder 'VisualRegionDiff.cs')
}
$evidence = (New-Item -ItemType Directory -Path (Join-Path $EvidenceDirectory ('compatibility-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))) -Force).FullName
$referencePixels = Read-Raster $frozenImage
$referenceRecaptured = $false
if ($CaptureReference) {
    $referenceCopy = Join-Path $evidence 'powerpoint.png'
    Export-Reference $referenceCopy
    $currentPixels = Read-Raster $referenceCopy
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($currentPixels)) -ne
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($referencePixels))) {
        throw "The isolated PowerPoint export differs from the frozen reference. Evidence at $evidence."
    }
    $referenceRecaptured = $true
}

$inspect = & $cli inspect $fixture | ConvertFrom-Json
if ($LASTEXITCODE -or $inspect.content.slides -ne $profile.slideCount -or $inspect.content.width -ne $profile.width -or
    $inspect.content.height -ne $profile.height -or $inspect.notices.Count -ne 0) { throw 'Works import differs from the frozen slide count or geometry.' }
$candidateImage = Join-Path $evidence 'works.png'
$raster = & $cli render-png $fixture $candidateImage --page $profile.page --dpi $profile.dpi | ConvertFrom-Json
if ($LASTEXITCODE -or $raster.image.pageNumber -ne $profile.page -or $raster.image.colorSpace -ne 'sRGB' -or
    $raster.image.pixelWidth -ne $profile.width -or $raster.image.pixelHeight -ne $profile.height) {
    throw 'Works did not produce the expected output geometry and color space.'
}
$candidatePixels = Read-Raster $candidateImage
$measurements = foreach ($item in $profile.regions) {
    $tolerance = $profile.thresholds[$item.kind]
    $difference = [Jalium.Works.Verification.VisualRegionDiff]::Compare($referencePixels, $candidatePixels,
        $profile.width, $profile.height, [int[]]$item.rect, [Convert]::ToInt32($item.rgb, 16),
        $tolerance.channelDelta, $tolerance.maxEdgeDelta, [int]$tolerance.edgeNoiseRadius, [int]$item.lines, [double]$tolerance.maxCoverageDelta)
    [pscustomobject]@{ Region = $item.key; Requirement = $item.requirement; Kind = $item.kind; Difference = $difference }
}
$passed = @($measurements | Where-Object { $_.Difference.Outcome -in 'matched-bounds', 'matched-ink', 'edge-noise' }).Count
$report = [ordered]@{
    Baseline = $profile.id
    BaselineSha256 = (Get-FileHash -LiteralPath $profilePath).Hash
    CliSha256 = $cliDigest
    CliRuntimeSha256 = $runtimeDigests
    FixtureSha256 = $profile.fixtureSha256
    ReferenceSha256 = $profile.referenceSha256
    CandidateSha256 = (Get-FileHash -LiteralPath $candidateImage).Hash
    ReferenceRecaptured = $referenceRecaptured
    SlideCount = $inspect.content.slides
    Page = $profile.page
    PassedRegions = $passed
    TotalRegions = $measurements.Count
    Measurements = $measurements
}
$reportPath = Join-Path $evidence 'report.json'
$report | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Output $reportPath
Assert-Digest $cli $cliDigest
foreach ($runtimeFile in $runtimePaths) {
    Assert-Digest $runtimeFile.FullName $runtimeDigests[$runtimeFile.Name]
}
if (!$ReportOnly -and $passed -ne $measurements.Count) { throw "Visual baseline matched $passed of $($measurements.Count) regions." }
