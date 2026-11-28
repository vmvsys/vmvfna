# CI helper: runs the (windowed) executable with arguments, waits for it and returns its exit code.
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string[]]$Arguments, [int]$TimeoutSeconds = 300)
$process = Start-Process -FilePath $Exe -ArgumentList $Arguments -PassThru
$null = $process.Handle
if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
    $process.Kill()
    Write-Host "TIMEOUT after $TimeoutSeconds s"
    exit 124
}
Write-Host "Exit code $($process.ExitCode)"
exit $process.ExitCode
