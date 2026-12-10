[CmdletBinding()]
param(
    [Parameter(Mandatory)][Uri] $Origin,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string] $Token,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string] $FontSha256,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][Guid] $TenantId,
    [Parameter(Mandatory)][string] $CertificatePath,
    [switch] $ExpectMissingFont
)

$ErrorActionPreference = 'Stop'
if (!$Origin.IsAbsoluteUri -or $Origin.Scheme -cne 'https' -or $Origin.Host -cne '127.0.0.1' -or
    $Origin.Port -lt 1024 -or $Origin.UserInfo -or $Origin.PathAndQuery -cne '/' -or $Origin.Fragment -or
    $TenantId -eq [Guid]::Empty) {
    throw 'The container proof requires a loopback HTTPS origin with an ephemeral port and an isolated tenant.'
}

$curlPath = (Get-Command curl -CommandType Application | Select-Object -First 1).Source
$certificate = (Resolve-Path -LiteralPath $CertificatePath).ProviderPath
$proofRoot = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$run = Join-Path $proofRoot ('service-proof-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$url = $Origin.GetLeftPart([UriPartial]::Authority)
$replyPath = Join-Path $run 'response.bin'
$searchText = 'HeadlessProof' + $TenantId.ToString('N').Substring(0, 16)
$inputPath = Join-Path $run 'headless.docx'

function New-ContainerWordFixture([string] $Text) {
    $parts = [ordered]@{
        '[Content_Types].xml' = @'
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
</Types>
'@
        '_rels/.rels' = @'
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
</Relationships>
'@
        'word/document.xml' = @"
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
  <w:body>
    <w:tbl>
      <w:tblPr><w:tblW w:w="7200" w:type="dxa"/></w:tblPr>
      <w:tblGrid><w:gridCol w:w="7200"/></w:tblGrid>
      <w:tr>
        <w:tc>
          <w:tcPr><w:tcW w:w="7200" w:type="dxa"/></w:tcPr>
          <w:p>
            <w:r>
              <w:rPr>
                <w:rFonts w:ascii="Liberation Sans" w:hAnsi="Liberation Sans" w:eastAsia="Liberation Sans" w:cs="Liberation Sans"/>
                <w:sz w:val="28"/>
              </w:rPr>
              <w:t>$Text</w:t>
            </w:r>
          </w:p>
        </w:tc>
      </w:tr>
    </w:tbl>
    <w:sectPr>
      <w:pgSz w:w="12240" w:h="15840"/>
      <w:pgMar w:top="720" w:right="720" w:bottom="720" w:left="720" w:header="0" w:footer="0" w:gutter="0"/>
    </w:sectPr>
  </w:body>
</w:document>
"@
    }
    $buffer = [IO.MemoryStream]::new()
    try {
        $zip = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($part in $parts.GetEnumerator()) {
                $stream = $zip.CreateEntry($part.Key).Open()
                try {
                    $data = [Text.Encoding]::UTF8.GetBytes($part.Value)
                    $stream.Write($data, 0, $data.Length)
                } finally { $stream.Dispose() }
            }
        } finally { $zip.Dispose() }
        return ,$buffer.ToArray()
    } finally { $buffer.Dispose() }
}

function Invoke-ContainerRequest {
    param(
        [Parameter(Mandatory)][string] $Route,
        [string] $Method = 'GET',
        [int] $ExpectedStatus = 200,
        [Guid] $Key = [Guid]::Empty,
        [string] $UploadPath,
        [string] $Destination = $replyPath
    )

    $arguments = @(
        '--disable', '--silent', '--show-error', '--noproxy', '127.0.0.1', '--proto', '=https',
        '--cacert', $certificate, '--connect-timeout', '3', '--max-time', '8',
        '--request', $Method, '--header', '@-', '--output', $Destination,
        '--write-out', '%{http_code}\n%{content_type}\n%header{location}'
    )
    if ($Key -ne [Guid]::Empty) {
        $arguments += @('--header', ('Idempotency-Key: ' + $Key.ToString('D')))
    }
    if ($UploadPath) {
        $name = [Uri]::EscapeDataString([IO.Path]::GetFileName($UploadPath))
        $arguments += @('--header', ('X-Works-Filename: ' + $name),
            '--header', 'Content-Type: application/octet-stream', '--data-binary', ('@' + $UploadPath))
    }
    # Pass each argument literally, and keep the test bearer on stdin.
    $start = [Diagnostics.ProcessStartInfo]::new($curlPath)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    foreach ($argument in ($arguments + @('--url', "$url$Route"))) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $process.StandardInput.WriteLine("Authorization: Bearer $Token")
        $process.StandardInput.Close()
        if (!$process.WaitForExit(12000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "$Method $Route exceeded the HTTP verification budget."
        }
        $response = $stdout.GetAwaiter().GetResult() -split '\r?\n'
        $curlExit = $process.ExitCode
    } finally { $process.Dispose() }
    if ($curlExit -ne 0 -or $response.Count -lt 2) {
        throw "$Method $Route failed over the pinned loopback connection."
    }
    if ($response[0] -cne $ExpectedStatus.ToString([Globalization.CultureInfo]::InvariantCulture)) {
        throw "$Method $Route returned HTTP $($response[0]), expected $ExpectedStatus."
    }
    [pscustomobject]@{
        Path = $Destination
        MediaType = $response[1].Split(';')[0].Trim()
        Location = if ($response.Count -gt 2) { $response[2] } else { '' }
    }
}

