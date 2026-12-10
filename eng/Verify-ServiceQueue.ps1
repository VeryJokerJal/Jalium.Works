[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ServerPath,
    [Parameter(Mandatory)][string]$WorkerPath,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $ServerPath).ProviderPath
$worker = (Resolve-Path -LiteralPath $WorkerPath).ProviderPath
$outputRoot = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$run = Join-Path $outputRoot ('service-queue-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$store = Join-Path $run 'store'
$keys = Join-Path $run 'principals.json'
$proofInput = [Text.Encoding]::UTF8.GetBytes('Conversion queue verification')
$child = $null

function Get-ProofDigest([byte[]]$Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))
}

function New-ProofPrincipal([guid]$Tenant) {
    $token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    @{
        Headers = @{ Authorization = 'Bearer ' + $token }
        Registration = @{
            tenantId = $Tenant
            subjectId = [guid]::NewGuid()
            tokenSha256 = Get-ProofDigest ([Text.Encoding]::UTF8.GetBytes($token))
        }
    }
}

function Stop-QueueService([Diagnostics.Process]$Process) {
    if (!$Process) { return }
    try {
        if (!$Process.HasExited) {
            try { $Process.Kill($true) } catch [InvalidOperationException] { if (!$Process.HasExited) { throw } }
        }
        if (!$Process.WaitForExit(5000)) { throw 'The isolated queue service did not stop.' }
    } finally { $Process.Dispose() }
}

function Start-QueueService([string]$Name, [string]$WorkerPath = $worker) {
    $launch = @{
        FilePath = $binary
        WorkingDirectory = Split-Path $binary
        ArgumentList = @('--urls', $origin)
        Environment = @{
            JALIUM_WORKS_SERVICE_KEYS = $keys
            JALIUM_WORKS_SERVICE_DATA = $store
            JALIUM_WORKS_WORKER = $WorkerPath
            JALIUM_WORKS_WORKERS = '1'
            Logging__LogLevel__Default = 'Warning'
        }
        RedirectStandardOutput = Join-Path $run "$Name.out"
        RedirectStandardError = Join-Path $run "$Name.err"
        PassThru = $true
    }
    if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
    if ([IO.Path]::GetExtension($binary) -ieq '.dll') {
        $launch.FilePath = 'dotnet'
        $launch.ArgumentList = ('"{0}" --urls {1}' -f $binary, $origin)
    }
    $process = Start-Process @launch
    try {
        $budget = [Diagnostics.Stopwatch]::StartNew()
        while (!$process.HasExited -and $budget.Elapsed.TotalSeconds -lt 12) {
            try {
                if ((Invoke-RestMethod "$origin/healthz" -TimeoutSec 1).status -ceq 'ready') { return $process }
            } catch { }
            Start-Sleep -Milliseconds 80
        }
        throw "The isolated queue service did not start ($Name)."
    } catch {
        Stop-QueueService $process
        throw
    }
}

function New-QueueFixture {
    param(
        [Parameter(Mandatory)]$Principal,
        [Parameter(Mandatory)][DateTimeOffset]$Time,
        [string]$State = 'Queued',
        [string]$Priority,
        [int]$Attempt = 0,
        [int]$MaximumAttempts = 0,
        [DateTimeOffset]$ReadyAt = [DateTimeOffset]::MinValue,
        [switch]$LegacyOutput
    )

    $id = [guid]::NewGuid()
    $tenant = $Principal.Registration.tenantId
    $folder = Join-Path $store "$($tenant.ToString('N'))/$($id.ToString('N'))"
    [void][IO.Directory]::CreateDirectory($folder)
    [IO.File]::WriteAllBytes((Join-Path $folder 'input.txt'), $proofInput)
    $status = @{
        id = $id; state = $State; format = 'Pdf'; createdAt = $Time.ToString('O')
        updatedAt = $Time.ToString('O'); attempt = $Attempt; stage = 'queue proof fixture'
    }
    # DocumentFormat is numeric in the on-disk job record.
    $format = 7
    if ($Priority) { $status.priority = $Priority }
    if ($MaximumAttempts) { $status.maximumAttempts = $MaximumAttempts }
    if ($ReadyAt -ne [DateTimeOffset]::MinValue) {
        $status.nextAttemptAt = $ReadyAt.ToString('O')
        $status.lastAttemptError = @{
            code = 'WORKER_INTERRUPTED'; severity = 2; location = 'worker'; retryable = $true
            traceId = ''; message = 'Fixture interruption'; suggestedAction = ''
        }
    }
    if ($LegacyOutput) {
        $format = 1
        $status.format = 'Text'
        $status.sha256 = Get-ProofDigest $proofInput
        $status.bytes = $proofInput.Length
        [IO.File]::WriteAllBytes((Join-Path $folder 'result.txt'), $proofInput)
    }
    $path = Join-Path $folder 'job.json'
    $record = @{
        status = $status; tenantId = $tenant; subjectId = $Principal.Registration.subjectId
        key = [guid]::NewGuid(); digest = Get-ProofDigest $proofInput; inputExtension = '.txt'; outputFormat = $format; allowLoss = $false
    }
    $record | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $path -Encoding utf8NoBOM
    @{ Id = $id; Folder = $folder; Record = $path; Principal = $Principal }
}

function Invoke-QueueRequest {
    param(
        [string]$Path,
        $Principal,
        [string]$Method = 'Get',
        [int]$Expected = 200,
        [string]$Code,
        [guid]$Key = [guid]::Empty,
        [string]$Filename,
        [byte[]]$Payload
    )

    $headers = $Principal.Headers.Clone()
    if ($Key -ne [guid]::Empty) { $headers['Idempotency-Key'] = $Key.ToString('D') }
    $request = @{
        Uri = "$origin$Path"; Method = $Method; Headers = $headers; TimeoutSec = 5; SkipHttpErrorCheck = $true
    }
    if ($Filename) {
        $headers['X-Works-Filename'] = [Uri]::EscapeDataString($Filename)
        $request.ContentType = 'application/octet-stream'
        $request.Body = $Payload
    }
    $response = Invoke-WebRequest @request
    if ([int]$response.StatusCode -ne $Expected) {
        throw "$Method $Path returned HTTP $($response.StatusCode), expected $Expected. $($response.Content)"
    }
    if ($Code -and ($response.Content | ConvertFrom-Json).code -cne $Code) {
        throw "$Method $Path did not return $Code. $($response.Content)"
    }
    $response
}

