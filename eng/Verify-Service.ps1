[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [int]$RetryCount = 100,
    [string]$ServerPath,
    [string]$WorkerPath,
    [string]$SdkSamplePath,
    [string]$CredentialSdkPath,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts' }
$artifacts = New-Item -ItemType Directory -Path $OutputDirectory -Force
$run = New-Item -ItemType Directory -Path (Join-Path $artifacts.FullName ('service-proof-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)))
if (!$ServerPath) { $ServerPath = Join-Path $root "src/Jalium.Works.Server/bin/$Configuration/net10.0/Jalium.Works.Server.exe" }
if (!$WorkerPath) { $WorkerPath = Join-Path $root "src/Jalium.Works.Cli/bin/$Configuration/net10.0/Jalium.Works.Cli.dll" }
$binary = (Resolve-Path -LiteralPath $ServerPath).Path
$worker = (Resolve-Path -LiteralPath $WorkerPath).Path
$sample = if ($SdkSamplePath) { (Resolve-Path -LiteralPath $SdkSamplePath).Path }
$credentialSdk = if ($CredentialSdkPath) {
    if (!$IsWindows -or !$sample -or [Environment]::Version.Major -lt 10) {
        throw 'CredentialSdkPath requires Windows, PowerShell on .NET 10, and the SDK sample executable.'
    }
    (Resolve-Path -LiteralPath $CredentialSdkPath).Path
}

function Get-TokenHash([string] $token) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($token)))
}

$ownerKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$memberKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$foreignKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$unknownKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$tenant = [Guid]::NewGuid()
$owner = [Guid]::NewGuid()
$member = [Guid]::NewGuid()
$settingsPath = Join-Path $run.FullName 'keys.json'
@(
    @{ tenantId = $tenant; subjectId = $owner; tokenSha256 = (Get-TokenHash $ownerKey); administrator = $true },
    @{ tenantId = $tenant; subjectId = $member; tokenSha256 = (Get-TokenHash $memberKey) },
    @{ tenantId = [Guid]::NewGuid(); subjectId = [Guid]::NewGuid(); tokenSha256 = (Get-TokenHash $foreignKey); administrator = $true }
) | ConvertTo-Json | Set-Content -LiteralPath $settingsPath -Encoding utf8
$serviceEnvironment = @{
    JALIUM_WORKS_SERVICE_KEYS = $settingsPath
    JALIUM_WORKS_SERVICE_DATA = (Join-Path $run.FullName 'store')
    JALIUM_WORKS_WORKER = $worker
    Logging__LogLevel__Default = 'Warning'
}
if ($sample) {
    $serviceEnvironment.JALIUM_WORKS_JOB_TENANT_ACTIVE = '24'
    $serviceEnvironment.JALIUM_WORKS_SHARED_CAPACITY__Workbook__Editors = '1'
    $serviceEnvironment.JALIUM_WORKS_SHARED_CAPACITY__Workbook__Viewers = '1'
    $serviceEnvironment.JALIUM_WORKS_SHARED_CAPACITY__Workbook__WritesPerMinute = '2'
}
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $address = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
} finally { $listener.Stop() }

function Start-WorksTestService([string] $attempt) {
    $arguments = @{
        FilePath = $binary
        WorkingDirectory = (Split-Path $binary)
        ArgumentList = @('--urls', $address)
        Environment = $serviceEnvironment
        PassThru = $true
        RedirectStandardOutput = (Join-Path $run.FullName "$attempt.out.txt")
        RedirectStandardError = (Join-Path $run.FullName "$attempt.err.txt")
    }
    if ($IsWindows) { $arguments.WindowStyle = 'Hidden' }
    $process = Start-Process @arguments
    for ($try = 0; $try -lt 60; $try++) {
        $process.Refresh()
        if ($process.HasExited) {
            Get-Content -LiteralPath $arguments.RedirectStandardError -TotalCount 20 | Out-Host
            throw 'The conversion service exited before it became ready.'
        }
        try {
            $health = Invoke-RestMethod "$address/healthz" -TimeoutSec 1
            if ($health.status -eq 'ready') { return $process }
        } catch { }
        Start-Sleep -Milliseconds 120
    }
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
    throw 'The conversion service did not become ready.'
}

