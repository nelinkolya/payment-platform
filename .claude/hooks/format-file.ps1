# PostToolUse hook (Edit | Write | MultiEdit): format the file Claude just changed.
#   *.cs                                  -> CSharpier (dotnet tool, see dotnet-tools.json)
#   src/Payment.Web/**/*.{ts,tsx,css,...} -> Prettier (from the web app's node_modules)
# Never blocks: a formatter failure is reported to Claude as context, not as an error.
# Compatible with Windows PowerShell 5.1 and PowerShell 7.

# 'Continue': in Windows PowerShell 5.1, 'Stop' + 2>&1 turns any stderr line of a native tool into an exception.
$ErrorActionPreference = 'Continue'

$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) { exit 0 }
try { $payload = $raw | ConvertFrom-Json } catch { exit 0 }

$file = $payload.tool_input.file_path
if ([string]::IsNullOrWhiteSpace($file) -or -not (Test-Path -LiteralPath $file)) { exit 0 }

$root = $env:CLAUDE_PROJECT_DIR
if ([string]::IsNullOrWhiteSpace($root)) { $root = (Get-Location).Path }
$root = (Resolve-Path -LiteralPath $root).Path
$full = (Resolve-Path -LiteralPath $file).Path
$rootPrefix = $root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar

# Only files inside this repository.
if (-not $full.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { exit 0 }

$web = Join-Path $root 'src\Payment.Web'
$webPrefix = $web + [IO.Path]::DirectorySeparatorChar
$extension = [IO.Path]::GetExtension($full).ToLowerInvariant()
$output = $null
$global:LASTEXITCODE = 0

try {
    if ($extension -eq '.cs') {
        Push-Location $root
        try { $output = & dotnet csharpier format $full 2>&1 } finally { Pop-Location }
    }
    elseif ($full.StartsWith($webPrefix, [StringComparison]::OrdinalIgnoreCase) -and
            @('.ts', '.tsx', '.js', '.jsx', '.css', '.json', '.html', '.md') -contains $extension -and
            $full -notmatch '[\\/](node_modules|dist|coverage)[\\/]') {
        # Run the JS entry point through node, not prettier.cmd: cmd.exe mangles quoted paths with spaces.
        $prettier = Join-Path $web 'node_modules\prettier\bin\prettier.cjs'
        if (Test-Path -LiteralPath $prettier) {
            Push-Location $web
            try { $output = & node $prettier --write --log-level warn $full 2>&1 } finally { Pop-Location }
        }
    }
    else {
        exit 0
    }
}
catch {
    $output = $_.Exception.Message
}

if ($LASTEXITCODE -ne 0 -and $output) {
    $text = ($output | Out-String).Trim()
    $result = @{
        hookSpecificOutput = @{
            hookEventName     = 'PostToolUse'
            additionalContext = "Formatter failed for ${file}:`n$text"
        }
    }
    $result | ConvertTo-Json -Depth 4 -Compress
}

exit 0