function Read-QueueStatus($Job) {
    (Invoke-QueueRequest "/v1/jobs/$($Job.Id)" $Job.Principal).Content | ConvertFrom-Json
}

function Wait-QueueTerminal($Job) {
    $budget = [Diagnostics.Stopwatch]::StartNew()
    do {
        $status = Read-QueueStatus $Job
        if ($status.state -notin @('Queued', 'Running', 'CancelRequested')) { return $status }
        Start-Sleep -Milliseconds 100
    } while ($budget.Elapsed.TotalSeconds -lt 26)
    throw "Job $($Job.Id) did not finish: $($status | ConvertTo-Json -Depth 8 -Compress)"
}

function Assert-QueueSuccess($Job, $Status, [int]$Attempt) {
    if ($Status.state -cne 'Succeeded' -or $Status.attempt -ne $Attempt -or $Status.pageCount -ne 1 -or
        $Status.nextAttemptAt -or $Status.deadLettered) {
        throw "Job $($Job.Id) did not succeed on attempt $Attempt. $($Status | ConvertTo-Json -Depth 8 -Compress)"
    }
    $published = Join-Path $Job.Folder "result-$Attempt.pdf"
    if (!(Test-Path -LiteralPath $published -PathType Leaf) -or
        (Get-FileHash -LiteralPath $published -Algorithm SHA256).Hash -cne $Status.sha256) {
        throw "Job $($Job.Id) did not publish the successful attempt's result."
    }
    $download = Join-Path $run "$($Job.Id).pdf"
    Invoke-WebRequest "$origin/v1/jobs/$($Job.Id)/artifact" -Headers $Job.Principal.Headers -TimeoutSec 5 -OutFile $download
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -cne $Status.sha256 -or
        ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($download)).StartsWith('%PDF-', [StringComparison]::Ordinal)) {
        throw "Job $($Job.Id) served the wrong artifact."
    }
}

function New-TwoPageWordInput {
    $parts = @{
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
        'word/document.xml' = @'
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
  <w:body>
    <w:p><w:r><w:rPr><w:color w:val="0000FF"/><w:sz w:val="56"/></w:rPr><w:t>First page</w:t></w:r></w:p>
    <w:p><w:pPr><w:pageBreakBefore/></w:pPr><w:r><w:rPr><w:color w:val="FF0000"/><w:sz w:val="56"/></w:rPr><w:t>Second page</w:t></w:r></w:p>
    <w:sectPr><w:pgSz w:w="7200" w:h="5760"/><w:pgMar w:top="480" w:right="480" w:bottom="480" w:left="480" w:header="0" w:footer="0" w:gutter="0"/></w:sectPr>
  </w:body>
</w:document>
'@
    }
    $buffer = [IO.MemoryStream]::new()
    try {
        $archive = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($name in $parts.Keys) {
                $stream = $archive.CreateEntry($name).Open()
                try {
                    $data = [Text.Encoding]::UTF8.GetBytes($parts[$name])
                    $stream.Write($data, 0, $data.Length)
                }
                finally { $stream.Dispose() }
            }
        } finally { $archive.Dispose() }
        return ,$buffer.ToArray()
    } finally { $buffer.Dispose() }
}

function Read-QueuePngInt([byte[]]$Bytes, [int]$Offset) {
    [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($Bytes, $Offset))
}

function Get-QueueJobFolder($Job) {
    Join-Path $store "$($Job.Principal.Registration.tenantId.ToString('N'))/$(([guid]$Job.Id).ToString('N'))"
}

function Get-QueuePngPixelDigest([byte[]]$File, [int]$Width, [int]$Height) {
    $compressed = [IO.MemoryStream]::new()
    try {
        $declaredSrgb = $false
        $ended = $false
        for ($offset = 33; $offset + 12 -le $File.Length;) {
            $length = Read-QueuePngInt $File $offset
            if ($length -lt 0 -or $length -gt ($File.Length - $offset - 12)) { throw 'Malformed PNG chunk.' }
            $type = [Text.Encoding]::ASCII.GetString($File, $offset + 4, 4)
            if ($type -ceq 'sRGB' -and $length -eq 1 -and $compressed.Length -eq 0) { $declaredSrgb = $true }
            if ($type -ceq 'IDAT') { $compressed.Write($File, $offset + 8, $length) }
            $offset += 12 + $length
            if ($type -ceq 'IEND') {
                $ended = $length -eq 0 -and $offset -eq $File.Length
                break
            }
        }
        if (!$declaredSrgb -or !$ended -or $compressed.Length -eq 0) { throw 'The PNG is missing complete sRGB image data.' }
        $compressed.Position = 0
        $inflated = [IO.Compression.ZLibStream]::new($compressed, [IO.Compression.CompressionMode]::Decompress, $true)
        $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
        try {
            $row = [byte[]]::new(1 + $Width * 4)
            for ($y = 0; $y -lt $Height; $y++) {
                $inflated.ReadExactly($row, 0, $row.Length)
                if ($row[0] -ne 0) { throw 'The PNG does not use the expected unfiltered scanlines.' }
                $hash.AppendData($row, 1, $row.Length - 1)
            }
            if ($inflated.ReadByte() -ne -1) { throw 'The PNG contains scanlines beyond its declared height.' }
            [Convert]::ToHexString($hash.GetHashAndReset())
        } finally {
            $hash.Dispose()
            $inflated.Dispose()
        }
    } finally { $compressed.Dispose() }
}

