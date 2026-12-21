param([Parameter(Mandatory = $true)][string]$Executable)

$ErrorActionPreference = 'Stop'
$output = & $Executable run examples/01_basics.lumen
if ($LASTEXITCODE -ne 0 -or ($output -join "`n").Trim() -ne '50') { throw 'Example output did not match 50' }
& $Executable test examples
if ($LASTEXITCODE -ne 0) { throw 'Lumen example tests failed' }
$invalid = Join-Path $env:RUNNER_TEMP 'invalid.lumen'
[IO.File]::WriteAllText($invalid, "let x =`n")
$diagnostic = & $Executable run $invalid 2>&1 | Out-String
if ($LASTEXITCODE -eq 0 -or $diagnostic -notmatch 'LUM0002') { throw 'Expected a syntax error diagnostic' }

# The invalid program is expected to fail; the verification itself passed.
exit 0
