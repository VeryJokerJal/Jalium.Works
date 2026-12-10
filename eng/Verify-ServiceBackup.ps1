[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
$worker = (Resolve-Path -LiteralPath $WorkerPath).Path
$run = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory ('service-backup-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$store = Join-Path $run 'source store'
$restored = Join-Path $run 'restored store'
$keys = Join-Path $run 'local principals.json'
$bundle = Join-Path $run 'private backup.zip'
$tenant = [guid]::NewGuid()

function Hash([byte[]] $Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }
function New-Principal([guid] $TenantId) {
    $value = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    @{
        Headers = @{ Authorization = 'Bearer ' + $value }
        Key = @{ tenantId = $TenantId; subjectId = [guid]::NewGuid(); tokenSha256 = (Hash ([Text.Encoding]::UTF8.GetBytes($value))) }
    }
}

$owner = New-Principal $tenant
$reader = New-Principal $tenant
$revoked = New-Principal $tenant
$foreign = New-Principal ([guid]::NewGuid())
@($owner.Key, $reader.Key, $revoked.Key, $foreign.Key) | ConvertTo-Json | Set-Content -LiteralPath $keys -Encoding utf8

$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
}
finally { $listener.Stop() }

function Start-Isolated([string] $Name, [string] $Storage, [string] $Credentials) {
    $launch = @{
        FilePath = $server; ArgumentList = @('--urls', $origin); PassThru = $true
        Environment = @{
            JALIUM_WORKS_SERVICE_KEYS = $Credentials; JALIUM_WORKS_SERVICE_DATA = $Storage
            JALIUM_WORKS_WORKER = $worker; Logging__LogLevel__Default = 'Warning'
        }
        RedirectStandardOutput = (Join-Path $run "$Name.out")
        RedirectStandardError = (Join-Path $run "$Name.err")
    }
    if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
    if ($server.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $launch.FilePath = 'dotnet'
        $launch.ArgumentList = ('"{0}" --urls {1}' -f $server, $origin)
    }
    $child = Start-Process @launch
    for ($i = 0; $i -lt 80 -and !$child.HasExited; $i++) {
        try {
            if ((Invoke-RestMethod -Uri "$origin/healthz" -TimeoutSec 2).status -eq 'ready') { return $child }
        }
        catch { Start-Sleep -Milliseconds 80 }
    }
    Stop-Isolated $child
    throw 'The isolated service did not start.'
}

function Stop-Isolated($Child) {
    if ($Child -and !$Child.HasExited) {
        Stop-Process -Id $Child.Id
        $Child.WaitForExit()
    }
}

function Run-Local([string] $Exe, [string[]] $Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Exe
    if ($Exe.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $info.FileName = 'dotnet'
        $info.ArgumentList.Add($Exe)
    }
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $child = [Diagnostics.Process]::Start($info)
    try {
        $output = $child.StandardOutput.ReadToEndAsync()
        $errorText = $child.StandardError.ReadToEndAsync()
        if (!$child.WaitForExit(30000)) { $child.Kill(); throw 'A local command exceeded the test budget.' }
        @{ Code = $child.ExitCode; Output = $output.GetAwaiter().GetResult(); ErrorText = $errorText.GetAwaiter().GetResult() }
    }
    finally { $child.Dispose() }
}

function Expect-Command([string[]] $Arguments, [int] $Code, [string] $Marker) {
    $result = Run-Local $server $Arguments
    if ($result.Code -ne $Code -or ($result.Output + $result.ErrorText) -notmatch $Marker) {
        throw "Expected command $Code/$Marker, received $($result.Code) $($result.Output)$($result.ErrorText)"
    }
}

function Request([string] $Url, [string] $Method, $Principal, $Payload, [int] $Expected = 200) {
    $parameters = @{ Uri = $Url; Method = $Method; Headers = $Principal.Headers; SkipHttpErrorCheck = $true; TimeoutSec = 20 }
    if ($null -ne $Payload) {
        $parameters.ContentType = 'application/json'
        $parameters.Body = $Payload | ConvertTo-Json -Depth 12 -Compress
    }
    $response = Invoke-WebRequest @parameters
    if ([int]$response.StatusCode -ne $Expected) { throw "Expected HTTP $Expected, received $($response.StatusCode) for $Method $Url." }
    $response
}

function Get-Json([string] $Url, $Principal = $owner) { (Request $Url Get $Principal $null).Content | ConvertFrom-Json }
function Post-Json([string] $Url, $Payload) { (Request $Url Post $owner $Payload).Content | ConvertFrom-Json }
function Get-Files([string] $ArchivePath) {
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try { @($archive.Entries | ForEach-Object FullName) }
    finally { $archive.Dispose() }
}
function Download-Hash([string] $Url, [string] $Path) {
    Invoke-WebRequest -Uri $Url -Headers $owner.Headers -TimeoutSec 20 -OutFile $Path
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$child = $null
try {
    Write-Output "Service backup scratch $run"
    $child = Start-Isolated 'source' $store $keys
    Expect-Command @('backup', '--data', $store, '--output', $bundle, '--keys', $keys) 2 'BACKUP_STORE_BUSY'
    if (Test-Path -LiteralPath $bundle) { throw 'A backup was exposed from the live store.' }
    Expect-Command @('backup', '--data', $store, '--output', (Join-Path $store 'nested.zip')) 2 'BACKUP_PATH_OVERLAP'
    'Unrelated private application file.' | Set-Content -LiteralPath (Join-Path $store 'unrelated.secret')
    $bytes = [Text.Encoding]::UTF8.GetBytes('Backup fixture overview for asset recovery')
    $headers = $owner.Headers.Clone()
    $headers['X-Works-Filename'] = 'recovery-fixture.txt'
    $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $credentials = @{ Uri = "$origin/v1/documents"; Method = 'Post'; Headers = $headers; Body = $bytes
        ContentType = 'application/octet-stream'; TimeoutSec = 20 }
    $document = Invoke-RestMethod @credentials
    $url = "$origin/v1/documents/$($document.id)"
    $query = Post-Json "$origin/v1/documents/search" @{ text = 'Backup fixture'; documentId = $document.id }
    $paragraph = $query.hits[0].location.targetId

    $pngText = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg=='
    $png = [Convert]::FromBase64String($pngText)
    $pngHash = Hash $png
    $assetDigest = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("raster$([char]0)$pngHash"))
    $asset = [guid]::new([byte[]]$assetDigest[0..15])
    $revisionKey = [guid]::NewGuid()
    $edit = @{ baseRevision = 0; idempotencyKey = $revisionKey; edits = @(
        @{ type = 'setPageSetup'; page = @{ width = 612; height = 792; left = 48; top = 48; right = 48; bottom = 48 } },
        @{ type = 'setParagraphPicture'; paragraphId = $paragraph; offset = 6
           picture = @{ id = [guid]::NewGuid(); assetId = $asset; width = 40; height = 40; alternateText = 'Restorable asset' }
           asset = @{ id = $asset; format = 0; pixelWidth = 1; pixelHeight = 1; bytes = $pngText } }
    ) }
    $edited = Post-Json "$url/commands" $edit
    if ($edited.revision -ne 1) { throw 'The image and page setup revision did not commit.' }
    Post-Json "$url/shares" @{ subjectId = $reader.Key.subjectId; role = 'Reader' } | Out-Null
    Post-Json "$url/shares" @{ subjectId = $revoked.Key.subjectId; role = 'Editor' } | Out-Null
    Request "$url/shares/$($revoked.Key.subjectId)" Delete $owner $null 204 | Out-Null
    $inbox = Get-Json "$origin/v1/inbox" $reader
    $invite = $inbox.items | Where-Object { $_.documentId -eq $document.id -and $_.kind -eq 'DocumentShared' }
    if (@($invite).Count -ne 1) { throw 'The invitation did not enter the authorized inbox.' }
    Request "$origin/v1/inbox/read" Post $reader @{ ids = @($invite.id) } | Out-Null
    Request "$origin/v1/inbox/preferences" Put $reader @{
        baseVersion = $inbox.preferencesVersion; preferences = @{ documentShares = $true; reviewMentions = $false }
    } | Out-Null
    $headers['X-Works-Filename'] = 'review-task-fixture.txt'
    $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $taskDocument = Invoke-RestMethod @credentials
    $taskUrl = "$origin/v1/documents/$($taskDocument.id)"
    Post-Json "$taskUrl/shares" @{ subjectId = $reader.Key.subjectId; role = 'Reader' } | Out-Null
    $link = Post-Json "$taskUrl/links" @{ audience = 1; access = 1; expiresAt = [datetimeoffset]::UtcNow.AddHours(1) }
    $opened = Post-Json "$origin/v1/shared/open" @{ key = $link.key }
    $shared = @{ Headers = @{ Authorization = 'Bearer ' + $opened.ticket } }
    $reviewUrl = "$origin/v1/shared/review"
    $review = Get-Json $reviewUrl $shared
    $body = 'Retain the discussion with the restoration task.'
    Request $reviewUrl Post $shared @{
        baseRevision = $review.revision; targetId = $review.target.id; body = $body; idempotencyKey = [guid]::NewGuid()
    } | Out-Null
    $review = Get-Json $reviewUrl $shared
    $task = (Request "$reviewUrl/tasks" Post $shared @{
        baseRevision = $review.revision; idempotencyKey = [guid]::NewGuid(); title = 'Check restored document'
        anchor = @{ position = $review.position; targetId = $review.target.id; threadId = $review.messages[0].threadId }
        assigneeId = $reader.Key.subjectId
    }).Content | ConvertFrom-Json
    Request "$origin/v1/review-tasks/$($taskDocument.id)/$($task.id)/state" Post $reader @{
        baseVersion = $task.version; completed = $true
    } | Out-Null
    $approvalsUrl = "$taskUrl/approvals"
    $approval = Post-Json $approvalsUrl @{
        baseRevision = $review.revision; idempotencyKey = [guid]::NewGuid(); title = 'Approve restored revision'
        approvers = @($reader.Key.subjectId)
    }
    $decision = (Request "$approvalsUrl/$($approval.id)/decision" Post $reader @{
        baseVersion = $approval.version; idempotencyKey = [guid]::NewGuid(); action = 1; note = 'Checked frozen content.'
    }).Content | ConvertFrom-Json
    if ($decision.status -ne 1 -or !$decision.isCurrent) { throw 'The frozen revision did not receive approval.' }
    $event = (Get-Json "$url/audit").events | Where-Object { $_.operation -eq 'EditDocument' -and $_.httpStatus -eq 200 }
    if (@($event).Count -ne 1) { throw 'The original audit event was unavailable.' }

    $headers['X-Works-Filename'] = 'sync-conflict-fixture.txt'
    $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $syncDocument = Invoke-RestMethod @credentials
    $syncUrl = "$origin/v1/documents/$($syncDocument.id)"
    $localRevision = Post-Json "$syncUrl/commands" @{
        baseRevision = 0; idempotencyKey = [guid]::NewGuid()
        edits = @(@{ type = 'setPageSetup'; page = @{ width = 520; height = 700 } })
    }
    $localArtifact = Join-Path $run 'offline input.jwork'
    $localHash = Download-Hash "$syncUrl/artifact?revision=$($localRevision.revision)" $localArtifact
    $localBytes = [IO.File]::ReadAllBytes($localArtifact)
    $head = Post-Json "$syncUrl/commands" @{
        baseRevision = $localRevision.revision; idempotencyKey = [guid]::NewGuid()
        edits = @(@{ type = 'setPageSetup'; page = @{ width = 600; height = 760 } })
    }
    $uploads = "$origin/v1/documents/uploads"
    $uploadRequest = @{
        key = [guid]::NewGuid()
        source = @{ name = 'offline input.jwork'; bytes = $localBytes.Length; sha256 = $localHash }
        revisionTarget = @{ documentId = $syncDocument.id; baseRevision = 0; baseSha256 = $syncDocument.currentVersion.sha256 }
    }
    $upload = Post-Json $uploads $uploadRequest
    $uploadHeaders = $owner.Headers.Clone()
    $uploadHeaders['X-Works-Chunk-Sha256'] = $localHash
    Invoke-RestMethod "$uploads/$($upload.id)/chunks/0" -Headers $uploadHeaders -Method Put -ContentType 'application/octet-stream' -Body $localBytes | Out-Null
    $conflict = Post-Json "$uploads/$($upload.id)/complete-revision" $uploadRequest
    $conflictNotice = (Get-Json "$origin/v1/inbox").items | Where-Object { $_.documentId -eq $conflict.documentId -and $_.kind -eq 'SyncConflict' }
    if (!$conflict.isConflictCopy -or $conflict.version.sha256 -ne $localHash -or @($conflictNotice).Count -ne 1 -or
        $conflictNotice.conflict.kind -ne 1 -or $conflictNotice.conflict.baseRevision -ne 0 -or
        $conflictNotice.conflict.comparedRevision -ne $head.revision) { throw 'The offline conflict copy and its private notice did not commit.' }
    Post-Json "$origin/v1/inbox/read" @{ ids = @($conflictNotice.id) } | Out-Null

    $jobHeaders = $owner.Headers.Clone()
    $jobHeaders['X-Works-Filename'] = 'job-fixture.txt'
    $jobHeaders['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $jobUpload = @{ Uri = "$origin/v1/render-jobs?format=Pdf"; Method = 'Post'; Headers = $jobHeaders; Body = $bytes
        ContentType = 'application/octet-stream'; TimeoutSec = 20 }
    $job = Invoke-RestMethod @jobUpload
    $jobUrl = "$origin/v1/jobs/$($job.id)"
    for ($i = 0; $i -lt 100; $i++) {
        $terminal = Get-Json $jobUrl
        if ($terminal.state -notin @('Queued', 'Running')) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($terminal.state -ne 'Succeeded' -or $terminal.pageCount -ne 1) { throw 'The source conversion did not succeed.' }

    $pngHeaders = $jobHeaders.Clone()
    $pngHeaders['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $pngUpload = $jobUpload.Clone()
    $pngUpload.Uri = "$origin/v1/render-jobs/png?page=1&dpi=96&crop=0,0,72,72&background=White"
    $pngUpload.Headers = $pngHeaders
    $pngJob = Invoke-RestMethod @pngUpload
    $pngUrl = "$origin/v1/jobs/$($pngJob.id)"
    for ($i = 0; $i -lt 100; $i++) {
        $pngBeforeBackup = Get-Json $pngUrl
        if ($pngBeforeBackup.state -notin @('Queued', 'Running')) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($pngBeforeBackup.state -notin @('Succeeded', 'SucceededWithWarnings') -or
        $pngBeforeBackup.pngPage.pixelWidth -ne 96 -or $pngBeforeBackup.pngPage.pixelHeight -ne 96 -or
        (Download-Hash "$pngUrl/artifact" (Join-Path $run 'original-render.png')) -ne $pngBeforeBackup.sha256) {
        throw 'The source PNG conversion did not preserve its receipt or artifact.'
    }

    $validationHeaders = $jobHeaders.Clone()
    $validationHeaders['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $validationHeaders['X-Works-Filename'] = 'header-only.pdf'
    $validationUpload = $jobUpload.Clone()
    $validationUpload.Uri = "$origin/v1/validation-jobs"
    $validationUpload.Headers = $validationHeaders
    $validationUpload.Body = [Text.Encoding]::ASCII.GetBytes("%PDF-1.7`n")
    $validationJob = Invoke-RestMethod @validationUpload
    $validationUrl = "$origin/v1/jobs/$($validationJob.id)"
    for ($i = 0; $i -lt 100; $i++) {
        $validationBeforeBackup = Get-Json $validationUrl
        if ($validationBeforeBackup.state -notin @('Queued', 'Running')) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($validationBeforeBackup.state -ne 'SucceededWithWarnings' -or
        $validationBeforeBackup.validation.status -ne 'Invalid' -or
        (Download-Hash "$validationUrl/artifact" (Join-Path $run 'original-validation.json')) -ne $validationBeforeBackup.sha256) {
        throw 'The source validation did not preserve its document findings or artifact.'
    }

    Stop-Isolated $child
    $child = $null
    $publicConfig = Join-Path $run 'backup without principals.zip'
    Expect-Command @('backup', '--data', $store, '--output', $publicConfig) 0 'SERVICE_BACKUP_CREATED'
    if ('configuration/principals.json' -in (Get-Files $publicConfig)) { throw 'A default backup contained principal configuration.' }
    Expect-Command @('backup', '--data', $store, '--output', $bundle, '--keys', $keys) 0 'SERVICE_BACKUP_CREATED'
    $entries = Get-Files $bundle
    $inboxPath = 'documents/{0:N}/inbox/{1:N}.json' -f $reader.Key.tenantId, $reader.Key.subjectId
    $pngArtifactPath = '{0:N}/{1:N}/result-{2}.png' -f $owner.Key.tenantId, ([guid]$pngJob.id), $pngBeforeBackup.attempt
    $validationArtifactPath = '{0:N}/{1:N}/result-{2}.json' -f $owner.Key.tenantId, ([guid]$validationJob.id), $validationBeforeBackup.attempt
    if ($validationArtifactPath -notin $entries -or $pngArtifactPath -notin $entries -or $inboxPath -notin $entries -or 'configuration/principals.json' -notin $entries -or 'audit/integrity.key' -notin $entries -or
        'unrelated.secret' -in $entries -or '.queue.lock' -in $entries -or 'manifest.json' -notin $entries) {
        throw 'Backup inventory leaked unrelated files or omitted required recovery state.'
    }
    $bundleHash = (Get-FileHash -LiteralPath $bundle -Algorithm SHA256).Hash
    Expect-Command @('backup', '--data', $store, '--output', $bundle) 2 'BACKUP_DESTINATION_EXISTS'
    Expect-Command @('restore', '--backup', $bundle, '--data', $store) 2 'BACKUP_DESTINATION_EXISTS'
    if ((Get-FileHash -LiteralPath $bundle -Algorithm SHA256).Hash -ne $bundleHash) { throw 'An existing backup was changed.' }
    $jobInput = Get-ChildItem -LiteralPath $store -Recurse -File -Filter 'input.txt' | Select-Object -First 1
    $hiddenInput = Join-Path $run 'temporarily missing input.txt'
    Move-Item -LiteralPath $jobInput.FullName -Destination $hiddenInput
    try {
        $incomplete = Join-Path $run 'incomplete checkpoint.zip'
        Expect-Command @('backup', '--data', $store, '--output', $incomplete) 2 'BACKUP_REFERENCE_MISSING'
        if (Test-Path -LiteralPath $incomplete) { throw 'An incomplete checkpoint was published.' }
    }
    finally { Move-Item -LiteralPath $hiddenInput -Destination $jobInput.FullName }

    $broken = Join-Path $run 'corrupt checkpoint.zip'
    Copy-Item -LiteralPath $bundle -Destination $broken
    $archive = [IO.Compression.ZipFile]::Open($broken, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.Entries | Where-Object { $_.FullName.EndsWith('.snapshot') } | Select-Object -First 1
        $stream = $entry.Open()
        try {
            $firstByte = $stream.ReadByte()
            $stream.Position = 0
            $stream.WriteByte($firstByte -bxor 1)
        }
        finally { $stream.Dispose() }
    }
    finally { $archive.Dispose() }
    $failedRoot = Join-Path $run 'must not be published'
    Expect-Command @('restore', '--backup', $broken, '--data', $failedRoot) 2 'BACKUP_INVALID_DATA'
    if (Test-Path -LiteralPath $failedRoot) { throw 'Corrupt recovery published a destination.' }
    if (@(Get-ChildItem -LiteralPath $run -Force -Filter '.works-restore-*').Count -gt 0) { throw 'Corrupt recovery left staging data.' }

    Expect-Command @('restore', '--backup', $bundle, '--data', $restored) 0 'SERVICE_RESTORE_VERIFIED'
    $restoredKeys = Join-Path $restored 'configuration/principals.json'
    if ((Get-FileHash -LiteralPath $restoredKeys).Hash -ne (Get-FileHash -LiteralPath $keys).Hash) { throw 'Principal configuration changed during restore.' }
    $child = Start-Isolated 'restored' $restored $restoredKeys
    $state = Get-Json $url $reader
    if ($state.role -ne 'Reader' -or $state.currentVersion.revision -ne 1) { throw 'Active share or selected revision changed during restore.' }
    Request "$url/artifact" Get $revoked $null 404 | Out-Null
    Request "$url/audit" Get $reader $null 403 | Out-Null
    Request $url Get $foreign $null 404 | Out-Null
    $restoredInbox = Get-Json "$origin/v1/inbox" $reader
    if ($restoredInbox.preferences.reviewMentions -ne $false -or $restoredInbox.preferences.reviewTasks -ne $true -or
        $restoredInbox.preferences.approvals -ne $true -or $restoredInbox.preferences.syncConflicts -ne $true -or
        @($restoredInbox.items | Where-Object { $_.id -eq $invite.id -and $_.isRead }).Count -ne 1) {
        throw 'Restored inbox preferences or read notification changed.'
    }
    $recoveredTasks = Get-Json "$origin/v1/review-tasks?completed=true&reveal=$($task.id)" $reader
    $recoveredTask = $recoveredTasks.tasks | Where-Object { $_.id -eq $task.id }
    if (@($recoveredTask).Count -ne 1 -or $recoveredTask.version -ne 1 -or $null -eq $recoveredTask.completedAt -or
        $recoveredTask.source.revision -ne $review.revision -or $recoveredTask.source.excerpt -ne $body -or
        @($restoredInbox.items | Where-Object { $_.reviewTaskId -eq $task.id }).Count -ne 1) {
        throw 'Restored review task status, original context or assignment notification changed.'
    }
    $restoredApproval = (Get-Json $approvalsUrl $reader).approvals | Where-Object { $_.id -eq $approval.id }
    if (@($restoredApproval).Count -ne 1 -or $restoredApproval.status -ne 1 -or !$restoredApproval.isCurrent -or
        $restoredApproval.sha256 -ne $approval.sha256 -or $restoredApproval.revision -ne $review.revision -or
        $restoredApproval.stages[0].note -ne 'Checked frozen content.' -or
        @($restoredInbox.items | Where-Object { $_.approvalId -eq $approval.id -and $_.kind -eq 'ApprovalRequested' }).Count -ne 1 -or
        @((Get-Json "$origin/v1/inbox").items | Where-Object { $_.approvalId -eq $approval.id -and $_.kind -eq 'ApprovalDecided' }).Count -ne 1) {
        throw 'Restored approval, decision history or approval notices changed.'
    }
    $conflictUrl = "$origin/v1/documents/$($conflict.documentId)"
    $restoredConflict = (Get-Json "$origin/v1/inbox").items | Where-Object { $_.id -eq $conflictNotice.id }
    if (@($restoredConflict).Count -ne 1 -or !$restoredConflict.isRead -or $restoredConflict.revision -ne 0 -or
        $restoredConflict.conflict.comparedRevision -ne $head.revision -or
        (Download-Hash "$conflictUrl/artifact?revision=0" (Join-Path $run 'restored offline copy.jwork')) -ne $localHash) {
        throw 'The restored conflict copy or its private notification changed.'
    }
    Request $conflictUrl Get $reader $null 404 | Out-Null
    $history = Get-Json "$url/versions" $reader
    if ($history.versions.Count -ne 2 -or $history.versions[1].sha256 -ne $edited.sha256 -or
        (Post-Json "$url/commands" $edit).revision -ne 1) { throw 'History or edit idempotency changed.' }
    $original = Join-Path $run 'opened-original.txt'
    $native = Join-Path $run 'opened-edited.jwork'
    if ((Download-Hash "$url/versions/0/artifact" $original) -ne (Hash $bytes) -or
        (Download-Hash "$url/artifact" $native) -ne $edited.sha256) { throw 'Restored document versions changed bytes.' }
    $inspect = Run-Local $worker @('inspect', $native)
    if ($inspect.Code -ne 0 -or ($inspect.Output | ConvertFrom-Json).content.page.width -ne 612) { throw 'Restored native document could not be opened.' }
    $docx = Join-Path $run 'opened-with-asset.docx'
    $converted = Run-Local $worker @('convert', $native, $docx)
    if ($converted.Code -ne 0) { throw 'Restored native document could not be converted.' }
    $checkAsset = [IO.Compression.ZipFile]::OpenRead($docx)
    try {
        $image = $checkAsset.Entries | Where-Object { $_.FullName -like 'word/media/*' } | Select-Object -First 1
        if (!$image) { throw 'The restored inline image was unavailable.' }
        $content = $image.Open()
        try {
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($content)) -ne $pngHash) { throw 'Restored inline image bytes changed.' }
        }
        finally { $content.Dispose() }
    }
    finally { $checkAsset.Dispose() }

    $completed = Get-Json $jobUrl
    $repeated = Invoke-RestMethod @jobUpload
    if ($completed.state -ne 'Succeeded' -or $repeated.id -ne $job.id -or
        (Download-Hash "$jobUrl/artifact" (Join-Path $run 'opened-conversion.pdf')) -ne $terminal.sha256) {
        throw 'Restored conversion job, idempotency or artifact changed.'
    }
    $pngRestored = Get-Json $pngUrl
    $pngRepeated = Invoke-RestMethod @pngUpload
    if ($pngRestored.state -ne $pngBeforeBackup.state -or $pngRepeated.id -ne $pngJob.id -or
        ($pngRestored.pngPage | ConvertTo-Json -Depth 5 -Compress) -cne ($pngBeforeBackup.pngPage | ConvertTo-Json -Depth 5 -Compress) -or
        !$pngRestored.pngEnvironment.fontManifestComplete -or
        ($pngRestored.pngEnvironment | ConvertTo-Json -Depth 9 -Compress) -cne
            ($pngBeforeBackup.pngEnvironment | ConvertTo-Json -Depth 9 -Compress) -or
        (Download-Hash "$pngUrl/artifact" (Join-Path $run 'restored-render.png')) -ne $pngBeforeBackup.sha256) {
        throw 'Restored PNG job, idempotency, receipt or artifact changed.'
    }
    $pngReplayHeaders = $owner.Headers.Clone()
    $pngReplayHeaders['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $pngReplay = Invoke-RestMethod -Uri "$pngUrl/replay" -Method Post -Headers $pngReplayHeaders -TimeoutSec 20
    for ($i = 0; $i -lt 100; $i++) {
        $restoredReplay = Get-Json "$origin/v1/jobs/$($pngReplay.id)"
        if ($restoredReplay.state -notin @('Queued', 'Running')) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($restoredReplay.state -ne $pngBeforeBackup.state -or $restoredReplay.replayedFromJobId -ne $pngJob.id -or
        $restoredReplay.sha256 -ne $pngBeforeBackup.sha256 -or
        $restoredReplay.pngEnvironment.pixelSha256 -ne $pngBeforeBackup.pngEnvironment.pixelSha256) {
        throw 'The restored PNG environment could not produce the same replay artifact.'
    }
    Write-Output 'WORKS_SERVICE_BACKUP_PNG_OK'
    $validationRestored = Get-Json $validationUrl
    $validationRepeated = Invoke-RestMethod @validationUpload
    if ($validationRestored.state -ne $validationBeforeBackup.state -or $validationRepeated.id -ne $validationJob.id -or
        ($validationRestored.validation | ConvertTo-Json -Depth 5 -Compress) -cne ($validationBeforeBackup.validation | ConvertTo-Json -Depth 5 -Compress) -or
        (Download-Hash "$validationUrl/artifact" (Join-Path $run 'restored-validation.json')) -ne $validationBeforeBackup.sha256) {
        throw 'Restored document validation changed its verdict, findings, idempotency or artifact.'
    }
    Write-Output 'WORKS_SERVICE_BACKUP_VALIDATION_OK'
    $audit = Get-Json "$($url)/audit?limit=100"
    if ($audit.integrity -ne 'HMAC-SHA256' -or @($audit.events | Where-Object { $_.id -eq $event.id -and $_.traceId -eq $event.traceId }).Count -ne 1) {
        throw 'Restored audit event identity or integrity changed.'
    }
    $runtime = Get-Json "$origin/v1/diagnostics"
    @{
        version = $runtime.serviceVersion; runtime = $runtime.runtimeKind; files = $entries.Count - 1
        liveBackupRejected = $true; preexistingDestinationProtected = $true; brokenCheckpointRejected = $true; missingBlobRejected = $true
        principalConfigOptIn = $true; revisions = 2; aclRestored = $true; assetIdentical = $true
        jobAndArtifactRestored = $true; auditIntegrityRestored = $true; digest = $bundleHash
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    Write-Output 'Verified cold service backup and fresh-root restore with live HTTP, ACL, artifact, inbox, review task, approval, conflict and audit proofs.'
}
finally { Stop-Isolated $child }