function Assert-QueuePngArtifact($Job, $Status, [int]$Page, [DateTimeOffset]$ExpectedTime, [switch]$Legacy) {
    $image = $Status.pngPage
    if ($Status.state -cne 'Succeeded' -or $Status.format -cne 'Png' -or $Status.attempt -ne 1 -or
        $image.pageNumber -ne $Page -or $image.dpi -ne 72 -or $image.pixelWidth -ne 240 -or $image.pixelHeight -ne 92 -or
        $image.colorSpace -cne 'sRGB' -or $image.background -ne 2 -or $image.region.x -ne 12 -or $image.region.y -ne 12 -or
        $image.region.width -ne 240 -or $image.region.height -ne 92) {
        throw "Wrong page PNG receipt. $($Status | ConvertTo-Json -Depth 8 -Compress)"
    }
    $path = Join-Path $run "$($Job.Id).png"
    $response = Invoke-WebRequest "$origin/v1/jobs/$($Job.Id)/artifact" -Headers $Job.Principal.Headers -TimeoutSec 5 -OutFile $path -PassThru
    $file = [IO.File]::ReadAllBytes($path)
    $attemptPath = Join-Path (Get-QueueJobFolder $Job) 'result-1.png'
    if (@($response.Headers['Content-Type'])[0] -cne 'image/png' -or $file.Length -ne $Status.bytes -or
        (Get-ProofDigest $file) -cne $Status.sha256 -or
        (Get-FileHash -LiteralPath $attemptPath -Algorithm SHA256).Hash -cne $Status.sha256) {
        throw 'Status, stored attempt and downloaded PNG did not match.'
    }
    if ($file.Length -lt 45 -or [Convert]::ToHexString($file, 0, 8) -cne '89504E470D0A1A0A' -or
        (Read-QueuePngInt $file 8) -ne 13 -or [Text.Encoding]::ASCII.GetString($file, 12, 4) -cne 'IHDR' -or
        (Read-QueuePngInt $file 16) -ne $image.pixelWidth -or (Read-QueuePngInt $file 20) -ne $image.pixelHeight -or
        $file[24] -ne 8 -or $file[25] -ne 6 -or $file[26] -ne 0 -or $file[27] -ne 0 -or $file[28] -ne 0) {
        throw 'PNG signature, dimensions or RGBA header did not match the requested image.'
    }
    $pixelHash = Get-QueuePngPixelDigest $file $image.pixelWidth $image.pixelHeight
    $environment = $Status.pngEnvironment
    if ($Legacy) {
        if ($null -ne $environment) { throw 'The older PNG record acquired environment evidence it never collected.' }
        return
    }
    $runtime = if ($IsWindows) { 'win-x64' } else { 'linux-x64' }
    if (!$environment.layoutVersion -or !$environment.rendererVersion -or $environment.runtimeIdentifier -cne $runtime -or
        $environment.pageWidth -ne 360 -or $environment.pageHeight -ne 288 -or
        !$environment.fontManifestComplete -or $environment.fontManifestSha256 -cnotmatch '^[0-9A-F]{64}$' -or
        $environment.pixelSha256 -cne $pixelHash -or
        $environment.settings.cultureName -cne 'en-US' -or $environment.settings.timeZoneId -cne 'UTC' -or
        [DateTimeOffset]$environment.settings.calculationTime -ne $ExpectedTime) {
        throw "Wrong PNG rendering environment. $($environment | ConvertTo-Json -Depth 8 -Compress)"
    }
    $fonts = @($environment.fonts)
    if (!$fonts.Count -or @($fonts | Where-Object {
        !$_.resolvedFamily -or $_.fingerprint.sha256 -cnotmatch '^[0-9A-F]{64}$' -or $_.missingCodePoints.Count -ne 0
    }).Count) {
        throw 'The environment did not identify all fonts used to render the Latin text.'
    }
}

function Assert-QueuePngReplay($Original, $Replayed) {
    if ($Replayed.id -eq $Original.id -or $Replayed.replayedFromJobId -ne $Original.id -or
        $Replayed.sha256 -cne $Original.sha256 -or $Replayed.priority -cne $Original.priority -or
        $Replayed.maximumAttempts -ne $Original.maximumAttempts -or
        (ConvertTo-Json -InputObject $Replayed.pngOptions -Depth 6 -Compress) -cne
        (ConvertTo-Json -InputObject $Original.pngOptions -Depth 6 -Compress) -or
        (ConvertTo-Json -InputObject $Replayed.pngEnvironment -Depth 8 -Compress) -cne
        (ConvertTo-Json -InputObject $Original.pngEnvironment -Depth 8 -Compress)) {
        throw 'The PNG replay changed the original request, measured environment or encoded bytes.'
    }
}

function Initialize-PngReplayCompatibility($Png) {
    $legacyPath = Join-Path (Get-QueueJobFolder $Png.LegacyJob) 'job.json'
    $legacy = [Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($legacyPath))
    if (!$legacy['status'].AsObject().Remove('pngEnvironment')) { throw 'The legacy fixture had no environment to remove.' }
    [IO.File]::WriteAllText($legacyPath, $legacy.ToJsonString())

    $replayFolder = Get-QueueJobFolder $Png.ReplayJob
    $record = [Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText((Join-Path $replayFolder 'job.json')))
    $status = $record['status'].AsObject()
    $job = @{ Id = [guid]::NewGuid(); Principal = $Png.Job.Principal }
    $status['id'] = [Text.Json.Nodes.JsonValue]::Create($job.Id.ToString('D'))
    $status['state'] = [Text.Json.Nodes.JsonValue]::Create('Queued')
    $status['attempt'] = [Text.Json.Nodes.JsonValue]::Create(0)
    $status['stage'] = [Text.Json.Nodes.JsonValue]::Create('PNG mismatch fixture')
    $record['key'] = [Text.Json.Nodes.JsonValue]::Create([guid]::NewGuid().ToString('D'))
    [void]$record.AsObject().Remove('publishedAttempt')
    foreach ($name in 'pngEnvironment', 'pngPage', 'sha256', 'bytes', 'pageCount') { [void]$status.Remove($name) }
    $originalPixelHash = $record['pngReplay']['environment']['pixelSha256'].GetValue[string]()
    $changed = if ($originalPixelHash.StartsWith('0')) { '1' } else { '0' }
    $record['pngReplay']['environment']['pixelSha256'] = [Text.Json.Nodes.JsonValue]::Create($changed + $originalPixelHash.Substring(1))
    $folder = Get-QueueJobFolder $job
    [void][IO.Directory]::CreateDirectory($folder)
    [IO.File]::Copy((Join-Path $replayFolder 'input.docx'), (Join-Path $folder 'input.docx'))
    [IO.File]::WriteAllText((Join-Path $folder 'job.json'), $record.ToJsonString())
    $job
}

