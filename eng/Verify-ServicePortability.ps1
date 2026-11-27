[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
$worker = (Resolve-Path -LiteralPath $WorkerPath).Path
$run = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory ('portability-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$store = Join-Path $run 'service-private-storage'
$keys = Join-Path $run 'principal-config.json'
$tenant = [guid]::NewGuid()
function Hash([byte[]] $Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }
function Principal([guid] $TenantId) {
    $secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    @{ Headers = @{ Authorization = 'Bearer ' + $secret }; Secret = $secret
       Key = @{ tenantId = $TenantId; subjectId = [guid]::NewGuid(); tokenSha256 = (Hash ([Text.Encoding]::UTF8.GetBytes($secret))) } }
}
$owner = Principal $tenant
$peer = Principal $tenant
$outsider = Principal ([guid]::NewGuid())
@($owner.Key, $peer.Key, $outsider.Key) | ConvertTo-Json | Set-Content -LiteralPath $keys -Encoding utf8
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try { $listener.Start(); $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)" }
finally { $listener.Stop() }
$start = @{
    FilePath = $server; ArgumentList = @('--urls', $origin); PassThru = $true
    Environment = @{ JALIUM_WORKS_SERVICE_KEYS = $keys; JALIUM_WORKS_SERVICE_DATA = $store
        JALIUM_WORKS_WORKER = $worker; Logging__LogLevel__Default = 'Warning' }
    RedirectStandardOutput = (Join-Path $run 'server.out'); RedirectStandardError = (Join-Path $run 'server.err')
}
if ($IsWindows) { $start.WindowStyle = 'Hidden' }
if ($server.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
    $start.FilePath = 'dotnet'; $start.ArgumentList = ('"{0}" --urls {1}' -f $server, $origin)
}

function Import-Fixture($Principal, [string] $Name, [string] $Text) {
    $headers = $Principal.Headers.Clone()
    $headers['X-Works-Filename'] = [uri]::EscapeDataString($Name)
    $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    $upload = @{ Uri = "$origin/v1/documents"; Method = 'Post'; Headers = $headers; ContentType = 'application/octet-stream'
        Body = [Text.Encoding]::UTF8.GetBytes($Text); TimeoutSec = 25 }
    Invoke-RestMethod @upload
}
function Post-Json([string] $Url, $Principal, $Body) {
    Invoke-RestMethod -Uri $Url -Method Post -Headers $Principal.Headers -ContentType 'application/json' -TimeoutSec 20 -Body (
        $Body | ConvertTo-Json -Depth 12 -Compress)
}
function Export-Bundle($Principal, [guid[]] $Ids, [string] $Path, [int] $Expected = 200) {
    $request = @{ Uri = "$origin/v1/documents/portability"; Method = 'Post'; ContentType = 'application/json'
        Body = (@{ documentIds = $Ids } | ConvertTo-Json -Compress); TimeoutSec = 30; SkipHttpErrorCheck = $true }
    if ($Principal) { $request.Headers = $Principal.Headers }
    if ($Expected -eq 200) { $request.OutFile = $Path; $request.PassThru = $true }
    $response = Invoke-WebRequest @request
    if ([int]$response.StatusCode -ne $Expected) { throw "Expected portability HTTP $Expected, got $($response.StatusCode)." }
    if ($Expected -eq 200 -and ($response.Headers['Content-Disposition'] -join '') -notmatch 'jalium-works-portability.zip') {
        throw 'The bundle was not sent as a download.'
    }
    $response
}
function Read-Entry($Archive, [string] $Name) {
    $entry = $Archive.GetEntry($Name)
    if (!$entry) { throw 'An expected entry is missing.' }
    $content = $entry.Open()
    $memory = [IO.MemoryStream]::new()
    try { $content.CopyTo($memory); return ,$memory.ToArray() }
    finally { $memory.Dispose(); $content.Dispose() }
}
function Read-Index([string] $ArchivePath) {
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try { [Text.Encoding]::UTF8.GetString((Read-Entry $archive 'manifest.json')) | ConvertFrom-Json }
    finally { $archive.Dispose() }
}
function Inspect-File([string] $Path) {
    $result = if ($worker.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) { & dotnet $worker inspect $Path } else { & $worker inspect $Path }
    if ($LASTEXITCODE -ne 0) { throw 'An exported entry could not be reopened.' }
    $result | ConvertFrom-Json
}
function Check-Unavailable($Row) {
    if ($Row.name -or $Row.kind -or $Row.ownerId -or $null -ne $Row.isTrashed -or $null -ne $Row.currentRevision -or
        $Row.original -or $Row.current -or $Row.currentStandard -or $Row.permissions.Count -ne 0 -or
        $Row.omissions.Count -ne 1 -or $Row.omissions[0].code -ne 'Unavailable' -or $Row.omissions[0].part -ne 'Document') {
        throw 'Unavailable document metadata was exposed.'
    }
}

$process = Start-Process @start
try {
    $ready = $false
    for ($i = 0; $i -lt 80 -and !$process.HasExited; $i++) {
        try { $ready = (Invoke-RestMethod -Uri "$origin/healthz" -TimeoutSec 2).status -eq 'ready' } catch { }
        if ($ready) { break }
        Start-Sleep -Milliseconds 80
    }
    if (!$ready) { throw 'Isolated portability server did not start.' }
    Write-Output "Portability scratch $run"
    $text = 'Owned fixture text with normal user content.'
    $document = Import-Fixture $owner 'Owned portable notes.txt' $text
    $spaceDocument = Import-Fixture $owner 'My data.csv' 'Item,Amount'
    $other = Import-Fixture $peer 'PrivateOtherFilename.txt' 'PrivateOtherBody'
    $foreign = Import-Fixture $outsider 'AnotherTenantFilename.txt' 'AnotherTenantBody'
    $url = "$origin/v1/documents/$($document.id)"
    $peerUrl = "$origin/v1/documents/$($other.id)"
    Post-Json "$peerUrl/shares" $peer @{ subjectId = $owner.Key.subjectId; role = 'Editor' } | Out-Null
    Post-Json "$url/shares" $owner @{ subjectId = $peer.Key.subjectId; role = 'Reader' } | Out-Null
    for ($revision = 0; $revision -lt 2; $revision++) {
        $edit = Post-Json "$url/commands" $owner @{ baseRevision = $revision; idempotencyKey = [guid]::NewGuid()
            edits = @(@{ type = 'setPageSetup'; page = @{ width = 611 + $revision; height = 792
                left = 60; right = 60; top = 54; bottom = 54 } }) }
    }
    $fileSpace = Invoke-RestMethod "$origin/v1/files" -Headers $owner.Headers -TimeoutSec 20
    Post-Json "$origin/v1/files/changes" $owner @{ baseRevision = $fileSpace.revision
        change = @{ operation = 'set-trash'; documentId = $spaceDocument.id; inTrash = $true } } | Out-Null
    $zip = Join-Path $run 'owner-export.zip'
    $unavailableId = [guid]::NewGuid()
    Export-Bundle $null @($document.id) $null 401 | Out-Null
    Export-Bundle $owner @($document.id, $document.id) $null 400 | Out-Null
    $reply = Export-Bundle $owner @($document.id, $spaceDocument.id, $other.id, $foreign.id, $unavailableId) $zip
    $trace = [guid](@($reply.Headers['X-Works-Trace-Id'])[0])
    $manifest = Read-Index $zip
    if ($manifest.version -ne 1 -or $manifest.resourcePolicy -ne 'EmbeddedInFiles' -or [guid]$manifest.traceId -ne $trace -or
        $manifest.documents.Count -ne 5) { throw 'Invalid portability manifest or trace.' }
    $owned = $manifest.documents[0]
    if ($owned.documentId -ne $document.id -or $owned.kind -ne 'Text' -or $owned.isTrashed -ne $false -or
        $owned.currentRevision -ne 2 -or $owned.original.format -ne 'Text' -or $owned.current.format -ne 'Works' -or
        $owned.currentStandard.format -ne 'Docx' -or $owned.permissions.Count -ne 1 -or $owned.permissions[0].role -ne 'Reader' -or
        $owned.permissions[0].subjectId -ne $peer.Key.subjectId -or $owned.omissions[0].part -ne 'IntermediateHistory') {
        throw 'Owned version, standard-file or permissions metadata was incomplete.'
    }
    $trashed = $manifest.documents[1]
    if (!$trashed.isTrashed -or $trashed.documentId -ne $spaceDocument.id -or $trashed.currentStandard.entry -ne $trashed.original.entry) {
        throw 'Owned trashed document state or artifact deduplication was wrong.'
    }
    foreach ($row in $manifest.documents[2..4]) { Check-Unavailable $row }

    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        if ($archive.Entries.Count -ne 5) { throw 'Bundle contained unrequested entries.' }
        foreach ($file in @($owned.original, $owned.current, $owned.currentStandard, $trashed.original)) {
            $payload = Read-Entry $archive $file.entry
            if ($payload.Length -ne $file.bytes -or (Hash $payload) -ne $file.sha256) { throw 'Portable artifact checksum did not match.' }
        }
        if ((Hash (Read-Entry $archive $owned.original.entry)) -ne (Hash ([Text.Encoding]::UTF8.GetBytes($text))) -or
            $owned.current.sha256 -ne $edit.sha256) { throw 'Original or current stored bytes changed.' }
        $jwork = Join-Path $run 'current.jwork'; $docx = Join-Path $run 'current.docx'
        [IO.File]::WriteAllBytes($jwork, (Read-Entry $archive $owned.current.entry))
        [IO.File]::WriteAllBytes($docx, (Read-Entry $archive $owned.currentStandard.entry))
        $corpus = [Text.Encoding]::UTF8.GetString((Read-Entry $archive 'manifest.json'))
        foreach ($private in @($owner.Secret, $peer.Secret, $outsider.Secret, $keys, $store, 'service-private-storage',
            'PrivateOtherFilename', 'PrivateOtherBody', 'AnotherTenantFilename', 'AnotherTenantBody', 'tokenSha256', 'integrity.key')) {
            if ($corpus.Contains($private, [StringComparison]::OrdinalIgnoreCase)) { throw 'Private server or unauthorized data was included.' }
        }
    }
    finally { $archive.Dispose() }
    if ((Inspect-File $jwork).content.page.width -ne 612 -or (Inspect-File $docx).content.page.width -ne 612) {
        throw 'Current files did not reopen at the selected revision.'
    }

    $readOnly = Join-Path $run 'reader-export.zip'
    Export-Bundle $peer @($document.id) $readOnly | Out-Null
    Check-Unavailable (Read-Index $readOnly).documents[0]
    Invoke-WebRequest -Uri "$url/shares/$($peer.Key.subjectId)" -Headers $owner.Headers -Method Delete -TimeoutSec 20 | Out-Null
    $revoked = Join-Path $run 'revoked-export.zip'
    Export-Bundle $peer @($document.id) $revoked | Out-Null
    Check-Unavailable (Read-Index $revoked).documents[0]
    $audit = Invoke-RestMethod "$($url)/audit?limit=100" -Headers $owner.Headers -TimeoutSec 20
    if (@($audit.events | Where-Object { [guid]$_.traceId -eq $trace -and $_.operation -eq 'ExportPortability' -and
        $_.stage -eq 'PortabilityPrepared' -and $_.revision -eq 2 -and $_.diagnosticCode -eq 'PORTABILITY_PARTIAL' }).Count -ne 1) {
        throw 'Owner audit lacked the prepared batch export entry and partial outcome.'
    }

    $directory = Join-Path $store "documents/$($tenant.ToString('N'))/$(([guid]$document.id).ToString('N'))"
    $original = Join-Path $directory "$($owned.original.sha256).snapshot"
    $parked = Join-Path $run 'isolated-original.snapshot'
    Move-Item -LiteralPath $original -Destination $parked
    try {
        $partial = Join-Path $run 'partial-export.zip'
        Export-Bundle $owner @($document.id) $partial | Out-Null
        $row = (Read-Index $partial).documents[0]
        if ($row.original -or !$row.current -or !$row.currentStandard -or
            @($row.omissions | Where-Object { $_.part -eq 'Original' -and $_.code -eq 'ArtifactMissing' }).Count -ne 1) {
            throw 'Missing source was not declared independently of available current files.'
        }
    }
    finally { Move-Item -LiteralPath $parked -Destination $original }

    $runtime = Invoke-RestMethod "$origin/v1/diagnostics" -Headers $owner.Headers -TimeoutSec 20
    @{
        runtime = $runtime.runtimeKind; version = $runtime.serviceVersion; batch = 5; documentRevision = 2
        archiveVerified = $true; originalExact = $true; docxReopened = $true; jworkReopened = $true; auditTrace = $trace
        ownedTrashIncluded = $true; readerAndRevocationRedacted = $true; missingArtifactDeclared = $true
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    Write-Output 'Verified owned service portability, redacted omissions, current standard files and audit.'
}
finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id; $process.WaitForExit() }
}