function Assert-ServiceStatus([hashtable] $request, [int] $expected, [string] $code) {
    $response = Invoke-WebRequest @request -SkipHttpErrorCheck
    if ($response.StatusCode -ne $expected) {
        throw "Expected HTTP $expected but received $($response.StatusCode)."
    }
    if ($code -and (ConvertFrom-Json -InputObject $response.Content).code -ne $code) {
        throw "Expected diagnostic $code."
    }
}

function Assert-SyntheticTokensAbsent([string[]] $tokens) {
    $encoding = [Text.Encoding]::Latin1
    $needles = @($tokens | ForEach-Object {
        $_
        $encoding.GetString([Text.Encoding]::Unicode.GetBytes($_))
        $encoding.GetString([Text.Encoding]::BigEndianUnicode.GetBytes($_))
    })
    function Test-Content([string] $content) {
        foreach ($needle in $needles) {
            if ($content.Contains($needle, [StringComparison]::Ordinal)) {
                throw 'A synthetic bearer token was found in service verification output.'
            }
        }
    }

    $files = @(Get-ChildItem -LiteralPath $run.FullName -Recurse -File)
    foreach ($file in $files) {
        Test-Content $file.FullName
        $body = [IO.File]::ReadAllBytes($file.FullName)
        Test-Content ($encoding.GetString($body))
        if ($body.Length -lt 4 -or $body[0] -ne 0x50 -or $body[1] -ne 0x4B -or $body[2] -ne 3 -or $body[3] -ne 4) { continue }

        $archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
        try {
            foreach ($entry in $archive.Entries) {
                Test-Content $entry.FullName
                $stream = $entry.Open()
                $buffer = [IO.MemoryStream]::new()
                try {
                    $stream.CopyTo($buffer)
                    Test-Content ($encoding.GetString($buffer.GetBuffer(), 0, [int]$buffer.Length))
                } finally {
                    $stream.Dispose()
                    $buffer.Dispose()
                }
            }
        } finally { $archive.Dispose() }
    }
    return $files.Count
}

