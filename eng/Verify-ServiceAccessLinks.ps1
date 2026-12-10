[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $ProbePath,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [switch] $RequireNative,
    [switch] $PdfPreviewOnly
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).ProviderPath
$worker = (Resolve-Path -LiteralPath $WorkerPath).ProviderPath
$probe = (Resolve-Path -LiteralPath $ProbePath).ProviderPath
$proof = (New-Item -Path (Join-Path $OutputDirectory ("shared-links-" + [guid]::NewGuid().ToString('N'))) -ItemType Directory).FullName
$data = Join-Path $proof 'data'
$keyFile = Join-Path $proof 'principals.json'
$tenant = [guid]::NewGuid()

function New-Principal([guid] $TenantId) {
    $secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($secret)))
    @{ Token = $secret; Config = @{ tenantId = $TenantId; subjectId = [guid]::NewGuid(); tokenSha256 = $hash } }
}

$owner = New-Principal $tenant
$member = New-Principal $tenant
$approver = New-Principal $tenant
$foreign = New-Principal ([guid]::NewGuid())
$owner.Config.displayName = 'Inbox owner'
$member.Config.displayName = 'Inbox member'
$approver.Config.displayName = 'Second approver'
@($owner.Config, $member.Config, $approver.Config, $foreign.Config) | ConvertTo-Json | Set-Content -LiteralPath $keyFile -Encoding utf8
$legacyFolder = [guid]::NewGuid()
$tenantDirectory = Join-Path $data ("documents/" + $tenant.ToString('N'))
[void](New-Item -Path $tenantDirectory -ItemType Directory)
@{
    schema = 1; revision = 7; teams = @(); placements = @(); activity = @()
    folders = @(@{ id = $legacyFolder; owner = $owner.Config.subjectId; teamId = $null; parentId = $null; name = 'Existing directory' })
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $tenantDirectory 'workspace.json') -Encoding utf8
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)/"
}
finally { $listener.Stop() }

function Launch([string] $Program, [string] $Arguments, [hashtable] $Variables, [string] $Name) {
    $start = @{
        FilePath = $Program; ArgumentList = $Arguments; PassThru = $true; Environment = $Variables
        RedirectStandardOutput = (Join-Path $proof "$Name.out")
        RedirectStandardError = (Join-Path $proof "$Name.err")
    }
    if ($IsWindows) { $start.WindowStyle = 'Hidden' }
    if ($Program.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $start.FilePath = 'dotnet'
        $start.ArgumentList = ('"{0}" {1}' -f $Program, $Arguments)
    }
    Start-Process @start
}

function Stop-OwnedProcess($Child) {
    if (!$Child -or $Child.HasExited) { return }
    try { $Child.Kill($true) } catch [InvalidOperationException] { if (!$Child.HasExited) { throw } }
    if (!$Child.WaitForExit(5000)) { throw 'The isolated shared-links process did not stop.' }
}

function Start-Service([string] $Name, [switch] $ConstrainCapacity) {
    $environment = @{
        JALIUM_WORKS_SERVICE_KEYS = $keyFile; JALIUM_WORKS_SERVICE_DATA = $data
        JALIUM_WORKS_WORKER = $worker; Logging__LogLevel__Default = 'Warning'
        JALIUM_WORKS_UPLOAD_STORE_MIB = '768'; JALIUM_WORKS_UPLOAD_TENANT_MIB = '256'
    }
    if ($ConstrainCapacity) {
        $environment.JALIUM_WORKS_SHARED_CAPACITY__Text__Editors = '1'
        $environment.JALIUM_WORKS_SHARED_CAPACITY__Text__Viewers = '1'
        $environment.JALIUM_WORKS_SHARED_CAPACITY__Text__WritesPerMinute = '2'
        $environment.JALIUM_WORKS_SHARED_CAPACITY__Text__IdleSeconds = '10'
    }
    $child = Launch $server "--urls $origin" $environment $Name
    for ($attempt = 0; $attempt -lt 100 -and !$child.HasExited; $attempt++) {
        try {
            if ((Invoke-RestMethod ($origin + 'healthz') -TimeoutSec 2).status -ceq 'ready') { return $child }
        }
        catch { Start-Sleep -Milliseconds 100 }
    }
    Stop-OwnedProcess $child
    throw 'The isolated service did not start.'
}

