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
    # A forced backend also overrides the native recovery ladder. Exercise normal automatic selection.
    [Environment]::SetEnvironmentVariable('JALIUM_RENDER_BACKEND', $null)
    if ($IsLinux) {
        $env:JALIUM_WINDOW_SYSTEM = 'x11'
        $env:XDG_SESSION_TYPE = 'x11'
        $env:NO_AT_BRIDGE = '1'
    }
    foreach ($mode in @('reset','software')) {
        $env:JALIUM_WORKS_VERIFY_DISPLAY = $mode
        $env:JALIUM_DEBUG_DEVICE_REMOVE = if ($mode -eq 'reset') { '1' } else { '0' }
        if ($IsLinux) {
            $lines = & timeout --kill-after=8s 105s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' $Desktop
            $code = $LASTEXITCODE
        } else {
            # The private runner needs the application's Shown event. Suppress the console, not the test surface.
            $start = [Diagnostics.ProcessStartInfo]::new($Desktop)
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            $child = [Diagnostics.Process]::Start($start)
            try {
                $stdout = $child.StandardOutput.ReadToEndAsync()
                $stderr = $child.StandardError.ReadToEndAsync()
                if (!$child.WaitForExit(105000)) {
                    $child.Kill($true)
                    $child.WaitForExit()
                    $stdout.GetAwaiter().GetResult() | Out-Host
                    throw 'Display recovery timed out.'
                }
                $code = $child.ExitCode
                $lines = $stdout.GetAwaiter().GetResult() -split '\r?\n'
            } finally {
                $child.Dispose()
                $stderr.GetAwaiter().GetResult() | Out-Host
            }
        }
        $lines | Out-Host
        $marker = if ($mode -eq 'reset') { 'WORKS_DISPLAY_RECOVERY_OK' } else { 'WORKS_DISPLAY_SOFTWARE_OK' }
        if ($code -ne 0 -or $lines -notcontains $marker -or
            ($mode -eq 'reset' -and $lines -notcontains 'WORKS_DISPLAY_CHECKPOINT_OK') -or
            ($mode -eq 'software' -and $lines -notcontains 'WORKS_DISPLAY_WINDOWS_OK')) {
            throw "Display verification failed for $mode (exit $code)."
        }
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
