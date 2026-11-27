[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
$worker = (Resolve-Path -LiteralPath $WorkerPath).Path
$run = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory ('service-audit-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$keyFile = Join-Path $run 'keys.json'
$data = Join-Path $run 'private-test-path'
$tenant = [guid]::NewGuid()

function New-Principal([guid] $TenantId) {
    $token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($token)))
    @{
        Headers = @{ Authorization = 'Bearer ' + $token }; RawToken = $token
        Key = @{ tenantId = $TenantId; subjectId = [guid]::NewGuid(); tokenSha256 = $digest }
    }
}

$owner = New-Principal $tenant
$editor = New-Principal $tenant
$foreign = New-Principal ([guid]::NewGuid())
@($owner.Key, $editor.Key, $foreign.Key) | ConvertTo-Json | Set-Content -LiteralPath $keyFile -Encoding utf8
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
}
finally { $listener.Stop() }

function Start-ProofServer([string] $Name) {
    $launch = @{
        FilePath = $server; ArgumentList = @('--urls', $origin); PassThru = $true
        Environment = @{
            JALIUM_WORKS_SERVICE_KEYS = $keyFile; JALIUM_WORKS_SERVICE_DATA = $data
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
    for ($attempt = 0; $attempt -lt 80 -and !$child.HasExited; $attempt++) {
        try {
            if ((Invoke-RestMethod -Uri "$origin/healthz" -TimeoutSec 2).status -eq 'ready') { return $child }
        }
        catch { Start-Sleep -Milliseconds 80 }
    }
    Stop-ProofServer $child
    throw "The isolated service did not start at $run."
}

function Stop-ProofServer($Child) {
    if ($Child -and !$Child.HasExited) {
        Stop-Process -Id $Child.Id
        $Child.WaitForExit()
    }
}

function Request([string] $Uri, [string] $Method, $Principal, $Body, [int] $Status = 200, [string] $Code) {
    $parameters = @{ Uri = $Uri; Method = $Method; SkipHttpErrorCheck = $true; TimeoutSec = 20 }
    if ($Principal) { $parameters.Headers = $Principal.Headers }
    if ($null -ne $Body) {
        $parameters.ContentType = 'application/json'
        $parameters.Body = $Body | ConvertTo-Json -Depth 12 -Compress
    }
    $response = Invoke-WebRequest @parameters
    if ([int]$response.StatusCode -ne $Status) { throw "Expected status $Status, returned $($response.StatusCode) for $Method $Uri." }
    if ($Code -and ($response.Content | ConvertFrom-Json).code -ne $Code) { throw "Expected $Code for $Method $Uri." }
    $response
}

function Import-SyntheticDocument([string] $Name, [string] $Content) {
    $headers = $owner.Headers.Clone()
    $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $headers['X-Works-Filename'] = [uri]::EscapeDataString($Name)
    Invoke-RestMethod -Uri "$origin/v1/documents" -Method Post -Headers $headers -ContentType 'application/octet-stream' `
        -Body ([Text.Encoding]::UTF8.GetBytes($Content)) -TimeoutSec 25
}

function Get-Audit($Url, $Principal = $owner) {
    (Request $Url Get $Principal $null).Content | ConvertFrom-Json
}

function Expect-Single($Values, [string] $Label) {
    $list = @($Values)
    if ($list.Count -ne 1 -or $null -eq $list[0]) { throw "Expected one $Label." }
    $list[0]
}

$process = $null
try {
    Write-Output "Service audit scratch $run"
    $process = Start-ProofServer 'first'
    $privateFilename = 'AuditSensitiveFilename.txt'
    $privateBody = 'AuditSensitiveContent from a generated fixture.'
    $privateQuery = 'AuditSearchProbe'
    $privateComment = 'AuditSensitiveComment from a generated fixture.'
    $document = Import-SyntheticDocument $privateFilename $privateBody
    $unrelated = Import-SyntheticDocument 'AuditUnrelatedFilename.txt' 'Unrelated synthetic document.'
    $doc = "$origin/v1/documents/$($document.id)"
    $audit = "$doc/audit"
    Request $audit Get $null $null 401 'AUTH_REQUIRED' | Out-Null
    Request $audit Get $foreign $null 404 'DOCUMENT_NOT_FOUND' | Out-Null
    Request "$doc/shares" Post $owner @{ subjectId = $editor.Key.subjectId; role = 'Editor' } | Out-Null
    Request $audit Get $editor $null 403 'PERMISSION_DENIED' | Out-Null
    Request "$doc/artifact" Get $editor $null | Out-Null

    $hit = (Request "$origin/v1/documents/search" Post $editor @{ documentId = $document.id; text = 'AuditSensitiveContent' }
    ).Content | ConvertFrom-Json
    $paragraph = (Expect-Single $hit.hits 'document match').location.targetId
    Request "$origin/v1/documents/search" Post $editor @{ documentId = $document.id; text = $privateQuery } | Out-Null
    $edit = @{
        type = 'addTextComment'; threadId = [guid]::NewGuid(); paragraphId = $paragraph; start = 0; length = 5
        message = @{ id = [guid]::NewGuid(); author = 'AuditSensitiveAuthor'; body = $privateComment; mentions = @() }
    }
    $result = (Request "$doc/commands" Post $editor @{ baseRevision = 0; idempotencyKey = [guid]::NewGuid(); edits = @($edit) }
    ).Content | ConvertFrom-Json
    if ($result.revision -ne 1) { throw 'The proof edit did not commit.' }
    $conflict = Request "$doc/versions/restore" Post $owner @{ baseRevision = 0; sourceRevision = 0; idempotencyKey = [guid]::NewGuid() } 409 'REVISION_CONFLICT'
    $conflictTrace = [guid](@($conflict.Headers['X-Works-Trace-Id'])[0])
    if ([guid]($conflict.Content | ConvertFrom-Json).traceId -ne $conflictTrace) { throw 'HTTP and JSON trace identifiers differ.' }
    $restored = (Request "$doc/versions/restore" Post $owner @{ baseRevision = 1; sourceRevision = 0; idempotencyKey = [guid]::NewGuid() }
    ).Content | ConvertFrom-Json
    if ($restored.revision -ne 2) { throw 'The proof restore did not commit.' }
    Request "$doc/shares/$($editor.Key.subjectId)" Delete $owner $null 204 | Out-Null
    Request "$doc/artifact" Get $editor $null 404 'DOCUMENT_NOT_FOUND' | Out-Null
    Request $audit Get $editor $null 404 'DOCUMENT_NOT_FOUND' | Out-Null

    $page = Get-Audit "$($audit)?limit=100"
    if ($page.integrity -ne 'HMAC-SHA256' -or $page.retentionDays -lt 1 -or @($page.events).Count -lt 15 -or
        @($page.events | Where-Object { $_.documentId -ne $document.id }).Count -ne 0) { throw 'Document audit scope or integrity metadata is wrong.' }
    $grant = Expect-Single ($page.events | Where-Object { $_.operation -eq 'GrantDocumentAccess' -and $_.httpStatus -eq 200 }) 'grant'
    if ($grant.actorId -ne $owner.Key.subjectId -or $grant.relatedSubjectId -ne $editor.Key.subjectId -or $grant.grantedRole -ne 'Editor' -or
        $grant.revision -ne 0) { throw 'Document grant audit was incomplete.' }
    $restore = Expect-Single ($page.events | Where-Object { $_.operation -eq 'RestoreDocument' -and $_.httpStatus -eq 200 }) 'restore'
    if ($restore.revision -ne 2) { throw 'Audit did not include the completed restore revision.' }
    $denied = Expect-Single ($page.events | Where-Object {
        $_.operation -eq 'DownloadDocument' -and $_.actorId -eq $editor.Key.subjectId -and $_.httpStatus -eq 404
    }) 'revoked export rejection'
    if ($denied.diagnosticCode -ne 'DOCUMENT_NOT_FOUND' -or $null -ne $denied.revision) { throw 'Rejected download leaked a revision or missed its code.' }
    $correlation = Expect-Single ($page.events | Where-Object {
        [guid]$_.traceId -eq $conflictTrace -and $_.httpStatus -eq 409 -and $_.stage -eq 'Responded'
    }) 'trace-correlated conflict'
    if ($correlation.diagnosticCode -ne 'REVISION_CONFLICT') { throw 'Failure code was lost from the audit log.' }
    $first = Get-Audit "$($audit)?limit=2"
    $second = Get-Audit "$($audit)?limit=2&after=$($first.nextCursor)"
    if (!$first.nextCursor -or @($first.events | Where-Object { $_.id -in $second.events.id }).Count -gt 0) { throw 'Audit paging repeated entries.' }
    Request "$origin/v1/documents/$($unrelated.id)/audit?after=$($first.nextCursor)" Get $owner $null 410 'AUDIT_CURSOR_EXPIRED' | Out-Null

    $jobHeaders = $owner.Headers.Clone()
    $jobHeaders['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $jobHeaders['X-Works-Filename'] = 'AuditSensitiveWorkerFilename.docx'
    $jobRequest = @{ Uri = "$origin/v1/render-jobs?format=Text"; Headers = $jobHeaders; Method = 'Post'
        ContentType = 'application/octet-stream'; Body = [byte[]]@(80, 75, 3, 4, 0, 255, 0, 255); TimeoutSec = 20 }
    $submitted = Invoke-WebRequest @jobRequest
    if ([int]$submitted.StatusCode -ne 202) { throw 'The synthetic conversion did not enter the queue.' }
    $job = $submitted.Content | ConvertFrom-Json
    $workerTrace = [guid](@($submitted.Headers['X-Works-Trace-Id'])[0])
    for ($i = 0; $i -lt 80; $i++) {
        $workerDiagnostics = Get-Audit "$origin/v1/diagnostics"
        $workerFailure = $workerDiagnostics.events | Where-Object { [guid]$_.traceId -eq $workerTrace -and $_.stage -eq 'WorkerFailed' }
        if ($workerFailure) { break }
        Start-Sleep -Milliseconds 100
    }
    $status = Get-Audit "$origin/v1/jobs/$($job.id)"
    if (!$workerFailure -or $workerFailure.diagnosticCode -ne 'WORKER_INPUT_FAILED' -or
        $workerDiagnostics.failedConversions -lt 1 -or $status.state -ne 'Failed' -or [guid]$status.error.traceId -ne $workerTrace) {
        throw 'Job failure did not correlate the worker stage, public error and submission trace.'
    }
    Expect-Single ($workerDiagnostics.events | Where-Object { [guid]$_.traceId -eq $workerTrace -and $_.stage -eq 'WorkerStarted' }) 'start stage' | Out-Null

    $preview = Get-Audit "$origin/v1/diagnostics"
    $export = Request "$origin/v1/diagnostics?download=true" Get $owner $null
    if (($export.Headers['Content-Disposition'] -join '') -notmatch 'attachment; filename="jalium-works-diagnostics.json"') { throw 'Diagnostics were not downloadable.' }
    $diagnostics = $export.Content | ConvertFrom-Json
    if ($preview.schemaVersion -ne 1 -or $diagnostics.schemaVersion -ne 1 -or $diagnostics.rejectedRequests -lt 1 -or
        $diagnostics.successfulRequests -lt 1 -or $diagnostics.integrity -ne 'HMAC-SHA256') { throw 'Diagnostics metadata or counts were wrong.' }
    Expect-Single ($diagnostics.events | Where-Object { [guid]$_.traceId -eq $conflictTrace -and $_.diagnosticCode -eq 'REVISION_CONFLICT' }) 'diagnostic trace' | Out-Null
    $foreignSnapshot = Get-Audit "$origin/v1/diagnostics" $foreign
    if (@($foreignSnapshot.events | Where-Object { [guid]$_.traceId -eq $conflictTrace }).Count -gt 0) { throw 'Diagnostics crossed a tenant boundary.' }
    $editorSnapshot = Get-Audit "$origin/v1/diagnostics" $editor
    if (@($editorSnapshot.events | Where-Object { [guid]$_.traceId -eq $conflictTrace }).Count -gt 0) { throw 'Diagnostics crossed a subject boundary.' }

    $ledger = Join-Path (Join-Path $data 'audit') "$($tenant.ToString('N')).json"
    $sensitive = @($privateFilename, $privateBody, $privateQuery, $privateComment, 'AuditSensitiveAuthor', $data, 'private-test-path',
        'AuditSensitiveWorkerFilename.docx', $owner.RawToken, $editor.RawToken, $foreign.RawToken, $owner.Key.tokenSha256,
        'authorization', 'idempotency-key')
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $data 'audit') -Filter '*.json' -File)) {
        $corpus = Get-Content -LiteralPath $file.FullName -Raw
        foreach ($needle in $sensitive) {
            if ($corpus.Contains($needle, [StringComparison]::OrdinalIgnoreCase)) { throw 'The journal contained a field from the sensitive corpus.' }
        }
    }
    foreach ($needle in ($sensitive + @($document.id, $unrelated.id, $job.id, $owner.Key.subjectId, $editor.Key.subjectId, $tenant))) {
        if ($export.Content.Contains([string]$needle, [StringComparison]::OrdinalIgnoreCase)) { throw 'The diagnostic export contained a sensitive identifier.' }
    }
    $export.Content | Set-Content -LiteralPath (Join-Path $run 'diagnostics.json') -Encoding utf8

    Stop-ProofServer $process
    $process = Start-ProofServer 'restart'
    $persisted = Get-Audit "$($audit)?limit=100"
    Expect-Single ($persisted.events | Where-Object { $_.id -eq $correlation.id -and [guid]$_.traceId -eq $conflictTrace }) 'persisted record' | Out-Null

    Stop-ProofServer $process
    $tampered = Get-Content -LiteralPath $ledger -Raw | ConvertFrom-Json
    $tampered.entries[0].revision = 411
    $tampered | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $ledger -Encoding utf8
    $process = Start-ProofServer 'tampered'
    Request $audit Get $owner $null 503 'AUDIT_INTEGRITY_FAILED' | Out-Null
    Request "$origin/v1/diagnostics" Get $owner $null 503 'AUDIT_INTEGRITY_FAILED' | Out-Null
    Request $doc Get $foreign $null 404 'DOCUMENT_NOT_FOUND' | Out-Null

    @{
        service = $server; worker = $worker; managedOrNative = $diagnostics.runtimeKind; serviceVersion = $diagnostics.serviceVersion
        authorization = 'owner, editor, revoked, unauthenticated and foreign tenant'
        traces = 'response, service audit, worker stages and caller diagnostics'
        persistedAfterRestart = $true; modificationRejected = $true; sensitiveCorpusExcluded = $true
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    Write-Output 'Verified durable scoped audit, trace-correlated diagnostics and tamper rejection.'
}
finally { Stop-ProofServer $process }