function Verify([string] $Name, [string] $Mode = '') {
    $native = if ($RequireNative) { '--require-native' } else { '' }
    $child = Launch $probe "$origin ""$proof"" $Mode $native" @{
        WORKS_LINK_OWNER_TOKEN = $owner.Token; WORKS_LINK_MEMBER_TOKEN = $member.Token
        WORKS_LINK_FOREIGN_TOKEN = $foreign.Token; WORKS_LINK_MEMBER_ID = [string]$member.Config.subjectId
        WORKS_LINK_APPROVER_TOKEN = $approver.Token; WORKS_LINK_APPROVER_ID = [string]$approver.Config.subjectId
        WORKS_LINK_OWNER_ID = [string]$owner.Config.subjectId
        WORKS_LINK_LEGACY_FOLDER = $legacyFolder.ToString()
    } $Name
    try {
        if (!$child.WaitForExit(90000)) { throw 'The shared-links probe did not finish.' }
        if ($child.ExitCode -ne 0) {
            Get-Content -LiteralPath (Join-Path $proof "$Name.err") -Tail 25 | Out-Host
            throw "The shared-links probe failed. See $proof/$Name.err."
        }
        Get-Content -LiteralPath (Join-Path $proof "$Name.out")
    }
    finally { Stop-OwnedProcess $child }
}

