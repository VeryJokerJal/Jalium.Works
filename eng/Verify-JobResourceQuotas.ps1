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
$run = Join-Path $outputRoot ('job-resource-quotas-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$store = Join-Path $run 'store'
$keys = Join-Path $run 'principals.json'
$child = $null
$http = [Net.Http.HttpClient]::new()
$http.Timeout = [TimeSpan]::FromSeconds(5)

function Get-QuotaDigest([byte[]]$Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))
}

function New-QuotaPrincipal([guid]$Tenant = [guid]::NewGuid()) {
    $token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    @{
        Token = $token
        Registration = @{
            tenantId = $Tenant
            subjectId = [guid]::NewGuid()
            tokenSha256 = Get-QuotaDigest ([Text.Encoding]::UTF8.GetBytes($token))
        }
    }
}

function Stop-QuotaService([Diagnostics.Process]$Process) {
    if (!$Process) { return }
    try {
        if (!$Process.HasExited) {
            try { $Process.Kill($true) } catch [InvalidOperationException] { if (!$Process.HasExited) { throw } }
        }
        if (!$Process.WaitForExit(5000)) { throw 'The isolated quota service did not stop.' }
    } finally { $Process.Dispose() }
}

function Start-QuotaService([string]$Name, [int]$MemoryMiB = 256, [int]$CpuSeconds = 30, [string]$WorkerPath = $worker) {
    $launch = @{
        FilePath = $binary
        WorkingDirectory = Split-Path $binary
        ArgumentList = @('--urls', $origin)
        Environment = @{
            JALIUM_WORKS_SERVICE_KEYS = $keys
            JALIUM_WORKS_SERVICE_DATA = $store
            JALIUM_WORKS_WORKER = $WorkerPath
            JALIUM_WORKS_WORKERS = '1'
            JALIUM_WORKS_JOB_STORE_MIB = '2'
            JALIUM_WORKS_JOB_TENANT_MIB = '1'
            JALIUM_WORKS_JOB_OUTPUT_KIB = '16'
            JALIUM_WORKS_JOB_CPU_SECONDS = [string]$CpuSeconds
            JALIUM_WORKS_JOB_MEMORY_MIB = [string]$MemoryMiB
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
        while (!$process.HasExited -and $budget.Elapsed.TotalSeconds -lt 20) {
            try {
                if ((Invoke-RestMethod "$origin/healthz" -TimeoutSec 1).status -ceq 'ready') { return $process }
            } catch { }
            Start-Sleep -Milliseconds 80
        }
        throw "The isolated quota service did not start ($Name)."
    } catch {
        Stop-QuotaService $process
        throw
    }
}

function New-QuotaProbeWorker {
    $projectDirectory = Join-Path $run 'worker-probe'
    [void][IO.Directory]::CreateDirectory($projectDirectory)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../global.json') -Destination $projectDirectory
    $project = Join-Path $projectDirectory 'QuotaProbe.csproj'
    $nugetConfig = Join-Path $projectDirectory 'NuGet.Config'
    $publish = Join-Path $projectDirectory 'out'
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $project -Encoding utf8NoBOM
    '<configuration><packageSources><clear /></packageSources></configuration>' |
        Set-Content -LiteralPath $nugetConfig -Encoding utf8NoBOM
    @'
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

if (args.Length != 3 || args[0] != "convert")
    return 2;

switch (File.ReadAllText(args[1]))
{
    case "memory":
        var buffer = GC.AllocateUninitializedArray<byte>(64 * 1024 * 1024, pinned: true);
        for (int page = 0; page < buffer.Length; page += Environment.SystemPageSize)
            buffer[page] = 1;
        Thread.Sleep(TimeSpan.FromSeconds(5));
        GC.KeepAlive(buffer);
        break;

    case "cpu":
        using (var process = Process.GetCurrentProcess())
        {
            var elapsed = Stopwatch.StartNew();
            var startingCpu = process.TotalProcessorTime;
            while (elapsed.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.SpinWait(100_000);
                process.Refresh();
                if (process.TotalProcessorTime - startingCpu >= TimeSpan.FromSeconds(3))
                    break;
            }
        }
        break;

    default:
        return 2;
}

return 3;
'@ | Set-Content -LiteralPath (Join-Path $projectDirectory 'Program.cs') -Encoding utf8NoBOM

    $previousCliHome = $env:DOTNET_CLI_HOME
    Push-Location -LiteralPath $projectDirectory
    try {
        $env:DOTNET_CLI_HOME = Join-Path $projectDirectory 'dotnet-home'
        $build = @(
            'build', $project, '-c', 'Release', '--nologo', '--disable-build-servers', '-o', $publish
            "-p:RestoreConfigFile=$nugetConfig"
            "-p:RestorePackagesPath=$(Join-Path $projectDirectory 'packages')"
            '-p:ImportDirectoryBuildProps=false', '-p:ImportDirectoryBuildTargets=false'
        )
        & dotnet @build | Out-Host
        $assembly = Join-Path $publish 'QuotaProbe.dll'
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $assembly -PathType Leaf)) {
            throw 'Could not build the isolated resource quota probe.'
        }
        $assembly
    } finally {
        $env:DOTNET_CLI_HOME = $previousCliHome
        Pop-Location
    }
}

