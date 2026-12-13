[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $SdkSamplePath,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$run = [IO.Directory]::CreateDirectory((Join-Path $OutputDirectory ("sessions-" + [Guid]::NewGuid().ToString('N')))).FullName
function New-SessionFixtureValue {
    [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
}
function Get-SessionFixtureDigest([string] $Value) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Value)))
}
$owner = New-SessionFixtureValue
$foreign = New-SessionFixtureValue
$worker = New-SessionFixtureValue
$providerSecret = New-SessionFixtureValue
$providerToken = New-SessionFixtureValue
$tenant = [Guid]::NewGuid()
$subject = [Guid]::NewGuid()
$keys = Join-Path $run 'keys.json'
$settings = Join-Path $run 'identity.json'
@(
    @{tenantId=$tenant; subjectId=$subject; tokenSha256=(Get-SessionFixtureDigest $owner)},
    @{tenantId=([Guid]::NewGuid()); subjectId=$subject; tokenSha256=(Get-SessionFixtureDigest $foreign)},
    @{tenantId=$tenant; subjectId=([Guid]::NewGuid()); externalSubject='organization-employee'},
    @{tenantId=$tenant; subjectId=([Guid]::NewGuid()); tokenSha256=(Get-SessionFixtureDigest $worker); conversionOnly=$true}
) | ConvertTo-Json | Set-Content -LiteralPath $keys -Encoding utf8
$port = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $port.Start()
    $address = "http://127.0.0.1:$($port.LocalEndpoint.Port)"
} finally { $port.Stop() }
$provider = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$process = $null
$sample = $null
function Stop-SessionFixtureProcess($Process) {
    if ($null -ne $Process) {
        if (!$Process.HasExited) { $Process.Kill($true) }
        if (!$Process.WaitForExit(10000)) { throw 'The device session fixture did not stop.' }
        $Process.Dispose()
    }
}
function Start-SessionFixtureService([string] $Label) {
    $options = @{
        FilePath=$ServerPath
        WorkingDirectory=(Split-Path $ServerPath)
        ArgumentList=@('--urls',$address)
        Environment=@{
            JALIUM_WORKS_SERVICE_KEYS=$keys
            JALIUM_WORKS_IDENTITY=$settings
            JALIUM_WORKS_IDENTITY_SECRET=$providerSecret
            JALIUM_WORKS_SESSION_MINUTES='1'
            JALIUM_WORKS_SERVICE_DATA=(Join-Path $run 'store')
            JALIUM_WORKS_WORKER=$WorkerPath
            JALIUM_WORKS_SHARED_CAPACITY__Text__Viewers='3'
            Logging__LogLevel__Default='Warning'
        }
        RedirectStandardOutput=(Join-Path $run "$Label.out")
        RedirectStandardError=(Join-Path $run "$Label.err")
        PassThru=$true
    }
    if ($IsWindows) { $options.WindowStyle='Hidden' }
    $server = Start-Process @options
    try {
        for ($attempt=0; $attempt -lt 100; $attempt++) {
            if ($server.HasExited) { throw 'Session service exited.' }
            try {
                if ((Invoke-RestMethod "$address/healthz" -TimeoutSec 1).status -eq 'ready') { return $server }
            } catch { }
            Start-Sleep -Milliseconds 150
        }
        throw 'Session service was not ready.'
    } catch { Stop-SessionFixtureProcess $server; throw }
}
function Invoke-SessionFixtureRequest([string] $Method, [string] $Path, [string] $Credential, [int] $Expected) {
    $argsForRequest = @{
        Method=$Method
        Uri="$address/v1/$Path"
        Headers=@{Authorization="Bearer $Credential"}
        SkipHttpErrorCheck=$true
        TimeoutSec=10
    }
    if ($Method -eq 'Post' -and $Path -eq 'sessions') {
        $argsForRequest.ContentType='application/json'
        $argsForRequest.Body='{"deviceName":"Fixture"}'
    }
    $response = Invoke-WebRequest @argsForRequest
    if ($response.StatusCode -ne $Expected) { throw "Expected $Expected from $Method $Path, got $($response.StatusCode)." }
    if ($response.Headers['Cache-Control'] -notcontains 'no-store') { throw 'The session reply was cacheable.' }
    if ($Expected -eq 200) { return ($response.Content | ConvertFrom-Json) }
}
function Send-OrganizationFixtureResponse([int] $Index) {
    $accept = $provider.AcceptTcpClientAsync()
    $limit = [DateTimeOffset]::UtcNow.AddSeconds(25)
    while (!$accept.IsCompleted) {
        if ($sample.HasExited -or [DateTimeOffset]::UtcNow -gt $limit) { throw "The identity exchange stopped at $Index." }
        Start-Sleep -Milliseconds 50
    }
    $client = $accept.GetAwaiter().GetResult()
    try {
        $client.ReceiveTimeout=5000
        $stream=$client.GetStream()
        $reader=[IO.StreamReader]::new($stream,[Text.Encoding]::ASCII,$false,4096,$true)
        $line=$reader.ReadLine()
        $headers=@{}
        while ($header=$reader.ReadLine()) {
            $name,$value=$header.Split(':',2)
            $headers[$name]=$value.Trim()
        }
        $basic=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("works:$providerSecret"))
        $length=[int]$headers['Content-Length']
        if ($headers.Authorization -cne "Basic $basic" -or $length -lt 1 -or $length -gt 16384) { throw 'Provider request failed validation.' }
        $body=[char[]]::new($length)
        if ($reader.ReadBlock($body,0,$length) -ne $length) { throw 'Incomplete provider request.' }
        $fields=@{}
        foreach ($pair in ((-join $body).Split('&'))) {
            $name,$value=$pair.Split('=',2)
            $fields[$name]=[Net.WebUtility]::UrlDecode($value)
        }
        if ($Index % 2 -eq 0) {
            $challenge=[Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData(
                [Text.Encoding]::ASCII.GetBytes($fields.code_verifier))).TrimEnd('=').Replace('+','-').Replace('/','_')
            if ($line -notlike 'POST /token HTTP/*' -or $fields.grant_type -ne 'authorization_code' -or
                $fields.redirect_uri -notmatch '^http://127[.]0[.]0[.]1:[0-9]+/works/callback$' -or
                $challenge -cne $fields.code) { throw 'The authorization code did not match its proof.' }
            $reply=@{access_token=$providerToken; token_type='Bearer'}
        } else {
            if ($line -notlike 'POST /inspect HTTP/*' -or $fields.token -cne $providerToken) { throw 'The access token was not introspected.' }
            $reply=@{active=$true; iss=$issuer; sub='organization-employee'; client_id='works'; aud=@('works-api'); scope='works';
                amr=@('mfa'); exp=[DateTimeOffset]::UtcNow.AddMinutes(10).ToUnixTimeSeconds()}
            switch ($Index) {
                1 { $reply.amr=@('pwd') }
                3 { $reply.aud=@('different-api') }
                5 { $reply.sub='unmapped' }
                7 { $reply.iss='untrusted' }
                9 { $reply.exp=1 }
                11 { $reply.scope='another' }
                13 { $reply.active=$false }
                15 { $reply.client_id='other' }
                17 { $reply.nbf=[DateTimeOffset]::UtcNow.AddHours(1).ToUnixTimeSeconds() }
            }
        }
        $data=[Text.Encoding]::UTF8.GetBytes(($reply|ConvertTo-Json -Compress))
        $head=[Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nConnection: close`r`nContent-Type: application/json`r`nContent-Length: $($data.Length)`r`n`r`n")
        $stream.Write($head)
        $stream.Write($data)
        $stream.Flush()
        $reader.Dispose()
    } finally { $client.Dispose() }
}