function Test-QueuePng($Owner, $Foreign) {
    $route = '/v1/render-jobs/png'
    $key = [guid]::NewGuid()
    $request = @{
        Principal = $Owner; Method = 'Post'; Key = $key
        Filename = 'two-pages.docx'; Payload = New-TwoPageWordInput
    }
    foreach ($invalid in 'page=0', 'page=1001', 'dpi=NaN', 'dpi=601', 'crop=12,12,0,92', 'crop=12,12,240',
        'background=2', 'at=2026-01-01', 'culture=%21', 'page=1&page=2', 'unknown=true') {
        $null = Invoke-QueueRequest "$($route)?$invalid" @request -Expected 400 -Code 'INVALID_ARGUMENT'
    }
    $options = 'dpi=72&crop=12,12,240,92&background=Transparent&culture=en-US&priority=High&maximumAttempts=2'
    $secondPath = "$($route)?page=2&$options"
    $second = (Invoke-QueueRequest $secondPath @request -Expected 202).Content | ConvertFrom-Json
    if ($second.format -cne 'Png' -or $second.priority -cne 'High' -or $second.maximumAttempts -ne 2 -or
        $second.pngOptions.pageNumber -ne 2 -or $second.pngOptions.dpi -ne 72 -or
        $second.pngOptions.background -ne 2 -or $second.pngOptions.cultureName -cne 'en-US' -or
        $second.pngOptions.calculationTime -or $second.pngOptions.clip.width -ne 240) {
        throw 'The queued PNG did not retain its normalized request and scheduling settings.'
    }
    $equivalent = "$($route)?priority=high&maximumAttempts=2&culture=en-US&background=transparent&crop=12.0,12,240,92&dpi=72.0&page=02"
    $repeat = (Invoke-QueueRequest $equivalent @request -Expected 202).Content | ConvertFrom-Json
    if ($repeat.id -ne $second.id) { throw 'Equivalent PNG requests did not share one job.' }
    foreach ($conflict in "$($route)?page=1&$options", ($secondPath.Replace('240,92', '241,92')),
        '/v1/render-jobs?format=Pdf&priority=High&maximumAttempts=2') {
        $null = Invoke-QueueRequest $conflict @request -Expected 409 -Code 'IDEMPOTENCY_CONFLICT'
    }

    $job = @{ Id = $second.id; Principal = $Owner }
    $jobPath = "/v1/jobs/$($job.Id)"
    $null = Invoke-QueueRequest $jobPath $Foreign -Expected 404 -Code 'JOB_NOT_FOUND'
    $null = Invoke-QueueRequest "$jobPath/artifact" $Foreign -Expected 404 -Code 'JOB_NOT_FOUND'
    $finished = Wait-QueueTerminal $job
    $effectiveTime = [DateTimeOffset]$second.createdAt
    Assert-QueuePngArtifact $job $finished 2 $effectiveTime

    $replayRequest = @{ Principal = $Owner; Method = 'Post'; Expected = 202; Key = [guid]::NewGuid() }
    $replayPath = "$jobPath/replay"
    $null = Invoke-QueueRequest $replayPath $Foreign -Method Post -Expected 404 -Code 'JOB_NOT_FOUND' -Key $replayRequest.Key
    $queuedReplay = (Invoke-QueueRequest $replayPath @replayRequest).Content | ConvertFrom-Json
    $sameReplay = (Invoke-QueueRequest $replayPath @replayRequest).Content | ConvertFrom-Json
    if ($queuedReplay.id -ne $sameReplay.id) { throw 'An idempotent PNG replay created multiple jobs.' }
    $replayJob = @{ Id = $queuedReplay.id; Principal = $Owner }
    $renderedReplay = Wait-QueueTerminal $replayJob
    Assert-QueuePngArtifact $replayJob $renderedReplay 2 $effectiveTime
    Assert-QueuePngReplay $finished $renderedReplay

    $request.Key = [guid]::NewGuid()
    $first = (Invoke-QueueRequest "$($route)?page=1&$options" @request -Expected 202).Content | ConvertFrom-Json
    $firstJob = @{ Id = $first.id; Principal = $Owner }
    $firstImage = Wait-QueueTerminal $firstJob
    Assert-QueuePngArtifact $firstJob $firstImage 1 ([DateTimeOffset]$first.createdAt)
    if ($firstImage.sha256 -ceq $finished.sha256 -or $firstImage.pngEnvironment.pixelSha256 -ceq $finished.pngEnvironment.pixelSha256) {
        throw 'Different pages produced the same image.'
    }

    $request.Key = [guid]::NewGuid()
    $outside = (Invoke-QueueRequest "$($route)?page=3&$options" @request -Expected 202).Content | ConvertFrom-Json
    $failed = Wait-QueueTerminal @{ Id = $outside.id; Principal = $Owner }
    if ($failed.state -cne 'Failed' -or $failed.attempt -ne 1 -or $failed.pngPage -or $failed.nextAttemptAt -or
        $failed.error.code -cne 'WORKER_INPUT_FAILED') {
        throw "Out-of-range source page did not fail once without publishing a PNG. $($failed | ConvertTo-Json -Depth 8 -Compress)"
    }
    $null = Invoke-QueueRequest "/v1/jobs/$($outside.id)/artifact" $Owner -Expected 409 -Code 'ARTIFACT_NOT_READY'
    @{
        Job = $job; Original = $finished; EffectiveTime = $effectiveTime; Request = $secondPath; Key = $key; Input = $request.Payload
        ReplayJob = $replayJob; ReplayPath = $replayPath; ReplayRequest = $replayRequest; LegacyJob = $firstJob; LegacyHash = $firstImage.sha256
    }
}