function New-QuotaPdf([int]$PaddingKiB) {
    $nl = [string][char]10
    # PDF stream comments account for nearly all input bytes without expanding the validation report.
    $page = 'q' + $nl + (('%' + ('a' * 126) + $nl) * ($PaddingKiB * 8)) + 'Q' + $nl
    $objects = @(
        '<< /Type /Catalog /Pages 2 0 R >>'
        '<< /Type /Pages /Kids [3 0 R] /Count 1 >>'
        '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> /Contents 4 0 R >>'
        ('<< /Length ' + $page.Length + ' >>' + $nl + 'stream' + $nl + $page + 'endstream')
    )
    $pdf = [Text.StringBuilder]::new('%PDF-1.4' + $nl)
    $offsets = [Collections.Generic.List[int]]::new()
    for ($index = 0; $index -lt $objects.Count; $index++) {
        $offsets.Add($pdf.Length)
        [void]$pdf.Append(($index + 1).ToString()).Append(' 0 obj').Append($nl)
        [void]$pdf.Append($objects[$index]).Append($nl).Append('endobj').Append($nl)
    }
    $xref = $pdf.Length
    $size = $objects.Count + 1
    [void]$pdf.Append('xref').Append($nl).Append("0 $size").Append($nl)
    [void]$pdf.Append('0000000000 65535 f ').Append($nl)
    foreach ($offset in $offsets) {
        [void]$pdf.Append($offset.ToString('D10', [Globalization.CultureInfo]::InvariantCulture)).Append(' 00000 n ').Append($nl)
    }
    [void]$pdf.Append('trailer').Append($nl).Append("<< /Size $size /Root 1 0 R >>").Append($nl)
    [void]$pdf.Append('startxref').Append($nl).Append($xref).Append($nl).Append('%%EOF').Append($nl)
    return ,([Text.Encoding]::ASCII.GetBytes($pdf.ToString()))
}

