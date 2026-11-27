[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $SdkSamplePath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
$worker = (Resolve-Path -LiteralPath $WorkerPath).Path
$sample = (Resolve-Path -LiteralPath $SdkSamplePath).Path
$run = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory ('file-space-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$keyFile = Join-Path $run 'principals.json'
$tenant = [guid]::NewGuid()

function New-Principal([guid] $TenantId) {
    $secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($secret)))
    @{ Token = $secret; Headers = @{ Authorization = 'Bearer ' + $secret }
       Config = @{ tenantId = $TenantId; subjectId = [guid]::NewGuid(); tokenSha256 = $hash } }
}

$owner = New-Principal $tenant
$member = New-Principal $tenant
$foreign = New-Principal ([guid]::NewGuid())
@($owner.Config, $member.Config, $foreign.Config) | ConvertTo-Json | Set-Content -LiteralPath $keyFile -Encoding utf8
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try { $listener.Start(); $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)" }
finally { $listener.Stop() }

function Start-ServiceProcess([string] $Name) {
    $launch = @{
        FilePath = $server; ArgumentList = @('--urls', $origin); PassThru = $true
        Environment = @{ JALIUM_WORKS_SERVICE_KEYS = $keyFile; JALIUM_WORKS_SERVICE_DATA = (Join-Path $run 'data')
            JALIUM_WORKS_WORKER = $worker; Logging__LogLevel__Default = 'Warning' }
        RedirectStandardOutput = (Join-Path $run "$Name.out"); RedirectStandardError = (Join-Path $run "$Name.err")
    }
    if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
    if ($server.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $launch.FilePath = 'dotnet'
        $launch.ArgumentList = ('"{0}" --urls {1}' -f $server, $origin)
    }
    $child = Start-Process @launch
    for ($attempt = 0; $attempt -lt 80 -and !$child.HasExited; $attempt++) {
        try {
            if ((Invoke-RestMethod "$origin/healthz" -TimeoutSec 2).status -eq 'ready') { return $child }
        }
        catch { Start-Sleep -Milliseconds 80 }
    }
    Stop-OwnedProcess $child
    throw 'The isolated file-space service did not start.'
}

function Stop-OwnedProcess($Child) {
    if ($Child -and !$Child.HasExited) {
        Stop-Process -Id $Child.Id
        $Child.WaitForExit()
    }
}

function Read-Space($Principal) { Invoke-RestMethod "$origin/v1/files" -Headers $Principal.Headers -TimeoutSec 20 }

$service = $null
$client = $null
try {
    Write-Output "File-space proof scratch $run"
    $service = Start-ServiceProcess 'service'
    $launch = @{
        FilePath = $sample; ArgumentList = @('--file-space', $origin); PassThru = $true
        Environment = @{
            JALIUM_WORKS_FILE_SPACE_OWNER_TOKEN = $owner.Token
            JALIUM_WORKS_FILE_SPACE_MEMBER_TOKEN = $member.Token
            JALIUM_WORKS_FILE_SPACE_FOREIGN_TOKEN = $foreign.Token
        }
        RedirectStandardOutput = (Join-Path $run 'sample.out'); RedirectStandardError = (Join-Path $run 'sample.err')
    }
    if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
    if ($sample.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $launch.FilePath = 'dotnet'
        $launch.ArgumentList = ('"{0}" --file-space {1}' -f $sample, $origin)
    }
    $client = Start-Process @launch
    if (!$client.WaitForExit(30000)) { throw 'The typed file-space sample exceeded the verification budget.' }
    if ($client.ExitCode -ne 0) { throw "The typed file-space sample exited with code $($client.ExitCode). See $($launch.RedirectStandardError)." }
    $marker = 'Verified typed file space, independent ACL and activity, stale revisions, trash and collision restore.'
    if ($marker -notin (Get-Content -LiteralPath $launch.RedirectStandardOutput)) { throw 'The typed file-space marker was absent.' }
    $before = Read-Space $owner
    $original = @($before.files | Where-Object name -ceq 'Draft (2).txt')
    if ($original.Count -ne 1) { throw 'The restored draft was not visible to its owner.' }
    $id = $original[0].documentId
    $originalArtifact = Invoke-RestMethod "$origin/v1/documents/$id" -Headers $owner.Headers -TimeoutSec 20

    Stop-OwnedProcess $service
    $service = Start-ServiceProcess 'restart'
    $ownerView = Read-Space $owner
    $memberView = Read-Space $member
    $ownerRow = @($ownerView.files | Where-Object documentId -eq $id)
    $memberRow = @($memberView.files | Where-Object documentId -eq $id)
    if ($ownerView.revision -ne $before.revision -or $ownerRow.Count -ne 1 -or $memberRow.Count -ne 1 -or
        $ownerRow[0].name -cne 'Draft (2).txt' -or $ownerRow[0].trashedAt -or !$ownerRow[0].favorite -or
        $ownerRow[0].lastOpenedAt -or $memberRow[0].favorite -or !$memberRow[0].lastOpenedAt -or
        $memberRow[0].role -ne 'Reader' -or $ownerRow[0].teamId -ne $original[0].teamId -or
        $ownerRow[0].folderId -ne $original[0].folderId -or
        @($ownerView.files | Where-Object name -ceq 'DRAFT.TXT').Count -ne 1) {
        throw 'Identity, placement, grants, collision handling or private activity changed after restart.'
    }
    $output = Join-Path $run 'restored-draft.txt'
    Invoke-WebRequest "$origin/v1/documents/$id/artifact" -Headers $member.Headers -OutFile $output -TimeoutSec 20
    if ((Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash -ne $originalArtifact.currentVersion.sha256) {
        throw 'Restored document bytes changed after restart.'
    }
    $runtime = Invoke-RestMethod "$origin/v1/diagnostics" -Headers $owner.Headers -TimeoutSec 20
    @{
        version = $runtime.serviceVersion; runtime = $runtime.runtimeKind; renamed = $ownerRow[0].name
        stableId = $id; revision = $ownerView.revision; roundTripSha256 = $originalArtifact.currentVersion.sha256
        typedSdk = $true; aclIndependentOfTeam = $true; actorPrivateActivity = $true
        staleWriteRejected = $true; trashHidden = $true; trashOwnerPortability = $true; restartVerified = $true
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    Write-Output $marker
    Write-Output 'Verified restart persistence for the original file, collision rename, ACL and private activity.'
}
finally {
    Stop-OwnedProcess $client
    Stop-OwnedProcess $service
}