function Test-DocumentArchive {
    $ownerHeaders = @{ Authorization = 'Bearer ' + $ownerKey }
    $memberHeaders = @{ Authorization = 'Bearer ' + $memberKey }
    $foreignHeaders = @{ Authorization = 'Bearer ' + $foreignKey }
    $upload = $ownerHeaders.Clone()
    $upload['Idempotency-Key'] = [Guid]::NewGuid().ToString()
    $upload['X-Works-Filename'] = 'version-proof.txt'
    $original = [Text.Encoding]::UTF8.GetBytes('Version controlled local document' + [Environment]::NewLine + 'Additional paragraph')
    $request = @{
        Uri = "$address/v1/documents"; Headers = $upload; Method = 'Post'; ContentType = 'application/octet-stream'; Body = $original
    }
    $document = Invoke-RestMethod @request
    if ($document.kind -ne 'Text' -or $document.role -ne 'Owner' -or $document.currentVersion.revision -ne 0 -or
        (Invoke-RestMethod @request).id -ne $document.id) { throw 'Document import or replay failed.' }
    $different = $request.Clone()
    $different.Body = [Text.Encoding]::UTF8.GetBytes('different document')
    Assert-ServiceStatus $different 409 'IDEMPOTENCY_CONFLICT'

    $url = "$address/v1/documents/$($document.id)"
    # A temporary exclusive read lock makes just this synthetic version unavailable to the indexer.
    $blob = Join-Path $serviceEnvironment.JALIUM_WORKS_SERVICE_DATA "documents/$($tenant.ToString('N'))/$(([Guid]$document.id).ToString('N'))/$($document.currentVersion.sha256).snapshot"
    $search = @{
        Uri = "$address/v1/documents/search"; Method = 'Post'; ContentType = 'application/json'
        Body = (@{ text = 'version'; documentId = $document.id; limit = 1 } | ConvertTo-Json)
    }
    $lease = [IO.File]::Open($blob, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        $limited = Invoke-RestMethod @search -Headers $ownerHeaders
        if (!$limited.incomplete -or $limited.hits.Count -ne 1 -or $limited.hits[0].field -ne 'Metadata') {
            throw 'A failed index build must preserve only the authorized file name and declare partial results.'
        }
        if ((Invoke-RestMethod $url -Headers $ownerHeaders).id -ne $document.id) { throw 'Index lock blocked document access.' }
    } finally { $lease.Dispose() }
    $search.Body = @{ text = 'controlled'; field = 'Content'; documentId = $document.id; limit = 1 } | ConvertTo-Json
    $cooldown = Invoke-RestMethod @search -Headers $ownerHeaders
    if (!$cooldown.incomplete -or $cooldown.hits.Count -or $cooldown.hasMore) { throw 'Search retried during its recovery interval.' }
    foreach ($headers in @($foreignHeaders, $memberHeaders)) {
        $hidden = Invoke-RestMethod @search -Headers $headers
        if ($hidden.hits.Count -or $hidden.hasMore -or $hidden.incomplete) { throw 'Hidden index state leaked across permissions.' }
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 350
        $available = Invoke-RestMethod @search -Headers $ownerHeaders
    } while ($available.incomplete -and $timer.Elapsed.TotalSeconds -lt 10)
    if ($available.incomplete -or $available.hits.Count -ne 1 -or $available.hits[0].revision -ne 0) {
        throw 'The index did not recover after the failed revision became readable.'
    }
    Write-Host 'WORKS_INDEX_RECOVERY_OK'
    Assert-ServiceStatus @{Uri = $url; Headers = $foreignHeaders } 404 'DOCUMENT_NOT_FOUND'
    Assert-ServiceStatus @{Uri = $url; Headers = $memberHeaders } 404 'DOCUMENT_NOT_FOUND'
    $share = @{
        Uri = "$url/shares"; Headers = $ownerHeaders; Method = 'Post'; ContentType = 'application/json'
        Body = (@{ subjectId = $member; role = 'Reader' } | ConvertTo-Json)
    }
    if ((Invoke-RestMethod @share).role -ne 'Reader' -or (Invoke-RestMethod $url -Headers $memberHeaders).role -ne 'Reader') {
        throw 'The registered reader could not access the shared document.'
    }
    $change = @{
        baseRevision = 0; idempotencyKey = [Guid]::NewGuid()
        edits = @(@{ type = 'setPageSetup'; page = @{ width = 612; height = 792; left = 48; top = 54; right = 48; bottom = 54 } })
    }
    $command = @{
        Uri = "$url/commands"; Headers = $memberHeaders; Method = 'Post'; ContentType = 'application/json'
        Body = ($change | ConvertTo-Json -Depth 8)
    }
    Assert-ServiceStatus $command 403 'PERMISSION_DENIED'
    $share.Body = @{ subjectId = $member; role = 'Editor' } | ConvertTo-Json
    Invoke-RestMethod @share | Out-Null
    $version = Invoke-RestMethod @command
    if ($version.revision -ne 1 -or $version.format -ne 'Works' -or $version.createdBy -ne $member -or
        (Invoke-RestMethod @command).sha256 -ne $version.sha256) { throw 'Typed command or replay failed.' }

    $change.edits[0].page.width = 600
    $command.Body = $change | ConvertTo-Json -Depth 8
    Assert-ServiceStatus $command 409 'IDEMPOTENCY_CONFLICT'
    $change.idempotencyKey = [Guid]::NewGuid()
    $command.Body = $change | ConvertTo-Json -Depth 8
    Assert-ServiceStatus $command 409 'REVISION_CONFLICT'
    $page = Invoke-RestMethod "$url/changes?after=0&limit=1" -Headers $memberHeaders
    if ($page.nextRevision -ne 1 -or $page.versions[0].revision -ne 1 -or $page.hasMore) { throw 'Change cursor failed.' }

    $edited = Join-Path $run.FullName 'history-one.jwork'
    Invoke-WebRequest "$url/versions/1/artifact" -Headers $memberHeaders -OutFile $edited
    if ((Get-FileHash -LiteralPath $edited -Algorithm SHA256).Hash -ne $version.sha256) { throw 'Versioned artifact hash mismatch.' }
    $check = if ([IO.Path]::GetExtension($worker) -eq '.dll') { & dotnet $worker inspect $edited | ConvertFrom-Json }
             else { & $worker inspect $edited | ConvertFrom-Json }
    if ($LASTEXITCODE -ne 0 -or $check.content.page.width -ne 612) { throw 'Stored version did not contain the typed edit.' }

    $http = [Net.Http.HttpClient]::new()
    try {
        $http.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $memberKey)
        $change.baseRevision = 1
        $competing = @(604, 608 | ForEach-Object {
            $change.idempotencyKey = [Guid]::NewGuid()
            $change.edits[0].page.width = $_
            $payload = [Net.Http.StringContent]::new(($change | ConvertTo-Json -Depth 8), [Text.Encoding]::UTF8, 'application/json')
            @{ Task = $http.PostAsync("$url/commands", $payload); Payload = $payload }
        })
        $statuses = @($competing | ForEach-Object {
            try {
                $response = $_.Task.GetAwaiter().GetResult()
                try { [int]$response.StatusCode } finally { $response.Dispose() }
            } finally { $_.Payload.Dispose() }
        } | Sort-Object)
        if (($statuses -join ',') -ne '200,409') { throw 'Concurrent document writes did not settle on one revision.' }
    } finally { $http.Dispose() }

    $restore = @{baseRevision = 2; sourceRevision = 0; idempotencyKey = [Guid]::NewGuid()} | ConvertTo-Json
    $new = Invoke-RestMethod "$url/versions/restore" -Headers $ownerHeaders -Method Post -ContentType 'application/json' -Body $restore
    if ($new.revision -ne 3 -or $new.restoredFrom -ne 0 -or $new.sha256 -ne $document.currentVersion.sha256) {
        throw 'Restoring the original did not create the expected new version.'
    }
    $permitted = Invoke-RestMethod @search -Headers $memberHeaders
    if ($permitted.hits.Count -ne 1 -or $permitted.hits[0].revision -ne 3) { throw 'Authorized search missed the restored revision.' }
    $resolve = @{
        Uri = "$url/search/resolve"; Method = 'Post'; Headers = $memberHeaders; ContentType = 'application/json'
        Body = (@{ revision = 3; location = $permitted.hits[0].location } | ConvertTo-Json -Depth 6)
    }
    Assert-ServiceStatus $resolve 200
    Assert-ServiceStatus @{Uri = "$url/shares/$member"; Headers = $ownerHeaders; Method = 'Delete'} 204
    $revoked = Invoke-RestMethod @search -Headers $memberHeaders
    if ($revoked.hits.Count -or $revoked.hasMore -or $revoked.incomplete) { throw 'Cached search disclosed results after revocation.' }
    Assert-ServiceStatus $resolve 404 'DOCUMENT_NOT_FOUND'
    Write-Host 'WORKS_INDEX_REVOKED_OK'
    Assert-ServiceStatus @{Uri = "$url/versions/1/artifact"; Headers = $memberHeaders} 404 'DOCUMENT_NOT_FOUND'
    return $url
}