function Invoke-QuotaRequest {
    param(
        [string]$Path,
        $Principal,
        [int]$Expected = 200,
        [string]$Code,
        [string]$Filename,
        [byte[]]$Payload,
        [guid]$Key = [guid]::NewGuid(),
        [switch]$Chunked,
        [switch]$Artifact
    )

    $method = if ($Filename) { [Net.Http.HttpMethod]::Post } else { [Net.Http.HttpMethod]::Get }
    $request = [Net.Http.HttpRequestMessage]::new($method, "$origin$Path")
    try {
        $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Principal.Token)
        if ($Filename) {
            $request.Headers.Add('Idempotency-Key', $Key.ToString('D'))
            $request.Headers.Add('X-Works-Filename', [Uri]::EscapeDataString($Filename))
            $request.Content = [Net.Http.ByteArrayContent]::new($Payload)
            $request.Content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/octet-stream')
            if ($Chunked) { $request.Headers.TransferEncodingChunked = $true }
        }

        $response = $http.Send($request)
        try {
            $body = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            if ([int]$response.StatusCode -ne $Expected) {
                $description = [Text.Encoding]::UTF8.GetString($body)
                throw "$method $Path returned HTTP $([int]$response.StatusCode), expected $Expected. $description"
            }
            if ($Artifact) {
                return @{ Bytes = $body; MediaType = $response.Content.Headers.ContentType.MediaType }
            }
            $json = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
            if ($Code -and $json.code -cne $Code) {
                throw "$method $Path returned $($json.code), expected $Code."
            }
            $json
        } finally { $response.Dispose() }
    } finally { $request.Dispose() }
}

function Get-QuotaTenantDirectory($Principal) {
    Join-Path $store $Principal.Registration.tenantId.ToString('N')
}

function Get-QuotaJobDirectory($Principal, [guid]$Id) {
    Join-Path (Get-QuotaTenantDirectory $Principal) $Id.ToString('N')
}

function Wait-QuotaJob($Principal, [guid]$Id) {
    $budget = [Diagnostics.Stopwatch]::StartNew()
    do {
        $job = Invoke-QuotaRequest "/v1/jobs/$Id" $Principal
        if ($job.state -cnotin @('Queued', 'Running', 'CancelRequested')) { return $job }
        Start-Sleep -Milliseconds 100
    } while ($budget.Elapsed.TotalSeconds -lt 30)
    throw "Quota verification job $Id did not finish. $($job | ConvertTo-Json -Depth 8 -Compress)"
}

function Assert-QuotaValidation($Principal, [guid]$Id) {
    $job = Wait-QuotaJob $Principal $Id
    if ($job.state -cne 'Succeeded' -or $job.attempt -ne 1 -or $job.validation.status -cne 'Valid' -or
        $job.validation.format -cne 'Pdf' -or $job.validation.pageCount -ne 1) {
        throw "The reserved validation job did not succeed. $($job | ConvertTo-Json -Depth 8 -Compress)"
    }
    $download = Invoke-QuotaRequest "/v1/jobs/$Id/artifact" $Principal -Artifact
    $stored = Join-Path (Get-QuotaJobDirectory $Principal $Id) 'result-1.json'
    if ($download.MediaType -cne 'application/json' -or $download.Bytes.Length -ne $job.bytes -or
        (Get-QuotaDigest $download.Bytes) -cne $job.sha256 -or
        (Get-FileHash -LiteralPath $stored -Algorithm SHA256).Hash -cne $job.sha256) {
        throw 'The persisted validation artifact changed or could not be downloaded.'
    }
    $job.sha256
}

function Assert-QuotaFailure($Principal, [guid]$Id, [string]$Code) {
    $job = Wait-QuotaJob $Principal $Id
    if ($job.state -cne 'Failed' -or $job.attempt -ne 1 -or $job.error.code -cne $Code -or $job.error.retryable -or
        $job.sha256 -or $job.bytes -or $job.nextAttemptAt -or $job.deadLettered) {
        throw "The worker did not stop with the expected terminal $Code diagnostic. $($job | ConvertTo-Json -Depth 8 -Compress)"
    }
    $null = Invoke-QuotaRequest "/v1/jobs/$Id/artifact" $Principal -Expected 409 -Code 'ARTIFACT_NOT_READY'
    $folder = Get-QuotaJobDirectory $Principal $Id
    $budget = [Diagnostics.Stopwatch]::StartNew()
    do {
        $files = @(Get-ChildItem -LiteralPath $folder -Force -File |
            Where-Object { $_.Name -match '^(\.?result[-.]|\.jalium-)' })
        if ($files.Count -eq 0) { return }
        Start-Sleep -Milliseconds 50
    } while ($budget.Elapsed.TotalSeconds -lt 3)
    throw "The rejected worker left output files: $($files.Name -join ', ')."
}

