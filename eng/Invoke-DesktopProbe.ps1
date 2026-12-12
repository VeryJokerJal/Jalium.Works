[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Desktop,
    [Parameter(Mandatory)][string] $Root,
    [Parameter(Mandatory)][ValidateSet('reset','software','service')][string] $Mode
)
$ErrorActionPreference = 'Stop'
# Keep test variables in this process tree. Jalium treats an empty JALIUM_WINDOW_SYSTEM
# as an invalid platform, so restoring an absent variable as an empty string breaks later runs.
$start = [Diagnostics.ProcessStartInfo]::new($Desktop)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.Environment['JALIUM_WORKS_DATA'] = $Root
[void]$start.Environment.Remove('JALIUM_WORKS_VERIFY_DISPLAY')
[void]$start.Environment.Remove('JALIUM_WORKS_VERIFY_SERVICE')
if ($Mode -eq 'service') { $start.Environment['JALIUM_WORKS_VERIFY_SERVICE'] = '1' }
else { $start.Environment['JALIUM_WORKS_VERIFY_DISPLAY'] = $Mode }
$start.Environment['JALIUM_DEBUG_DEVICE_REMOVE'] = if ($Mode -eq 'reset') { '1' } else { '0' }
# A forced backend also overrides the native recovery ladder.
[void]$start.Environment.Remove('JALIUM_RENDER_BACKEND')
if ($IsLinux) {
    $start.FileName = 'xvfb-run'
    $start.Environment['JALIUM_WINDOW_SYSTEM'] = 'x11'
    $start.Environment['XDG_SESSION_TYPE'] = 'x11'
    $start.Environment['NO_AT_BRIDGE'] = '1'
    foreach ($argument in @('--auto-servernum','--server-args=-screen 0 1920x1080x24 -dpi 96',$Desktop)) {
        $start.ArgumentList.Add($argument)
    }
}
$child = [Diagnostics.Process]::Start($start)
try {
    $stdout = $child.StandardOutput.ReadToEndAsync()
    $stderr = $child.StandardError.ReadToEndAsync()
    if (!$child.WaitForExit(105000)) {
        $child.Kill($true)
        $child.WaitForExit()
        $stdout.GetAwaiter().GetResult() | Out-Host
        throw 'Desktop recovery timed out.'
    }
    $code = $child.ExitCode
    $lines = $stdout.GetAwaiter().GetResult() -split '\r?\n'
} finally {
    $child.Dispose()
    $stderr.GetAwaiter().GetResult() | Out-Host
}

if ($code -ne 0) {
    $lines | Out-Host
    throw "Desktop verification failed for $Mode (exit $code)."
}
$lines