try {
    $provider.Start()
    $issuer = "http://127.0.0.1:$($provider.LocalEndpoint.Port)"
    @{issuer=$issuer; clientId='works'; audience='works-api'; scope='works';
        authorizeEndpoint="$issuer/authorize"; tokenEndpoint="$issuer/token"; introspectionEndpoint="$issuer/inspect"}
        | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding utf8
    $process = Start-SessionFixtureService 'server'
    $device = Invoke-SessionFixtureRequest Post sessions $owner 200
    $null = Invoke-SessionFixtureRequest Post sessions $device.accessToken 403
    $null = Invoke-SessionFixtureRequest Get files $device.refreshToken 401
    $null = Invoke-SessionFixtureRequest Delete "sessions/$($device.device.id)" $foreign 404
    $next = Invoke-SessionFixtureRequest Post sessions/refresh $device.refreshToken 200
    $null = Invoke-SessionFixtureRequest Get files $device.accessToken 401
    $null = Invoke-SessionFixtureRequest Get files $next.accessToken 200
    $null = Invoke-SessionFixtureRequest Post sessions/refresh $device.refreshToken 401
    $null = Invoke-SessionFixtureRequest Get files $next.accessToken 401
    $null = Invoke-SessionFixtureRequest Post sessions/refresh $next.refreshToken 401
    $null = Invoke-SessionFixtureRequest Get files $worker 403
    $null = Invoke-SessionFixtureRequest Post sessions $worker 403
    $null = Invoke-SessionFixtureRequest Get "jobs/$([Guid]::NewGuid())" $worker 404
    $old = Invoke-SessionFixtureRequest Post sessions $owner 200
    Stop-SessionFixtureProcess $process
    $process=$null
    $process=Start-SessionFixtureService 'restart'
    $null = Invoke-SessionFixtureRequest Get files $old.accessToken 401
    $null = Invoke-SessionFixtureRequest Post sessions/refresh $old.refreshToken 401
    Write-Host 'WORKS_SESSION_REPLAY_OK'
    $expiring = Invoke-SessionFixtureRequest Post sessions $foreign 200
    $options = @{
        FilePath=$SdkSamplePath
        WorkingDirectory=(Split-Path $SdkSamplePath)
        ArgumentList=@('--verify-device-sessions',"$address/")
        Environment=@{ WORKS_TEST_SESSION_KEY=$owner }
        RedirectStandardOutput=(Join-Path $run 'sample.out')
        RedirectStandardError=(Join-Path $run 'sample.err')
        PassThru=$true
    }
    if ($IsWindows) { $options.WindowStyle='Hidden' }
    $sample = Start-Process @options
    for ($i=0; $i -lt 20; $i++) { Send-OrganizationFixtureResponse $i }
    if (!$sample.WaitForExit(30000) -or $sample.ExitCode -ne 0) { throw 'The device session consumer failed.' }
    $proof = Get-Content -LiteralPath $options.RedirectStandardOutput
    if ($proof -notcontains 'WORKS_DEVICE_GRANTS_OK' -or $proof -notcontains 'WORKS_ORGANIZATION_LOGIN_OK') { throw 'The session markers were absent.' }
    $proof | Out-Host
    $until = [DateTimeOffset]$expiring.device.expiresAt
    $lifetime = $until - [DateTimeOffset]$expiring.device.signedInAt
    if ($lifetime.TotalSeconds -ne 60) { throw 'Unexpected session duration.' }
    $delay = ($until - [DateTimeOffset]::UtcNow).TotalMilliseconds
    if ($delay -gt 0) { Start-Sleep -Milliseconds ([int]$delay + 100) }
    $null = Invoke-SessionFixtureRequest Get files $expiring.accessToken 401
    $null = Invoke-SessionFixtureRequest Post sessions/refresh $expiring.refreshToken 401
    Write-Host 'WORKS_SESSION_EXPIRY_OK'
    # On Windows the running server holds an exclusive handle to its redirected output.
    Stop-SessionFixtureProcess $process
    $process=$null
    $secrets=@($owner,$worker,$foreign,$providerToken,$providerSecret,$old.accessToken,$old.refreshToken,$expiring.accessToken,$expiring.refreshToken,
        $next.accessToken,$next.refreshToken,$device.accessToken,$device.refreshToken)
    foreach ($file in Get-ChildItem -LiteralPath $run -Recurse -File) {
        $content = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($file.FullName))
        foreach ($secret in $secrets) {
            if ($content.Contains($secret,[StringComparison]::Ordinal)) { throw 'Session credentials were persisted.' }
        }
    }
    Write-Host 'WORKS_SESSION_STORAGE_OK'
} finally {
    Stop-SessionFixtureProcess $sample
    Stop-SessionFixtureProcess $process
    $provider.Stop()
    if (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Force }
}