try {
    $owner = New-QuotaPrincipal
    $neighbor = New-QuotaPrincipal $owner.Registration.tenantId
    $foreign = New-QuotaPrincipal
    $third = New-QuotaPrincipal
    @($owner.Registration, $neighbor.Registration, $foreign.Registration, $third.Registration) |
        ConvertTo-Json | Set-Content -LiteralPath $keys -Encoding utf8NoBOM

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    } finally { $listener.Stop() }

    $validation = '/v1/validation-jobs'
    $big = New-QuotaPdf 720
    $medium = New-QuotaPdf 360
    $tiny = New-QuotaPdf 0
    $key = [guid]::NewGuid()
    $original = @{ Principal = $owner; Expected = 202; Filename = 'retained.pdf'; Payload = $big; Key = $key }
    $neighborUpload = @{ Principal = $neighbor; Filename = 'other-subject.pdf'; Payload = $medium; Key = $key }
    $thirdUpload = @{ Principal = $third; Filename = 'third-tenant.pdf'; Payload = $big }
    $child = Start-QuotaService 'initial'
    $first = Invoke-QuotaRequest $validation @original
    $hash = Assert-QuotaValidation $owner $first.id

    $null = Invoke-QuotaRequest $validation @neighborUpload -Chunked -Expected 429 -Code 'JOB_TENANT_STORAGE_LIMIT'
    # This input fits under 1 MiB together with the prior payload, but the 16 KiB output reservation does not.
    $reservedUpload = @{ Principal = $neighbor; Filename = 'reserved-output.pdf'; Payload = (New-QuotaPdf 300) }
    $null = Invoke-QuotaRequest $validation @reservedUpload -Expected 429 -Code 'JOB_TENANT_STORAGE_LIMIT'
    $repeat = Invoke-QuotaRequest $validation @original -Chunked
    if ($repeat.id -cne $first.id) { throw 'Tenant saturation broke identical-request idempotency.' }
    $conflict = @{ Principal = $owner; Filename = 'retained.pdf'; Payload = (New-QuotaPdf 721); Key = $key }
    $null = Invoke-QuotaRequest $validation @conflict -Expected 409 -Code 'IDEMPOTENCY_CONFLICT'

    $foreignJob = Invoke-QuotaRequest $validation $foreign -Filename 'foreign-tenant.pdf' -Payload $big -Expected 202
    $null = Assert-QuotaValidation $foreign $foreignJob.id
    $null = Invoke-QuotaRequest $validation @thirdUpload -Expected 429 -Code 'JOB_STORE_STORAGE_LIMIT'
    $null = Invoke-QuotaRequest "/v1/jobs/$($first.id)/artifact" $neighbor -Expected 404 -Code 'JOB_NOT_FOUND'

    # An over-limit staged upload must release its reservation so a smaller request still fits.
    $smaller = Invoke-QuotaRequest $validation $neighbor -Filename 'other-subject.pdf' -Payload $tiny -Key $key -Expected 202
    $null = Assert-QuotaValidation $neighbor $smaller.id

    $text = [Text.Encoding]::UTF8.GetBytes((('quota proof line ' * 6) + [char]10) * 660)
    $largeText = Invoke-QuotaRequest '/v1/render-jobs?format=Text' $third -Filename 'large.txt' -Payload $text -Expected 202
    Assert-QuotaFailure $third $largeText.id 'WORKER_OUTPUT_LIMIT'
    $exactPayload = [Text.Encoding]::UTF8.GetBytes('z' * (16 * 1024))
    $exactText = Invoke-QuotaRequest '/v1/render-jobs?format=Text' $third -Filename 'exact.txt' -Payload $exactPayload -Expected 202
    $exactStatus = Wait-QuotaJob $third $exactText.id
    if ($exactStatus.state -cne 'Succeeded' -or $exactStatus.bytes -ne $exactPayload.Length -or
        $exactStatus.sha256 -cne (Get-QuotaDigest $exactPayload)) {
        throw "A conversion at the exact output quota failed after an over-limit job. $($exactStatus | ConvertTo-Json -Depth 8 -Compress)"
    }

    $process = $child
    $child = $null
    Stop-QuotaService $process
    $tenantDirectory = Get-QuotaTenantDirectory $owner
    $orphan = Join-Path $tenantDirectory ('.upload-' + [guid]::NewGuid().ToString('N'))
    [IO.File]::WriteAllBytes($orphan, $big)

    $child = Start-QuotaService 'restart'
    if (Test-Path -LiteralPath $orphan) { throw 'Startup retained an abandoned upload stage.' }
    if ((Assert-QuotaValidation $owner $first.id) -cne $hash -or
        (Invoke-QuotaRequest $validation @original).id -cne $first.id) {
        throw 'Restart displaced the original result or its idempotency record.'
    }
    $rejectedAfterRestart = @{ Principal = $neighbor; Filename = 'still-full.pdf'; Payload = $medium }
    $null = Invoke-QuotaRequest $validation @rejectedAfterRestart -Expected 429 -Code 'JOB_TENANT_STORAGE_LIMIT'
    $null = Invoke-QuotaRequest $validation @thirdUpload -Expected 429 -Code 'JOB_STORE_STORAGE_LIMIT'
    $newSmall = Invoke-QuotaRequest $validation $owner -Filename 'orphan-recovered.pdf' -Payload $tiny -Expected 202
    $null = Assert-QuotaValidation $owner $newSmall.id
    foreach ($principal in $owner, $foreign, $third) {
        $temporary = @(Get-ChildItem -LiteralPath (Get-QuotaTenantDirectory $principal) -Force -File -Filter '.upload-*')
        if ($temporary.Count) { throw 'A quota verification upload left staging files.' }
    }

    $process = $child
    $child = $null
    Stop-QuotaService $process

    # A small native job can complete between samples. Keep the probe process above each limit across several samples.
    $probeWorker = New-QuotaProbeWorker
    $textConversion = '/v1/render-jobs?format=Text'
    $child = Start-QuotaService 'worker-memory' -MemoryMiB 32 -WorkerPath $probeWorker
    $memoryInput = [Text.Encoding]::UTF8.GetBytes('memory')
    $memoryJob = Invoke-QuotaRequest $textConversion $foreign -Filename 'memory-probe.txt' -Payload $memoryInput -Expected 202
    Assert-QuotaFailure $foreign $memoryJob.id 'WORKER_MEMORY_LIMIT'
    $process = $child
    $child = $null
    Stop-QuotaService $process

    $child = Start-QuotaService 'worker-cpu' -CpuSeconds 1 -WorkerPath $probeWorker
    $cpuInput = [Text.Encoding]::UTF8.GetBytes('cpu')
    $cpuJob = Invoke-QuotaRequest $textConversion $foreign -Filename 'cpu-probe.txt' -Payload $cpuInput -Expected 202
    Assert-QuotaFailure $foreign $cpuJob.id 'WORKER_CPU_LIMIT'
    $process = $child
    $child = $null
    Stop-QuotaService $process

    $child = Start-QuotaService 'worker-limits-restart'
    Assert-QuotaFailure $foreign $memoryJob.id 'WORKER_MEMORY_LIMIT'
    Assert-QuotaFailure $foreign $cpuJob.id 'WORKER_CPU_LIMIT'
    if ((Assert-QuotaValidation $owner $first.id) -cne $hash) {
        throw 'Worker resource failures affected a stored artifact from another tenant.'
    }
    Write-Output 'WORKS_SERVICE_JOB_RESOURCE_QUOTAS_OK'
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
    $http.Dispose()
    try { Stop-QuotaService $child }
    finally {
        $directory = Get-Item -LiteralPath $run -Force
        if ($directory.FullName -ne [IO.Path]::GetFullPath($run) -or $directory.Parent.FullName -ne $outputRoot -or
            $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected quota verification directory.'
        }
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force
    }
}
