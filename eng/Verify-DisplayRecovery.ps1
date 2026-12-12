[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Desktop,
    [Parameter(Mandatory)][string] $TemporaryRoot
)
$ErrorActionPreference = 'Stop'
$root = Join-Path $TemporaryRoot ('display-check-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
$variables = @('JALIUM_WORKS_DATA','JALIUM_WORKS_VERIFY_DISPLAY','JALIUM_DEBUG_DEVICE_REMOVE',
    'JALIUM_RENDER_BACKEND','JALIUM_WINDOW_SYSTEM','XDG_SESSION_TYPE','NO_AT_BRIDGE')
$old = @{}
foreach ($name in $variables) { $old[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    $env:JALIUM_WORKS_DATA = $root
    '{"initialized":true,"recoveryEnabled":true}' | Set-Content -LiteralPath (Join-Path $root 'workspace.json') -Encoding utf8
    $env:JALIUM_WORKS_VERIFY_DISPLAY = 'reset'
    $env:JALIUM_DEBUG_DEVICE_REMOVE = '1'
    if ($IsLinux) {
        $env:JALIUM_WINDOW_SYSTEM = 'x11'
        $env:XDG_SESSION_TYPE = 'x11'
        $env:NO_AT_BRIDGE = '1'
        $env:JALIUM_RENDER_BACKEND = 'vulkan'
        $lines = & timeout --kill-after=8s 105s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' $Desktop
        $code = $LASTEXITCODE
    } else {
        $env:JALIUM_RENDER_BACKEND = 'd3d12'
        $stdout = Join-Path $root 'display.stdout'
        $stderr = Join-Path $root 'display.stderr'
        $child = Start-Process -FilePath $Desktop -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
        try {
            if (!$child.WaitForExit(105000)) {
                $child.Kill($true)
                $child.WaitForExit()
                throw 'Display recovery timed out.'
            }
            $code = $child.ExitCode
            $lines = Get-Content -LiteralPath $stdout
        } finally {
            $child.Dispose()
            Get-Content -LiteralPath $stderr | Out-Host
        }
    }
    $lines | Out-Host
    if ($code -ne 0 -or $lines -notcontains 'WORKS_DISPLAY_RECOVERY_OK') {
        throw "Device recovery failed (exit $code)."
    }
} finally {
    foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $old[$name]) }
    $parent = [IO.Path]::GetFullPath($TemporaryRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $target = (Resolve-Path -LiteralPath $root).ProviderPath
    if ([IO.Path]::GetDirectoryName($target) -ceq $parent -and
        [IO.Path]::GetFileName($target) -cmatch '^display-check-[0-9a-f]{32}$' -and
        !(Get-Item -LiteralPath $target -Force).LinkType) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