function Read-ContainerJson($Response) {
    if ($Response.MediaType -cne 'application/json') { throw 'The service did not return JSON.' }
    $raw = [IO.File]::ReadAllText($Response.Path)
    [pscustomobject]@{ Raw = $raw; Body = ConvertFrom-Json -InputObject $raw -AsHashtable }
}

function Submit-ContainerJob([string] $Route, [string] $Format, [Guid] $Key, [string] $UploadPath) {
    $response = Invoke-ContainerRequest -Route $Route -Method POST -ExpectedStatus 202 -Key $Key -UploadPath $UploadPath
    $job = (Read-ContainerJson $response).Body
    $jobId = [Guid]$job.id
    if ($jobId -eq [Guid]::Empty -or $job.format -cne $Format -or
        $response.Location -cne ('/v1/jobs/' + $jobId.ToString('D'))) {
        throw "The service did not accept a $Format job with a job location."
    }
    return $jobId
}

function Wait-ContainerJob([Guid] $JobId) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $status = Read-ContainerJson (Invoke-ContainerRequest "/v1/jobs/$JobId")
        if ($status.Body.state -cnotin @('Queued', 'Running', 'CancelRequested')) { return $status }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 45)
    throw "Container job $JobId timed out in state $($status.Body.state)."
}

function Receive-ContainerArtifact($Job, [string] $MediaType, [string] $Filename) {
    $path = Join-Path $run $Filename
    $response = Invoke-ContainerRequest -Route "/v1/jobs/$($Job.id)/artifact" -Destination $path
    if ($response.MediaType -cne $MediaType -or $Job.bytes -le 0 -or
        ([IO.FileInfo]::new($path)).Length -ne $Job.bytes -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $Job.sha256) {
        throw "Artifact type, length or SHA-256 did not match job $($Job.id)."
    }
    return $response
}

function Assert-ContainerValidation([string] $SourcePath, [string] $Verdict, [string] $PrivateMarker) {
    $validationId = Submit-ContainerJob '/v1/validation-jobs?maximumAttempts=1' 'Validation' ([Guid]::NewGuid()) $SourcePath
    $status = Wait-ContainerJob $validationId
    $job = $status.Body
    $report = $job.validation
    $expectedState = if ($Verdict -ceq 'Valid') { 'Succeeded' } else { 'SucceededWithWarnings' }
    if ($job.state -cne $expectedState -or $job.attempt -ne 1 -or $job.error -or
        $report.status -cne $Verdict -or $report.format -cne 'Pdf' -or $report.kind -cne 'Pdf') {
        throw "Validation job $validationId did not produce the expected $Verdict PDF report."
    }
    $errors = @($report.findings | Where-Object { $_.severity -ceq 'Error' })
    if ($Verdict -ceq 'Valid') {
        if ($job.pageCount -ne 1 -or $report.pageCount -ne 1 -or $errors.Count -ne 0) {
            throw 'Validation did not read the one-page PDF page tree.'
        }
    } elseif ($report.pageCount -or 'PDF_INVALID' -cnotin $errors.code) {
        throw 'Validation did not classify the damaged PDF structure.'
    }

    $artifact = Read-ContainerJson (Receive-ContainerArtifact $job 'application/json' "validation-$Verdict.json")
    if ((ConvertTo-Json -InputObject $artifact.Body -Depth 8 -Compress) -cne
        (ConvertTo-Json -InputObject $report -Depth 8 -Compress)) {
        throw 'Published validation JSON differs from the typed job report.'
    }
    if ($status.Raw.Contains($PrivateMarker, [StringComparison]::Ordinal) -or
        $artifact.Raw.Contains($PrivateMarker, [StringComparison]::Ordinal)) {
        throw 'Document validation exposed part of its input.'
    }
}