$server = Start-WorksTestService 'first'
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes("Jalium Works remote SDK sample`nFixed revision")
    $headers = @{
        Authorization = 'Bearer ' + $ownerKey
        'Idempotency-Key' = [Guid]::NewGuid().ToString()
        'X-Works-Filename' = 'proof.txt'
    }
    $submit = @{
        Uri = "$address/v1/render-jobs?format=Pdf"
        Method = 'Post'
        Body = $bytes
        ContentType = 'application/octet-stream'
        Headers = $headers
    }
    $job = Invoke-RestMethod @submit
    for ($attempt = 0; $attempt -lt $RetryCount; $attempt++) {
        if ((Invoke-RestMethod @submit).id -ne $job.id) { throw 'Idempotent retries diverged.' }
    }

    $jobUrl = "$address/v1/jobs/$($job.id)"
    $unauthorized = Invoke-WebRequest $jobUrl -Headers @{ Authorization = 'Bearer ' + $unknownKey } -SkipHttpErrorCheck
    if ($unauthorized.StatusCode -ne 401 -or (ConvertFrom-Json -InputObject $unauthorized.Content).code -ne 'AUTH_REQUIRED') {
        throw 'An unregistered credential did not return the expected diagnostic.'
    }
    $unauthorized.Content | Set-Content -LiteralPath (Join-Path $run.FullName 'authorization-error.json') -Encoding utf8
    $foreign = Invoke-WebRequest $jobUrl -Headers @{ Authorization = 'Bearer ' + $foreignKey } -SkipHttpErrorCheck
    if ($foreign.StatusCode -ne 404) { throw 'A foreign principal could access the job.' }
    $changed = $submit.Clone()
    $changed.Body = [Text.Encoding]::UTF8.GetBytes('different input')
    if ((Invoke-WebRequest @changed -SkipHttpErrorCheck).StatusCode -ne 409) { throw 'Different input did not conflict.' }

    for ($try = 0; $try -lt 120; $try++) {
        $state = Invoke-RestMethod $jobUrl -Headers $headers
        if ($state.state -notin @('Queued', 'Running')) { break }
        Start-Sleep -Milliseconds 120
    }
    if ($state.state -ne 'Succeeded' -or $state.pageCount -ne 1) { throw 'The PDF conversion failed.' }
    $artifact = Join-Path $run.FullName 'result.pdf'
    Invoke-WebRequest "$jobUrl/artifact" -Headers $headers -OutFile $artifact
    if ((Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash -ne $state.sha256) { throw 'Artifact hash mismatch.' }

    $documentUrl = Test-DocumentArchive
    if ($sample) {
        $other = Invoke-RestMethod "$address/v1/administration" -Headers @{Authorization = 'Bearer ' + $foreignKey}
        if ($other.tenantId -eq $tenant -or $other.members.Count -ne 1 -or $other.queue.recent.Count -ne 0 -or
            $other.queue.reservedBytes -ne 0 -or $other.history.Count -ne 1) { throw 'Administration exposed data from another tenant.' }
        $files = Invoke-RestMethod "$address/v1/files" -Headers @{Authorization = 'Bearer ' + $ownerKey}
        $memberFiles = Invoke-RestMethod "$address/v1/files" -Headers @{Authorization = 'Bearer ' + $memberKey}
        if (!$files.canAdministerService -or $memberFiles.PSObject.Properties['canAdministerService']?.Value) {
            throw 'The workspace did not reflect the assigned service roles.'
        }
        $sampleArguments = @{
            FilePath = $sample
            WorkingDirectory = (Split-Path $sample)
            ArgumentList = @('--remote', $address)
            Environment = @{
                JALIUM_WORKS_SAMPLE_TOKEN = $ownerKey
                JALIUM_WORKS_SAMPLE_INBOX_RECIPIENT = $member.ToString('D')
                JALIUM_WORKS_SAMPLE_INBOX_TOKEN = $memberKey
                JALIUM_WORKS_SAMPLE_SHARED_CAPACITY = '1'
                JALIUM_WORKS_TEST_ADMIN_TENANT = $tenant.ToString('D')
            }
            RedirectStandardOutput = (Join-Path $run.FullName 'sdk.out.txt')
            RedirectStandardError = (Join-Path $run.FullName 'sdk.err.txt')
            PassThru = $true
        }
        if ($IsWindows) { $sampleArguments.WindowStyle = 'Hidden' }
        $credentials = $null
        try {
            if ($credentialSdk) {
                [Reflection.Assembly]::LoadFrom($credentialSdk) | Out-Null
                $profile = "qa-$([Guid]::NewGuid().ToString('N'))"
                $endpoint = [Uri]"$address/"
                $credentials = [Jalium.Works.Sdk.WorksServiceCredentials]::OpenWindows($endpoint, $profile)
                $credentials.SaveAsync($ownerKey, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
                $sampleArguments.ArgumentList = @('--remote', $endpoint.AbsoluteUri, '--credential-profile', $profile)
                $sampleArguments.Environment.JALIUM_WORKS_SAMPLE_TOKEN = $null
            }
            $client = Start-Process @sampleArguments
            if (!$client.WaitForExit(30000)) {
                Stop-Process -Id $client.Id
                throw 'The packaged SDK sample exceeded the service test budget.'
            }
            if ($client.ExitCode -ne 0) { throw "The packaged SDK sample exited with code $($client.ExitCode)." }
            $sampleOutput = Get-Content -LiteralPath $sampleArguments.RedirectStandardOutput
            foreach ($marker in 'WORKS_INBOX_SDK_OK','WORKS_REVIEW_TASKS_SDK_OK','WORKS_APPROVALS_SDK_OK','WORKS_SYNC_CONFLICT_INBOX_SDK_OK',
                'WORKS_SHARED_CAPACITY_SDK_OK','WORKS_SDK_QUEUE_VALIDATION_OK','WORKS_SDK_QUEUE_PNG_REPLAY_OK','WORKS_SHARED_OBJECTS_OK',
                'WORKS_ADMINISTRATION_SDK_OK','WORKS_ADMINISTRATION_CONCURRENCY_OK') {
                if ($marker -cnotin $sampleOutput) { throw "The remote SDK sample did not report $marker." }
                Write-Output $marker
            }
        } finally {
            if ($credentials) { $credentials.RemoveAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult() }
        }
    }

    Stop-Process -Id $server.Id
    $server.WaitForExit(5000) | Out-Null
    if ($sample) {
        $sourceStore = $serviceEnvironment.JALIUM_WORKS_SERVICE_DATA
        $bundle = Join-Path $run.FullName 'service-policy-backup.zip'
        $restoredStore = Join-Path $run.FullName 'restored-policy-store'
        & $binary backup --data $sourceStore --keys $settingsPath --output $bundle
        if ($LASTEXITCODE -ne 0) { throw 'Unable to back up the policy test store.' }
        & $binary restore --backup $bundle --data $restoredStore
        if ($LASTEXITCODE -ne 0) { throw 'Unable to restore the policy test store.' }
        foreach ($name in "policies/$($tenant.ToString('N')).json","audit/$($tenant.ToString('N')).json") {
            $sourceHash = (Get-FileHash -LiteralPath (Join-Path $sourceStore $name) -Algorithm SHA256).Hash
            $restoredHash = (Get-FileHash -LiteralPath (Join-Path $restoredStore $name) -Algorithm SHA256).Hash
            if ($sourceHash -cne $restoredHash) { throw 'A policy or audit record changed during restore.' }
        }
        $serviceEnvironment.JALIUM_WORKS_SERVICE_DATA = $restoredStore
        $serviceEnvironment.JALIUM_WORKS_SERVICE_KEYS = Join-Path $restoredStore 'configuration/principals.json'
        $serviceEnvironment.JALIUM_WORKS_JOB_TENANT_ACTIVE = '7'
        $server = Start-WorksTestService 'restored'
        $admin = Invoke-RestMethod "$address/v1/administration" -Headers @{Authorization = 'Bearer ' + $ownerKey}
        $other = Invoke-RestMethod "$address/v1/administration" -Headers @{Authorization = 'Bearer ' + $foreignKey}
        if ($admin.history.Count -ne 6 -or $admin.history[0].revision -ne 5 -or $admin.history[0].restoredFrom -ne 0 -or
            $admin.effectivePolicy.activeJobs -ne 7 -or $admin.history[0].policy.activeJobs -le 7 -or
            $other.history.Count -ne 1 -or $other.queue.recent.Count -ne 0) { throw 'The service did not preserve isolated policy history.' }
        Assert-ServiceStatus @{
            Uri = "$address/v1/administration/policy"; Method = 'Post'; ContentType = 'application/json'
            Headers = @{ Authorization = 'Bearer ' + $ownerKey }
            Body = (@{ tenantId = $tenant; requestId = [Guid]::NewGuid(); baseRevision = 5; restoreRevision = 0 } | ConvertTo-Json)
        } 400 'INVALID_ARGUMENT'
        Stop-Process -Id $server.Id
        if (!$server.WaitForExit(5000)) { throw 'The restored service failed to stop.' }
        Write-Output 'WORKS_ADMINISTRATION_BACKUP_OK'
        $serviceEnvironment.JALIUM_WORKS_SERVICE_DATA = $sourceStore
        $serviceEnvironment.JALIUM_WORKS_SERVICE_KEYS = $settingsPath
        $serviceEnvironment.JALIUM_WORKS_JOB_TENANT_ACTIVE = '24'
    }
    $server = Start-WorksTestService 'restart'
    if ($sample) {
        $restarted = Invoke-RestMethod "$address/v1/administration" -Headers @{Authorization = 'Bearer ' + $ownerKey}
        if ($restarted.effectivePolicy.activeJobs -ne 24 -or $restarted.history[0].traceId -ne $admin.history[0].traceId) {
            throw 'The original service did not resume its effective policy and trace.'
        }
        Write-Output 'WORKS_ADMINISTRATION_RESTART_OK'
    }
    $after = Invoke-RestMethod $jobUrl -Headers $headers
    if ($after.state -ne 'Succeeded' -or $after.sha256 -ne $state.sha256 -or (Invoke-RestMethod @submit).id -ne $job.id) {
        throw 'Restart lost the terminal state or idempotency record.'
    }
    $persisted = Invoke-RestMethod "$documentUrl/versions" -Headers @{ Authorization = 'Bearer ' + $ownerKey }
    if ($persisted.versions.Count -ne 4 -or $persisted.versions[3].restoredFrom -ne 0) {
        throw 'Restart lost version history.'
    }
    Assert-ServiceStatus @{Uri = "$documentUrl/artifact"; Headers = @{ Authorization = 'Bearer ' + $memberKey }} 404 'DOCUMENT_NOT_FOUND'
    $replayVerified = $false
    if ($state.renderEnvironment) {
        $environment = $after.renderEnvironment
        if (!$environment.fontManifestComplete -or $environment.layoutSha256 -ne $state.renderEnvironment.layoutSha256 -or
            $environment.fontManifestSha256 -ne $state.renderEnvironment.fontManifestSha256 -or !$environment.fonts.Count) {
            throw 'Restart lost the recorded render environment.'
        }
        $replayRequest = @{ Uri = "$jobUrl/replay"; Method = 'Post'; Headers = @{
            Authorization = 'Bearer ' + $ownerKey; 'Idempotency-Key' = [Guid]::NewGuid().ToString()
        } }
        $foreignReplay = $replayRequest.Clone()
        $foreignReplay.Headers = @{ Authorization = 'Bearer ' + $foreignKey; 'Idempotency-Key' = [Guid]::NewGuid().ToString() }
        Assert-ServiceStatus $foreignReplay 404 'JOB_NOT_FOUND'
        $replayed = Invoke-RestMethod @replayRequest
        if ((Invoke-RestMethod @replayRequest).id -ne $replayed.id) { throw 'Replay idempotency diverged.' }
        for ($try = 0; $try -lt 120; $try++) {
            $replica = Invoke-RestMethod "$address/v1/jobs/$($replayed.id)" -Headers $headers
            if ($replica.state -notin @('Queued', 'Running')) { break }
            Start-Sleep -Milliseconds 120
        }
        if ($replica.state -ne 'Succeeded' -or $replica.replayedFromJobId -ne $job.id -or
            $replica.renderEnvironment.layoutSha256 -ne $environment.layoutSha256 -or
            $replica.renderEnvironment.fontManifestSha256 -ne $environment.fontManifestSha256) {
            throw 'Replay failed to preserve provenance, pagination or font selection.'
        }
        $fixtureInput = Join-Path $serviceEnvironment.JALIUM_WORKS_SERVICE_DATA "$($tenant.ToString('N'))/$(([Guid]$job.id).ToString('N'))/input.txt"
        $saved = [IO.File]::ReadAllBytes($fixtureInput)
        try {
            [IO.File]::WriteAllBytes($fixtureInput, [Text.Encoding]::UTF8.GetBytes('changed replay fixture'))
            $replayRequest.Headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
            Assert-ServiceStatus $replayRequest 409 'REPLAY_INPUT_CHANGED'
        } finally { [IO.File]::WriteAllBytes($fixtureInput, $saved) }
        $replayVerified = $true
    }
    $verification = [pscustomobject]@{ State = $after.state; Pages = $after.pageCount; Retries = $RetryCount
        CrossTenantStatus = $foreign.StatusCode; RestartPreservedState = $true; Artifact = $artifact
        DurableDocumentVersions = $persisted.versions.Count; AclRevocationVerified = $true; ConcurrentWriteConflictVerified = $true
        SdkSampleVerified = [bool]$sample; WindowsCredentialStoreVerified = [bool]$credentialSdk; FixedPageReplayVerified = $replayVerified }
} finally {
    if ($server -and !$server.HasExited) {
        Stop-Process -Id $server.Id
        $server.WaitForExit(5000) | Out-Null
    }
}
$scanned = Assert-SyntheticTokensAbsent @($ownerKey, $memberKey, $foreignKey, $unknownKey)
$verification | Add-Member -NotePropertyName CredentialLeakScanFiles -NotePropertyValue $scanned -PassThru
