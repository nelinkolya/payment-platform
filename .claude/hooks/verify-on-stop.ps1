# Stop hook: before Claude ends its turn, verify uncommitted changes still build and pass fast tests.
#   backend changed  (src/**/*.cs|csproj, tests/**, *.props, global.json) -> dotnet build + unit tests
#   frontend changed (src/Payment.Web/**)                                  -> typecheck + lint + vitest
# Integration tests (Docker) are not run here: they are slow; CI and the test-runner agent cover them.
#
# On failure: exit 2 with the errors on stderr, so Claude keeps working and fixes them.
# A passing state is remembered by a hash of the working tree, so an unchanged tree is not re-checked.
# If this hook already blocked once in a row (stop_hook_active), it reports but does not block again,
# to avoid an endless loop.
# Compatible with Windows PowerShell 5.1 and PowerShell 7.

$ErrorActionPreference = 'Continue'

$raw = [Console]::In.ReadToEnd()
$payload = $null
if (-not [string]::IsNullOrWhiteSpace($raw)) {
    try { $payload = $raw | ConvertFrom-Json } catch { $payload = $null }
}
$alreadyBlocked = $payload -and $payload.stop_hook_active

$root = $env:CLAUDE_PROJECT_DIR
if ([string]::IsNullOrWhiteSpace($root)) { $root = (Get-Location).Path }
Set-Location -LiteralPath $root

# Changed paths vs HEAD (staged or not; a rename yields its new path) plus untracked, non-ignored files.
# core.quotePath=false keeps non-ASCII paths unquoted.
$changed = @(git -c core.quotePath=false diff HEAD --name-only 2>$null) +
           @(git -c core.quotePath=false ls-files --others --exclude-standard 2>$null)
$changed = @($changed | Where-Object { $_ })
if ($changed.Count -eq 0) { exit 0 }

$backend = @($changed | Where-Object {
    ($_ -match '^(src|tests)/' -and $_ -notmatch '^src/Payment\.Web/') -or
    $_ -match '^(Directory\.(Build|Packages)\.props|global\.json|nuget\.config|PaymentPlatform\.slnx)$'
})
$frontend = @($changed | Where-Object { $_ -match '^src/Payment\.Web/' })
if ($backend.Count -eq 0 -and $frontend.Count -eq 0) { exit 0 }

# Fingerprint of the working tree: diff against HEAD plus hashes of untracked files.
$untracked = @(git ls-files --others --exclude-standard 2>$null)
$fingerprintSource = (git diff HEAD --no-color 2>$null | Out-String)
if ($untracked.Count -gt 0) { $fingerprintSource += (git hash-object -- $untracked 2>$null | Out-String) }
$sha = [Security.Cryptography.SHA256]::Create()
$fingerprint = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($fingerprintSource))) -replace '-', ''

$stateFile = Join-Path $root '.claude\.verify-state'
if ((Test-Path -LiteralPath $stateFile) -and ((Get-Content -LiteralPath $stateFile -Raw).Trim() -eq $fingerprint)) { exit 0 }

$failures = New-Object System.Collections.Generic.List[string]

function Invoke-Check([string]$name, [string]$workingDirectory, [scriptblock]$command) {
    Push-Location -LiteralPath $workingDirectory
    # Reset first: if the tool is missing from PATH, $LASTEXITCODE would otherwise keep a stale 0.
    $global:LASTEXITCODE = 0
    $ok = $true
    try { $output = & $command 2>&1 | Out-String; $ok = $? }
    catch { $output = $_.Exception.Message; $ok = $false }
    finally { Pop-Location }
    if (-not $ok -or $LASTEXITCODE -ne 0) {
        # Keep the report short: error lines first, else the tail of the output.
        $lines = $output -split "`r?`n"
        $errors = @($lines | Where-Object { $_ -match '(error|failed|FAIL)' } | Select-Object -First 25)
        if ($errors.Count -eq 0) { $errors = @($lines | Select-Object -Last 25) }
        $script:failures.Add("### $name`n" + ($errors -join "`n"))
    }
}

if ($backend.Count -gt 0) {
    Invoke-Check 'dotnet build' $root { dotnet build --nologo -v q -clp:NoSummary }
    if ($failures.Count -eq 0) {
        Invoke-Check 'unit tests' $root { dotnet test --project tests/UnitTests --no-build }
    }
}

if ($frontend.Count -gt 0) {
    $web = Join-Path $root 'src\Payment.Web'
    if (Test-Path -LiteralPath (Join-Path $web 'node_modules')) {
        Invoke-Check 'web typecheck' $web { npm run --silent typecheck }
        Invoke-Check 'web lint' $web { npm run --silent lint }
        Invoke-Check 'web tests' $web { npm run --silent test:run }
    }
    else {
        # Not a pass: nothing was checked, so this state must not be cached as passing.
        $failures.Add("### web`nsrc/Payment.Web/node_modules is missing: run npm ci in src/Payment.Web.")
    }
}

if ($failures.Count -eq 0) {
    Set-Content -LiteralPath $stateFile -Value $fingerprint -NoNewline
    exit 0
}

$report = "Verification failed for uncommitted changes:`n`n" + ($failures -join "`n`n")

if ($alreadyBlocked) {
    # Already blocked once in a row: tell the user, let Claude stop.
    @{ systemMessage = $report } | ConvertTo-Json -Compress
    exit 0
}

[Console]::Error.WriteLine($report + "`n`nFix these before finishing.")
exit 2