[IO.File]::WriteAllBytes($inputPath, (New-ContainerWordFixture $searchText))
$pdfRoute = '/v1/render-jobs?format=Pdf&maximumAttempts=1'
$pdfKey = [Guid]::NewGuid()
$pdfId = Submit-ContainerJob $pdfRoute 'Pdf' $pdfKey $inputPath
$status = Wait-ContainerJob $pdfId
$pdf = $status.Body
if ($ExpectMissingFont) {
    if ($pdf.state -cne 'Failed' -or $pdf.attempt -ne 1 -or $pdf.error.code -cne 'FIXED_PAGE_FONTS_UNAVAILABLE' -or
        $pdf.error.retryable -ne $false -or $pdf.renderEnvironment -or $pdf.sha256 -or $pdf.bytes -or $pdf.deadLettered) {
        throw 'The empty-font service did not fail once with the expected fixed-page font diagnostic.'
    }
    $failure = Read-ContainerJson (Invoke-ContainerRequest -Route "/v1/jobs/$pdfId/artifact" -ExpectedStatus 409)
    if ($failure.Body.code -cne 'ARTIFACT_NOT_READY') { throw 'The failed job did not withhold its artifact.' }
    Write-Host 'Verified the Native AOT service reports the missing static font without publishing a PDF.'
    [pscustomobject]@{ PdfJobId = $pdfId; SearchText = $searchText; InputPath = $inputPath }
    return
}

$environment = $pdf.renderEnvironment
if ($pdf.state -cne 'Succeeded' -or $pdf.attempt -ne 1 -or $pdf.pageCount -ne 1 -or
    $environment.pageCount -ne 1 -or !$environment.fontManifestComplete -or
    $environment.runtimeIdentifier -cne 'linux-x64' -or !$environment.layoutVersion -or !$environment.rendererVersion -or
    $environment.layoutSha256 -cnotmatch '\A[0-9A-F]{64}\z' -or
    $environment.fontManifestSha256 -cnotmatch '\A[0-9A-F]{64}\z') {
    throw "Container PDF job $pdfId did not report a complete single-page Linux render. Diagnostic: $($pdf.error.code)"
}

$usedFonts = @($environment.fonts)
$explicitFonts = @($usedFonts | Where-Object { $_.requestedFamily -ceq 'Liberation Sans' })
$wrongFonts = @($usedFonts | Where-Object {
    $_.resolvedFamily -cne 'Liberation Sans' -or $_.fingerprint.sha256 -ine $FontSha256 -or $_.fingerprint.kind -ne 0
})
if ($explicitFonts.Count -lt 1 -or $wrongFonts.Count -ne 0 -or
    @($explicitFonts | Where-Object { $_.issues -ne 0 -or $_.missingCodePoints.Count -ne 0 }).Count -ne 0) {
    throw 'The PDF manifest did not resolve the explicitly requested face to the mounted font bytes.'
}
$wire = [Text.Json.JsonDocument]::Parse($status.Raw, [Text.Json.JsonDocumentOptions]::new())
try {
    $manifest = $wire.RootElement.GetProperty('renderEnvironment').GetProperty('fonts').GetRawText()
    $manifestHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($manifest)))
    if ($manifestHash -cne $environment.fontManifestSha256) { throw 'The recorded font manifest hash does not match its members.' }
} finally { $wire.Dispose() }

$settings = $environment.settings
$calculationTime = [DateTimeOffset]$settings.calculationTime
if (!$settings.calculationTime -or $calculationTime.Offset -ne [TimeSpan]::Zero -or $settings.timeZoneId -cnotin @('UTC', 'Etc/UTC')) {
    throw 'The service did not record the expected UTC calculation context.'
}
$pdfArtifact = Receive-ContainerArtifact $pdf 'application/pdf' 'service.pdf'
$pdfBytes = [IO.File]::ReadAllBytes($pdfArtifact.Path)
if ($pdfBytes.Length -lt 5 -or [Text.Encoding]::ASCII.GetString($pdfBytes, 0, 5) -cne '%PDF-') {
    throw 'The PDF worker did not publish a PDF file.'
}
if ((Submit-ContainerJob $pdfRoute 'Pdf' $pdfKey $inputPath) -ne $pdfId) {
    throw 'Submitting the same conversion again created a different job.'
}

$replayKey = [Guid]::NewGuid()
$replayRoute = "/v1/jobs/$pdfId/replay"
$replayId = Submit-ContainerJob $replayRoute 'Pdf' $replayKey
if ($replayId -eq $pdfId -or (Submit-ContainerJob $replayRoute 'Pdf' $replayKey) -ne $replayId) {
    throw 'PDF replay did not create one distinct replay job.'
}
$replay = (Wait-ContainerJob $replayId).Body
if ($replay.state -cne 'Succeeded' -or $replay.attempt -ne 1 -or $replay.pageCount -ne 1 -or
    [Guid]$replay.replayedFromJobId -ne $pdfId -or $replay.sha256 -cne $pdf.sha256 -or
    (ConvertTo-Json -InputObject $replay.renderEnvironment -Depth 8 -Compress) -cne
    (ConvertTo-Json -InputObject $environment -Depth 8 -Compress)) {
    throw "Replay job $replayId changed the recorded PDF environment, layout or bytes."
}
$null = Receive-ContainerArtifact $replay 'application/pdf' 'replay.pdf'
Write-Host 'Verified the container PDF, exact mounted font fingerprint and deterministic replay.'