function Assert-QueueValidationArtifact {
    param(
        $Job,
        $Status,
        [string]$Verdict,
        [string]$Format,
        [string]$Kind,
        [int]$PageCount,
        [string]$Finding,
        [string]$PrivateMarker
    )

    $validation = $Status.validation
    if ($Status.state -cnotin @('Succeeded', 'SucceededWithWarnings') -or $Status.format -cne 'Validation' -or
        $Status.attempt -ne 1 -or $Status.error -or $Status.nextAttemptAt -or $Status.deadLettered -or
        $validation.status -cne $Verdict -or ($Format -and $validation.format -cne $Format) -or
        ($Kind -and $validation.kind -cne $Kind) -or ($PageCount -gt 0 -and $validation.pageCount -ne $PageCount)) {
        throw "Wrong queued validation result. $($Status | ConvertTo-Json -Depth 8 -Compress)"
    }
    if ($Finding -and @($validation.findings | Where-Object { $_.severity -ceq 'Error' }).code -cnotcontains $Finding) {
        throw "The validation report did not explain $Verdict with $Finding."
    }
    if ($Verdict -ceq 'Valid' -and @($validation.findings | Where-Object { $_.severity -ceq 'Error' }).Count) {
        throw 'A valid document has error findings.'
    }

    $path = Join-Path $run "$($Job.Id).json"
    $response = Invoke-WebRequest "$origin/v1/jobs/$($Job.Id)/artifact" -Headers $Job.Principal.Headers -TimeoutSec 5 -OutFile $path -PassThru
    $file = [IO.File]::ReadAllBytes($path)
    $attemptPath = Join-Path $store "$($Job.Principal.Registration.tenantId.ToString('N'))/$(([guid]$Job.Id).ToString('N'))/result-1.json"
    $contentType = [string](@($response.Headers['Content-Type'])[0])
    if ($contentType.Split(';')[0].Trim() -cne 'application/json' -or $file.Length -ne $Status.bytes -or
        (Get-ProofDigest $file) -cne $Status.sha256 -or
        (Get-FileHash -LiteralPath $attemptPath -Algorithm SHA256).Hash -cne $Status.sha256) {
        throw 'Status, stored attempt and downloaded validation report did not match.'
    }
    $body = [Text.Encoding]::UTF8.GetString($file)
    $report = $body | ConvertFrom-Json
    foreach ($property in 'status', 'format', 'kind', 'pageCount') {
        if ($report.$property -cne $validation.$property) {
            throw "The validation artifact and status disagree on $property."
        }
    }
    $artifactFindings = ConvertTo-Json -InputObject @($report.findings) -Depth 5 -Compress
    $statusFindings = ConvertTo-Json -InputObject @($validation.findings) -Depth 5 -Compress
    if ($artifactFindings -cne $statusFindings) { throw 'Validation findings changed between status and artifact.' }
    if ($PrivateMarker -and ($body.Contains($PrivateMarker, [StringComparison]::Ordinal) -or
        ($Status | ConvertTo-Json -Depth 8 -Compress).Contains($PrivateMarker, [StringComparison]::Ordinal))) {
        throw 'Validation returned part of the uploaded payload.'
    }
}

function Test-QueuedDocumentValidation($Owner, $Sibling, $Foreign, [byte[]]$Pdf) {
    $route = '/v1/validation-jobs'
    $query = "$($route)?priority=High&maximumAttempts=2"
    $request = @{
        Principal = $Owner; Method = 'Post'; Key = [guid]::NewGuid()
        Filename = 'two-pages.docx'; Payload = New-TwoPageWordInput
    }
    foreach ($badQuery in 'priority=8', 'maximumAttempts=0', 'priority=High&priority=Low', 'format=Pdf') {
        $null = Invoke-QueueRequest "$($route)?$badQuery" @request -Expected 400 -Code 'INVALID_ARGUMENT'
    }
    $response = Invoke-QueueRequest $query @request -Expected 202
    $accepted = $response.Content | ConvertFrom-Json
    if ($accepted.format -cne 'Validation' -or $accepted.state -cne 'Queued' -or $accepted.validation -or
        $accepted.priority -cne 'High' -or $accepted.maximumAttempts -ne 2 -or
        @($response.Headers['Location'])[0] -cne "/v1/jobs/$($accepted.id)") {
        throw 'The service did not accept a scheduled document validation job.'
    }
    $same = (Invoke-QueueRequest "$($route)?maximumAttempts=2&priority=high" @request -Expected 202).Content | ConvertFrom-Json
    if ($same.id -ne $accepted.id) { throw 'Equivalent validation requests produced multiple jobs.' }
    $null = Invoke-QueueRequest '/v1/render-jobs?format=Pdf&priority=High&maximumAttempts=2' @request -Expected 409 -Code 'IDEMPOTENCY_CONFLICT'
    $changed = $request.Clone()
    $changed.Payload = $Pdf
    $null = Invoke-QueueRequest $query @changed -Expected 409 -Code 'IDEMPOTENCY_CONFLICT'

    $job = @{ Id = $accepted.id; Principal = $Owner }
    foreach ($principal in $Sibling, $Foreign) {
        $null = Invoke-QueueRequest "/v1/jobs/$($job.Id)" $principal -Expected 404 -Code 'JOB_NOT_FOUND'
        $null = Invoke-QueueRequest "/v1/jobs/$($job.Id)/artifact" $principal -Expected 404 -Code 'JOB_NOT_FOUND'
    }
    $result = Wait-QueueTerminal $job
    Assert-QueueValidationArtifact -Job $job -Status $result -Verdict Valid -Format Docx -Kind Text

    $marker = 'PRIVATE-QUEUED-VALIDATION-PAYLOAD'
    $cases = @(
        @{ Name = 'proper.pdf'; Payload = $Pdf; Verdict = 'Valid'; Format = 'Pdf'; Kind = 'Pdf'; PageCount = 1 },
        @{ Name = 'header-only.pdf'; Payload = [Text.Encoding]::ASCII.GetBytes("%PDF-1.7$([char]10)$marker")
            Verdict = 'Invalid'; Format = 'Pdf'; Kind = 'Pdf'; Finding = 'PDF_INVALID'; PrivateMarker = $marker },
        @{ Name = 'broken.docx'; Payload = [byte[]](@(0x50, 0x4b, 3, 4) + [Text.Encoding]::ASCII.GetBytes($marker))
            Verdict = 'Invalid'; Format = 'Docx'; Finding = 'DOCUMENT_INVALID'; PrivateMarker = $marker },
        @{ Name = 'unknown.bin'; Payload = [Text.Encoding]::ASCII.GetBytes($marker)
            Verdict = 'Unsupported'; Finding = 'DOCUMENT_UNSUPPORTED'; PrivateMarker = $marker }
    )
    foreach ($case in $cases) {
        $submitted = (Invoke-QueueRequest $route $Owner -Method Post -Expected 202 -Key ([guid]::NewGuid()) -Filename $case.Name -Payload $case.Payload).Content |
            ConvertFrom-Json
        $one = @{ Id = $submitted.id; Principal = $Owner }
        $checks = $case.Clone()
        $checks.Remove('Name')
        $checks.Remove('Payload')
        Assert-QueueValidationArtifact -Job $one -Status (Wait-QueueTerminal $one) @checks
    }
    @{ Job = $job; Query = $query; Request = $request; Sha256 = $result.sha256 }
}

