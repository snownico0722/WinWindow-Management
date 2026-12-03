[CmdletBinding()]
param(
    [string] $PackageDirectory = 'artifacts',
    [string] $ResultsDirectory = 'TestResults',
    [string] $Fixture = 'artifacts/native-x64/Release/AudioFixture.exe'
)

$ErrorActionPreference = 'Stop'
$env:WINWINDOW_RECOVERY_FIXTURE = (Resolve-Path -LiteralPath $Fixture).Path
$executables = @(
    @{ Name = 'standard'; Path = (Join-Path $PackageDirectory 'WinWindow-win-x64.exe') }
)
$runtimePackage = Join-Path $PackageDirectory 'WinWindow-win-x64-self-contained.exe'
if (Test-Path -LiteralPath $runtimePackage -PathType Leaf) {
    $executables += @{ Name = 'self-contained'; Path = $runtimePackage }
}

foreach ($entry in $executables) {
    $results = Join-Path $ResultsDirectory $entry.Name
    if (Test-Path -LiteralPath $results) { Remove-Item -LiteralPath $results -Recurse -Force }
    $exe = (Resolve-Path -LiteralPath $entry.Path).Path
    $process = Start-Process -FilePath $exe -ArgumentList @('--self-test', ('"{0}"' -f $results)) -PassThru
    $finished = $process.WaitForExit(180000)
    if (-not $finished -and -not $process.HasExited) { $process.Kill($true) }
    $log = Join-Path $results 'smoke-tests.txt'
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }
    if (-not $finished) { throw "Packaged desktop tests timed out for $($entry.Name)." }
    if ($process.ExitCode -ne 0) { throw "Smoke tests failed for $($entry.Name) ($($process.ExitCode))" }
}