$at = [Uri]::EscapeDataString($calculationTime.ToString('O', [Globalization.CultureInfo]::InvariantCulture))
$culture = [Uri]::EscapeDataString([string]$settings.cultureName)
$pngRoute = "/v1/render-jobs/png?page=1&dpi=96&crop=24,24,360,72&background=Transparent&at=$at&culture=$culture&maximumAttempts=1"
$pngId = Submit-ContainerJob $pngRoute 'Png' ([Guid]::NewGuid()) $inputPath
$png = (Wait-ContainerJob $pngId).Body
$image = $png.pngPage
if ($png.state -cne 'Succeeded' -or $png.attempt -ne 1 -or $image.pageNumber -ne 1 -or $image.dpi -ne 96 -or
    $image.pixelWidth -ne 480 -or $image.pixelHeight -ne 96 -or $image.background -ne 2 -or $image.colorSpace -cne 'sRGB' -or
    $image.region.x -ne 24 -or $image.region.y -ne 24 -or $image.region.width -ne 360 -or $image.region.height -ne 72) {
    throw "Container PNG job $pngId did not record the requested crop, resolution and color space."
}
$pngArtifact = Receive-ContainerArtifact $png 'image/png' 'service.png'
$pngBytes = [IO.File]::ReadAllBytes($pngArtifact.Path)
if ($pngBytes.Length -lt 45 -or [Convert]::ToHexString($pngBytes, 0, 8) -cne '89504E470D0A1A0A' -or
    [Text.Encoding]::ASCII.GetString($pngBytes, 12, 4) -cne 'IHDR' -or
    [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($pngBytes, 16)) -ne $image.pixelWidth -or
    [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($pngBytes, 20)) -ne $image.pixelHeight -or
    $pngBytes[24] -ne 8 -or $pngBytes[25] -ne 6) {
    throw 'The binary PNG header did not match the queued RGBA render.'
}
$pngEnvironment = $png.pngEnvironment
$pngFonts = @($pngEnvironment.fonts)
if (!$pngEnvironment.fontManifestComplete -or $pngEnvironment.pixelSha256 -cnotmatch '\A[0-9A-F]{64}\z' -or
    !$pngEnvironment.layoutVersion -or $pngEnvironment.settings.timeZoneId -cne 'UTC' -or
    !([DateTimeOffset]$pngEnvironment.settings.calculationTime).EqualsExact($calculationTime) -or
    $pngFonts.Count -eq 0 -or @($pngFonts | Where-Object { $_.fingerprint.sha256 -ine $FontSha256 }).Count -ne 0) {
    throw 'The PNG environment did not use the explicitly mounted font and fixed UTC calculation context.'
}
$pngReplayId = Submit-ContainerJob "/v1/jobs/$pngId/replay" 'Png' ([Guid]::NewGuid())
$pngReplayJob = (Wait-ContainerJob $pngReplayId).Body
if ($pngReplayId -eq $pngId -or $pngReplayJob.state -cne 'Succeeded' -or
    $pngReplayJob.replayedFromJobId -ne $png.id -or $pngReplayJob.sha256 -cne $png.sha256 -or
    $pngReplayJob.pngEnvironment.pixelSha256 -cne $pngEnvironment.pixelSha256) {
    throw 'Container PNG replay changed the rendered pixels or artifact.'
}
$null = Receive-ContainerArtifact $pngReplayJob 'image/png' 'replay.png'
Write-Host 'Verified the cropped PNG receipt, mounted font, pixel and artifact hashes, and deterministic replay.'

Assert-ContainerValidation $pdfArtifact.Path 'Valid' $searchText
$privateMarker = 'PrivateDamaged' + $TenantId.ToString('N')
$brokenPath = Join-Path $run 'malformed.pdf'
[IO.File]::WriteAllText($brokenPath, "%PDF-1.7$([char]10)$privateMarker", [Text.Encoding]::ASCII)
Assert-ContainerValidation $brokenPath 'Invalid' $privateMarker
Write-Host 'Verified typed validation of the generated PDF and a damaged PDF without disclosing either source.'

[pscustomobject]@{ PdfJobId = $pdfId; SearchText = $searchText; InputPath = $inputPath }