try {
    $owner = New-ProofPrincipal ([guid]::NewGuid())
    $neighbor = New-ProofPrincipal $owner.Registration.tenantId
    $foreign = New-ProofPrincipal ([guid]::NewGuid())
    @($owner.Registration, $neighbor.Registration, $foreign.Registration) |
        ConvertTo-Json | Set-Content -LiteralPath $keys -Encoding utf8NoBOM

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    } finally { $listener.Stop() }

    $now = [DateTimeOffset]::UtcNow
    $legacy = New-QueueFixture -Principal $owner -Time ($now.AddSeconds(-1)) -State Succeeded -Attempt 1 -LegacyOutput
    $agedLow = New-QueueFixture -Principal $owner -Time ($now.AddSeconds(-32)) -Priority Low
    $low = New-QueueFixture -Principal $owner -Time ($now.AddMilliseconds(-750)) -Priority Low
    $normal = New-QueueFixture -Principal $owner -Time ($now.AddMilliseconds(-600))
    $firstHigh = New-QueueFixture -Principal $owner -Time ($now.AddMilliseconds(-450)) -Priority High
    $secondHigh = New-QueueFixture -Principal $owner -Time ($now.AddMilliseconds(-300)) -Priority High
    $foreignHigh = New-QueueFixture -Principal $foreign -Time ($now.AddMilliseconds(-150)) -Priority High
    $neighborHigh = New-QueueFixture -Principal $neighbor -Time ($now.AddMilliseconds(-50)) -Priority High
    $child = Start-QueueService 'priority'
    $legacyStatus = Read-QueueStatus $legacy
    if ($legacyStatus.state -cne 'Succeeded' -or $legacyStatus.priority -cne 'Normal' -or $legacyStatus.maximumAttempts -ne 3) {
        throw 'An older terminal queue record did not receive scheduling defaults.'
    }
    $legacyDownload = Join-Path $run 'legacy.txt'
    Invoke-WebRequest "$origin/v1/jobs/$($legacy.Id)/artifact" -Headers $owner.Headers -TimeoutSec 5 -OutFile $legacyDownload
    if ((Get-FileHash -LiteralPath $legacyDownload -Algorithm SHA256).Hash -cne (Get-ProofDigest $proofInput)) {
        throw 'The historical result.txt artifact could not be read.'
    }
    $ordered = @($agedLow, $foreignHigh, $neighborHigh, $firstHigh, $secondHigh, $normal, $low)
    $previous = [DateTimeOffset]::MinValue
    foreach ($item in $ordered) {
        $status = Wait-QueueTerminal $item
        Assert-QueueSuccess $item $status 1
        if ([DateTimeOffset]$status.updatedAt -le $previous) {
            throw "Wrong priority aging, FIFO, tenant or member rotation when dispatching $($item.Id)."
        }
        $previous = [DateTimeOffset]$status.updatedAt
    }
    $png = Test-QueuePng $owner $foreign
    $validPdf = [IO.File]::ReadAllBytes((Join-Path $run "$($normal.Id).pdf"))
    $validated = Test-QueuedDocumentValidation $owner $neighbor $foreign $validPdf
    $process = $child
    $child = $null
    Stop-QueueService $process

    $now = [DateTimeOffset]::UtcNow
    $due = $now.AddSeconds(12)
    $delayed = New-QueueFixture -Principal $owner -Time $now -Attempt 1 -MaximumAttempts 2 -ReadyAt $due
    $interrupted = New-QueueFixture -Principal $owner -Time $now -State Running -Attempt 4 -MaximumAttempts 5
    $exhausted = New-QueueFixture -Principal $owner -Time $now -State Running -Attempt 2 -MaximumAttempts 2 -Priority High
    $cancelled = New-QueueFixture -Principal $owner -Time $now -Attempt 1 -MaximumAttempts 3 -ReadyAt ($now.AddMinutes(1))
    # An interrupted worker may have moved its file before the job record was committed.
    $orphan = Join-Path $interrupted.Folder 'result-4.pdf'
    [IO.File]::WriteAllBytes($orphan, $proofInput)
    $atomicStage = Join-Path $interrupted.Folder ('.jalium-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::WriteAllBytes($atomicStage, $proofInput)
    $child = Start-QueueService 'recover'
    $deferred = Read-QueueStatus $interrupted
    if ($deferred.state -cne 'Queued' -or $deferred.attempt -ne 4 -or
        !$deferred.nextAttemptAt -or $deferred.lastAttemptError.code -cne 'WORKER_INTERRUPTED' -or
        ([DateTimeOffset]$deferred.nextAttemptAt - [DateTimeOffset]$deferred.updatedAt).TotalSeconds -ne 8) {
        throw "The interrupted attempt did not become a delayed retry. $($deferred | ConvertTo-Json -Depth 8 -Compress)"
    }
    $saved = (Get-Content -LiteralPath $interrupted.Record -Raw | ConvertFrom-Json).status
    if ([DateTimeOffset]$saved.nextAttemptAt -ne [DateTimeOffset]$deferred.nextAttemptAt -or
        $saved.lastAttemptError.code -cne 'WORKER_INTERRUPTED') {
        throw 'The recovered delay or diagnostic was not persisted.'
    }
    $null = Invoke-QueueRequest "/v1/jobs/$($interrupted.Id)/artifact" $owner -Expected 409 -Code 'ARTIFACT_NOT_READY'
    if ((Test-Path -LiteralPath $orphan) -or (Test-Path -LiteralPath $atomicStage)) {
        throw 'Startup kept an orphaned attempt or atomic worker staging file.'
    }
    $delayedStatus = Read-QueueStatus $delayed
    if ($delayedStatus.state -cne 'Queued' -or $delayedStatus.attempt -ne 1 -or [DateTimeOffset]$delayedStatus.nextAttemptAt -ne $due) {
        throw 'Startup spent a retry before its persisted deadline.'
    }
    $cancelStatus = (Invoke-QueueRequest "/v1/jobs/$($cancelled.Id)" $owner -Method Delete).Content | ConvertFrom-Json
    if ($cancelStatus.state -cne 'Cancelled' -or $cancelStatus.attempt -ne 1 -or $cancelStatus.nextAttemptAt) {
        throw 'Cancelling a delayed retry did not clear its schedule.'
    }
    $process = $child
    $child = $null
    Stop-QueueService $process

    $pngMismatch = Initialize-PngReplayCompatibility $png
    $child = Start-QueueService 'restart'
    $delayedStatus = Read-QueueStatus $delayed
    if ($delayedStatus.state -cne 'Queued' -or [DateTimeOffset]$delayedStatus.nextAttemptAt -ne $due -or $delayedStatus.attempt -ne 1) {
        throw 'A service restart did not preserve the delayed retry deadline and attempt count.'
    }
    if ((Read-QueueStatus $cancelled).state -cne 'Cancelled') { throw 'Restart reopened a cancelled job.' }
    $terminal = Read-QueueStatus $exhausted
    if ($terminal.state -cne 'Failed' -or !$terminal.deadLettered -or $terminal.attempt -ne 2 -or
        $terminal.nextAttemptAt -or $terminal.lastAttemptError.code -cne 'WORKER_INTERRUPTED') {
        throw 'An interrupted job at the attempt budget did not enter the failed queue.'
    }
    $retryPath = "/v1/jobs/$($exhausted.Id)/retry"
    $retryKey = [guid]::NewGuid()
    $null = Invoke-QueueRequest "/v1/jobs/$($exhausted.Id)" $neighbor -Expected 404 -Code 'JOB_NOT_FOUND'
    $null = Invoke-QueueRequest $retryPath $neighbor -Method Post -Expected 404 -Code 'JOB_NOT_FOUND' -Key $retryKey
    $null = Invoke-QueueRequest $retryPath $foreign -Method Post -Expected 404 -Code 'JOB_NOT_FOUND' -Key $retryKey
    $retry = (Invoke-QueueRequest $retryPath $owner -Method Post -Expected 202 -Key $retryKey).Content | ConvertFrom-Json
    if ($retry.id -eq $exhausted.Id -or $retry.retriedFromJobId -ne $exhausted.Id -or $retry.attempt -ne 0 -or
        $retry.state -cne 'Queued' -or $retry.priority -cne 'High' -or $retry.maximumAttempts -ne 2) {
        throw 'The deliberate retry did not create a fresh job with the original schedule limits and provenance.'
    }
    $retryAgain = (Invoke-QueueRequest $retryPath $owner -Method Post -Expected 202 -Key $retryKey).Content | ConvertFrom-Json
    if ($retryAgain.id -ne $retry.id -or !(Read-QueueStatus $exhausted).deadLettered) {
        throw 'Idempotent retry changed the original job or created a duplicate.'
    }
    $retryId = [guid]$retry.id
    $retryJob = @{
        Id = $retryId; Principal = $owner
        Folder = Join-Path $store "$($owner.Registration.tenantId.ToString('N'))/$($retryId.ToString('N'))"
    }
    Assert-QueueSuccess $retryJob (Wait-QueueTerminal $retryJob) 1
    Assert-QueueSuccess $interrupted (Wait-QueueTerminal $interrupted) 5
    Assert-QueueSuccess $delayed (Wait-QueueTerminal $delayed) 2
    if ((Get-FileHash -LiteralPath (Join-Path $retryJob.Folder 'input.txt') -Algorithm SHA256).Hash -cne (Get-ProofDigest $proofInput)) {
        throw 'The deliberate retry did not convert the retained input.'
    }

    $submit = '/v1/render-jobs?format=Pdf'
    $request = @{ Principal = $owner; Method = 'Post'; Key = [guid]::NewGuid()
        Filename = 'broken.docx'; Payload = [byte[]]@(0x50, 0x4b, 3, 4) }
    $null = Invoke-QueueRequest "$submit&priority=5" @request -Expected 400 -Code 'INVALID_ARGUMENT'
    $null = Invoke-QueueRequest "$submit&maximumAttempts=6" @request -Expected 400 -Code 'INVALID_ARGUMENT'
    $options = "$submit&priority=Low&maximumAttempts=3"
    $accepted = (Invoke-QueueRequest $options @request -Expected 202).Content | ConvertFrom-Json
    if ($accepted.priority -cne 'Low' -or $accepted.maximumAttempts -ne 3) { throw 'Submit ignored options.' }
    $same = (Invoke-QueueRequest $options @request -Expected 202).Content | ConvertFrom-Json
    if ($same.id -ne $accepted.id) { throw 'Idempotent submit created a duplicate.' }
    foreach ($changed in "$submit&priority=High&maximumAttempts=3", "$submit&priority=Low&maximumAttempts=1") {
        $null = Invoke-QueueRequest $changed @request -Expected 409 -Code 'IDEMPOTENCY_CONFLICT'
    }
    $failed = Wait-QueueTerminal @{ Id = $accepted.id; Principal = $owner }
    if ($failed.state -cne 'Failed' -or $failed.attempt -ne 1 -or $failed.nextAttemptAt -or $failed.deadLettered -or
        $failed.error.code -cne 'WORKER_INPUT_FAILED' -or $failed.lastAttemptError.code -cne $failed.error.code) {
        throw "A permanent input failure did not stop at the first attempt. $($failed | ConvertTo-Json -Depth 8 -Compress)"
    }
    $runningInput = [Text.Encoding]::UTF8.GetBytes(('Live conversion cancel fixture, one paragraph per line.' + "`n") * 12000)
    $live = (Invoke-QueueRequest "$submit&maximumAttempts=2" $owner -Method Post -Expected 202 -Key ([guid]::NewGuid()) `
        -Filename 'cancel-live.txt' -Payload $runningInput).Content | ConvertFrom-Json
    $liveJob = @{
        Id = [guid]$live.id; Principal = $owner
        Folder = Join-Path $store "$($owner.Registration.tenantId.ToString('N'))/$(([guid]$live.id).ToString('N'))"
    }
    $claimBudget = [Diagnostics.Stopwatch]::StartNew()
    do {
        $claimed = Read-QueueStatus $liveJob
        if ($claimed.state -ne 'Queued') { break }
        Start-Sleep -Milliseconds 20
    } while ($claimBudget.Elapsed.TotalSeconds -lt 5)
    if ($claimed.state -cne 'Running' -or $claimed.attempt -ne 1) { throw 'Did not observe a running attempt to cancel.' }
    $livePath = "/v1/jobs/$($live.id)"
    $null = Invoke-QueueRequest $livePath $owner -Method Delete
    $cancelledLive = Wait-QueueTerminal $liveJob
    $cancelledAgain = (Invoke-QueueRequest $livePath $owner -Method Delete).Content | ConvertFrom-Json
    if ($cancelledLive.state -cne 'Cancelled' -or $cancelledLive.attempt -ne 1 -or $cancelledLive.nextAttemptAt -or
        $cancelledAgain.updatedAt -ne $cancelledLive.updatedAt -or (Get-ChildItem -LiteralPath $liveJob.Folder -File -Filter 'result-*.pdf')) {
        throw 'Cancellation did not commit one terminal result without publishing an artifact.'
    }
    $null = Invoke-QueueRequest "$livePath/artifact" $owner -Expected 409 -Code 'ARTIFACT_NOT_READY'
    $beforeCancel = Read-QueueStatus $retryJob
    $afterCancel = (Invoke-QueueRequest "/v1/jobs/$($retryJob.Id)" $owner -Method Delete).Content | ConvertFrom-Json
    if ($afterCancel.state -cne 'Succeeded' -or $afterCancel.updatedAt -ne $beforeCancel.updatedAt -or
        $afterCancel.sha256 -cne $beforeCancel.sha256) {
        throw 'Cancellation replaced a previously committed result.'
    }
    $reopened = Read-QueueStatus $png.Job
    if ($reopened.sha256 -cne $png.Original.sha256 -or $reopened.pngOptions.pageNumber -ne 2 -or
        $reopened.pngOptions.clip.height -ne 92 -or $reopened.pngOptions.cultureName -cne 'en-US') {
        throw 'Restart lost the PNG job options or artifact hash.'
    }
    Assert-QueuePngArtifact $png.Job $reopened 2 $png.EffectiveTime
    $reopenedReplay = Read-QueueStatus $png.ReplayJob
    Assert-QueuePngArtifact $png.ReplayJob $reopenedReplay 2 $png.EffectiveTime
    Assert-QueuePngReplay $png.Original $reopenedReplay
    $replayRequest = $png.ReplayRequest
    $repeatReplay = (Invoke-QueueRequest $png.ReplayPath @replayRequest).Content | ConvertFrom-Json
    if ($repeatReplay.id -ne $png.ReplayJob.Id) { throw 'Restart lost the PNG replay idempotency record.' }

    $legacyPng = Read-QueueStatus $png.LegacyJob
    if ($legacyPng.sha256 -cne $png.LegacyHash) { throw 'Restart lost the older PNG artifact hash.' }
    Assert-QueuePngArtifact $png.LegacyJob $legacyPng 1 -Legacy
    $legacyPath = "/v1/jobs/$($png.LegacyJob.Id)/replay"
    $null = Invoke-QueueRequest $legacyPath $owner -Method Post -Expected 409 -Code 'REPLAY_NOT_AVAILABLE' -Key ([guid]::NewGuid())

    $mismatch = Wait-QueueTerminal $pngMismatch
    if ($mismatch.state -cne 'Failed' -or $mismatch.attempt -ne 1 -or $mismatch.deadLettered -or $mismatch.nextAttemptAt -or
        $mismatch.error.code -cne 'RENDER_ENVIRONMENT_MISMATCH' -or $mismatch.pngPage -or $mismatch.pngEnvironment -or
        (Get-ChildItem -LiteralPath (Get-QueueJobFolder $pngMismatch) -File -Filter 'result-*.png')) {
        throw "A changed PNG pixel expectation did not fail before publication. $($mismatch | ConvertTo-Json -Depth 8 -Compress)"
    }
    $null = Invoke-QueueRequest "/v1/jobs/$($pngMismatch.Id)/artifact" $owner -Expected 409 -Code 'ARTIFACT_NOT_READY'
    $repeatRequest = @{ Principal = $owner; Method = 'Post'; Expected = 202; Key = $png.Key
        Filename = 'two-pages.docx'; Payload = $png.Input }
    $repeated = (Invoke-QueueRequest $png.Request @repeatRequest).Content | ConvertFrom-Json
    if ($repeated.id -ne $png.Job.Id) { throw 'Restart lost the PNG request idempotency record.' }
    $validationStatus = Read-QueueStatus $validated.Job
    if ($validationStatus.sha256 -cne $validated.Sha256) { throw 'Restart lost the validation artifact hash.' }
    Assert-QueueValidationArtifact -Job $validated.Job -Status $validationStatus -Verdict Valid -Format Docx -Kind Text
    $validationRequest = $validated.Request
    $repeatValidation = (Invoke-QueueRequest $validated.Query @validationRequest -Expected 202).Content | ConvertFrom-Json
    if ($repeatValidation.id -ne $validated.Job.Id) { throw 'Restart lost validation request idempotency.' }
    $process = $child
    $child = $null
    Stop-QueueService $process
    $unavailableWorker = Join-Path $run 'unavailable-worker.exe'
    [IO.File]::WriteAllText($unavailableWorker, 'This fixture is deliberately non-executable.')
    $child = Start-QueueService 'unavailable-worker' $unavailableWorker
    $unavailable = (Invoke-QueueRequest '/v1/validation-jobs?maximumAttempts=2' $owner -Method Post -Expected 202 `
        -Key ([guid]::NewGuid()) -Filename 'valid.pdf' -Payload $validPdf).Content | ConvertFrom-Json
    $failedValidation = Wait-QueueTerminal @{ Id = $unavailable.id; Principal = $owner }
    if ($failedValidation.state -cne 'Failed' -or $failedValidation.attempt -ne 2 -or !$failedValidation.deadLettered -or
        $failedValidation.error.code -cne 'WORKER_UNAVAILABLE' -or $failedValidation.validation) {
        throw 'An unavailable worker was treated as a verdict about the uploaded PDF.'
    }
    $null = Invoke-QueueRequest "/v1/jobs/$($unavailable.id)/artifact" $owner -Expected 409 -Code 'ARTIFACT_NOT_READY'
    Write-Output 'WORKS_SERVICE_QUEUE_VALIDATION_OK'
    Write-Output 'WORKS_SERVICE_QUEUE_PNG_REPLAY_OK'
    Write-Output 'WORKS_SERVICE_QUEUE_PNG_OK'
    Write-Output 'WORKS_SERVICE_QUEUE_OK'
} catch {
    Get-ChildItem -LiteralPath $run -Filter '*.err' -File | ForEach-Object {
        $lines = @(Get-Content -LiteralPath $_.FullName -Tail 20)
        if ($lines.Count) {
            Write-Host $_.Name
            $lines | Out-Host
        }
    }
    throw
} finally {
    try { Stop-QueueService $child }
    finally {
        $directory = Get-Item -LiteralPath $run -Force
        if ($directory.FullName -ne [IO.Path]::GetFullPath($run) -or $directory.Parent.FullName -ne $outputRoot -or
            $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected conversion queue verification directory.'
        }
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force
    }
}