function Assert-QueuedPdfPreviewRecords {
    $checkpoint = Get-Content -LiteralPath (Join-Path $proof 'restart-pdf-preview.txt')
    if ($checkpoint.Length -ne 9) { throw 'Incomplete PDF preview verification checkpoint.' }
    $sourceDigest = $checkpoint[2]
    $protectedDigest = $checkpoint[8]
    $queueTenant = Join-Path $data $tenant.ToString('N')
    $records = @(Get-ChildItem -LiteralPath $queueTenant -Directory | ForEach-Object {
        $metadata = Join-Path $_.FullName 'job.json'
        if (Test-Path -LiteralPath $metadata -PathType Leaf) {
            $record = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
            if ($null -ne $record.sharedPdfPreview -and $record.digest -cin @($sourceDigest, $protectedDigest)) {
                @{ Job = $record; Folder = $_.FullName }
            }
        }
    })
    $previews = @($records | Where-Object { $_.Job.digest -ceq $sourceDigest })
    if ($previews.Count -ne 2) { throw 'Concurrent prepare calls did not reuse one job per preview rendition.' }
    for ($mode = 0; $mode -le 1; $mode++) {
        $matching = @($previews | Where-Object { $_.Job.sharedPdfPreview -eq $mode })
        if ($matching.Count -ne 1) { throw "Expected one preview job for mode $mode." }
        $stored = $matching[0].Job
        $expectedHash = $checkpoint[6 + $mode]
        $artifact = Join-Path $matching[0].Folder 'result-1.pdf'
        if ($stored.status.format -cne 'Pdf' -or $stored.status.state -cnotin @('Succeeded', 'SucceededWithWarnings') -or
            $stored.status.pageCount -ne 2 -or $stored.status.attempt -ne 1 -or $stored.publishedAttempt -ne 1 -or
            $stored.status.sha256 -cne $expectedHash -or
            (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash -cne $expectedHash) {
            throw "Queued mode $mode did not publish the checked PDF artifact."
        }
        $address = $origin + "v1/jobs/$($stored.status.id)/artifact"
        $response = Invoke-WebRequest $address -Headers @{ Authorization = "Bearer $($owner.Token)" } -SkipHttpErrorCheck -TimeoutSec 5
        if ($response.StatusCode -ne 404 -or (ConvertFrom-Json -InputObject $response.Content).code -cne 'JOB_NOT_FOUND') {
            throw 'A private shared preview was available from the ordinary job download API.'
        }
    }
    $locked = @($records | Where-Object { $_.Job.digest -ceq $protectedDigest })
    if ($locked.Count -ne 1 -or $locked[0].Job.status.state -cne 'Failed' -or $locked[0].Job.status.attempt -ne 1 -or
        $locked[0].Job.status.error.code -cne 'SHARE_PREVIEW_UNSUPPORTED' -or $null -ne $locked[0].Job.publishedAttempt -or
        (Get-ChildItem -LiteralPath $locked[0].Folder -Filter 'result-*.pdf' -File)) {
        throw 'The protected PDF queue record did not preserve the terminal error without an artifact.'
    }
}

function Verify-QueuedPdfPreview {
    $instance = Start-Service 'pdf-review-service'
    try {
        Verify 'pdf-review' '--pdf-review'
        Assert-QueuedPdfPreviewRecords
    } finally { Stop-OwnedProcess $instance }
    $instance = Start-Service 'pdf-preview-restart-service'
    try {
        Verify 'pdf-preview-restart' '--pdf-preview-restart'
        Assert-QueuedPdfPreviewRecords
    } finally { Stop-OwnedProcess $instance }
    Write-Output 'WORKS_SHARED_PDF_PREVIEW_QUEUE_OK'
}

if ($PdfPreviewOnly) {
    Verify-QueuedPdfPreview
    return
}

$service = $null
try {
    $service = Start-Service 'service'
    $ownerHeaders = @{ Authorization = "Bearer $($owner.Token)" }
    $newDocument = Invoke-RestMethod ($origin + 'v1/documents') -Method Post -ContentType 'application/octet-stream' -Headers @{
        Authorization = $ownerHeaders.Authorization; 'X-Works-Filename' = 'Existing document.txt'; 'Idempotency-Key' = [guid]::NewGuid().ToString()
    } -Body ([Text.Encoding]::UTF8.GetBytes('Archive fixture predating link storage.'))
    Verify 'probe'
    Stop-OwnedProcess $service
    $documentId = ([guid]$newDocument.id).ToString('N')
    $manifestPath = Join-Path $tenantDirectory "$documentId/versions.json"
    $oldManifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable -Depth 64
    if ($oldManifest.links.Count -ne 0) { throw 'The pre-link archive fixture already has links.' }
    [void]$oldManifest.Remove('links')
    [void]$oldManifest.Remove('inboxEvents')
    [void]$oldManifest.Remove('reviewTasks')
    [void]$oldManifest.Remove('approvals')
    [void]$oldManifest.Remove('sharedConflictNoticeIds')
    $oldManifest | ConvertTo-Json -Depth 64 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    $service = Start-Service 'restart'
    $restored = Invoke-RestMethod ($origin + "v1/documents/$($newDocument.id)") -Headers $ownerHeaders
    if ($restored.currentVersion.sha256 -ne $newDocument.currentVersion.sha256) { throw 'A pre-link manifest lost its archived version.' }
    $legacyTasks = Invoke-RestMethod ($origin + 'v1/review-tasks') -Headers $ownerHeaders
    if ($legacyTasks.total -ne 0) { throw 'A legacy manifest unexpectedly contained review tasks.' }
    $legacyApprovals = Invoke-RestMethod ($origin + "v1/documents/$($newDocument.id)/approvals") -Headers $ownerHeaders
    if ($legacyApprovals.approvals.Count -ne 0 -or $legacyApprovals.current.sha256 -ne $newDocument.currentVersion.sha256) {
        throw 'A legacy manifest did not offer its current revision on an empty approval board.'
    }
    Write-Output 'Verified an archive manifest predating links, inbox events, review tasks, approvals and conflict receipts.'
    Verify 'persisted' '--restart'
    Verify 'folder' '--folders'
    Stop-OwnedProcess $service
    $service = Start-Service 'folder-restart'
    Verify 'folder-persisted' '--folder-restart'
    Verify 'review' '--review'
    Verify 'review-inbox' '--inbox'
    Verify 'approval' '--approval'
    Stop-OwnedProcess $service
    $service = Start-Service 'draft-service'
    Verify 'persisted-inbox' '--inbox-restart'
    Verify 'persisted-approval' '--approval-restart'
    Verify 'draft' '--draft'
    Stop-OwnedProcess $service
    $service = Start-Service 'delegation-service'
    Verify 'delegation' '--delegation'
    Stop-OwnedProcess $service
    $service = Start-Service 'delegation-restart'
    Verify 'delegation-persisted' '--delegation-restart'
    Stop-OwnedProcess $service
    Verify-QueuedPdfPreview
    $service = Start-Service 'presence-service'
    Verify 'presence' '--presence'
    Stop-OwnedProcess $service
    $service = Start-Service 'word-merge-service'
    Verify 'word-merge' '--word-merge'
    Stop-OwnedProcess $service
    $service = Start-Service 'workbook-merge-service'
    Verify 'workbook-merge' '--workbook-merge'
    Stop-OwnedProcess $service
    $service = Start-Service 'presentation-merge-service'
    Verify 'presentation-merge' '--presentation-merge'
    Stop-OwnedProcess $service
    $service = Start-Service 'synchronization-service'
    Verify 'synchronization' '--synchronization'
    Stop-OwnedProcess $service
    $service = Start-Service 'offline-files-service'
    Verify 'offline-files' '--offline-files'
    Verify 'upload-pause' '--upload-pause'
    Stop-OwnedProcess $service
    Verify 'upload-crash-tail' '--upload-crash-tail'
    $service = Start-Service 'uploads-restart'
    Verify 'upload-resume' '--upload-resume'
    Verify 'offline-edit-pin' '--offline-edit-pin'
    Stop-OwnedProcess $service
    Verify 'offline-edit-change' '--offline-edit-change'
    $service = Start-Service 'offline-edit-restart'
    Verify 'offline-edit-sync' '--offline-edit-sync'
    Verify 'version-history' '--version-history'
    Stop-OwnedProcess $service
    $service = Start-Service 'version-history-restart'
    Verify 'version-history-persisted' '--version-history-restart'
    Verify 'sync-conflict-inbox' '--sync-conflict-inbox'
    Stop-OwnedProcess $service
    $service = Start-Service 'sync-conflict-inbox-restart'
    Verify 'persisted-sync-conflict-inbox' '--sync-conflict-inbox-restart'
    Stop-OwnedProcess $service
    $service = Start-Service 'capacity-service' -ConstrainCapacity
    Verify 'shared-capacity' '--capacity'
}
finally { Stop-OwnedProcess $service }

$shareSecret = ([uri](Get-Content -LiteralPath (Join-Path $proof 'restart-link.txt') -Raw)).Fragment.Substring(1)
$folderSecret = ([uri](Get-Content -LiteralPath (Join-Path $proof 'restart-folder-link.txt') -Raw)).Fragment.Substring('#folder.'.Length)
$delegation = Get-Content -LiteralPath (Join-Path $proof 'restart-delegation.txt')
$delegatedFileSecret = ([uri]$delegation[2]).Fragment.Substring(1)
$delegatedFolderSecret = ([uri]$delegation[5]).Fragment.Substring('#folder.'.Length)
$needles = @($delegatedFileSecret, $delegatedFolderSecret, '本地委派验收-Password', $owner.Token, $member.Token, $approver.Token, $foreign.Token, $shareSecret, $folderSecret, '本地共享验收-Password', '本地目录验收-Password', 'capacity-fixture',
    'A scoped comment on the launch date.')
$records = @(Get-ChildItem -LiteralPath $data -Recurse -File -Include '*.json','*.jsonl')
$records += @(Get-ChildItem -LiteralPath $proof -File | Where-Object Extension -In '.out','.err')
foreach ($file in $records) {
    $content = [IO.File]::ReadAllText($file.FullName)
    if ($needles | Where-Object { $content.Contains($_, [StringComparison]::Ordinal) }) {
        throw 'A fixture credential appeared in service records or logs.'
    }
}
Write-Output 'Verified that link and account credentials were excluded from service records and logs.'
