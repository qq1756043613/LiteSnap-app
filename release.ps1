param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Message = "Release v$Version",

    [switch]$SkipPush
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csprojPath = Join-Path $scriptDir "LiteSnap\LiteSnap.csproj"
$publishDir = Join-Path $scriptDir "publish"
$localExePath = Join-Path (Split-Path -Parent $scriptDir) "LiteSnap.exe"

Write-Host "==> 1. Updating version in LiteSnap.csproj to $Version" -ForegroundColor Cyan
$content = Get-Content -Path $csprojPath -Raw -Encoding UTF8
$content = [regex]::Replace($content, '<Version>[^<]+</Version>', "<Version>$Version</Version>")
$content = [regex]::Replace($content, '<AssemblyVersion>[^<]+</AssemblyVersion>', "<AssemblyVersion>$Version.0</AssemblyVersion>")
$content = [regex]::Replace($content, '<FileVersion>[^<]+</FileVersion>', "<FileVersion>$Version.0</FileVersion>")
Set-Content -Path $csprojPath -Value $content -Encoding UTF8 -NoNewline

Write-Host "==> 2. Building single-file LiteSnap.exe" -ForegroundColor Cyan
Get-Process LiteSnap -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

dotnet publish $csprojPath -c Release -r win-x64 `
    -p:SelfContained=false `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Copy-Item (Join-Path $publishDir "LiteSnap.exe") $localExePath -Force
Start-Process -FilePath $localExePath
Write-Host "    Updated local exe: $localExePath" -ForegroundColor Green

Push-Location $scriptDir
try {
    Write-Host "==> 3. Committing and tagging v$Version" -ForegroundColor Cyan
    git add -A
    git commit -m $Message
    git tag -a "v$Version" -m $Message

    if (-not $SkipPush) {
        Write-Host "==> 4. Pushing main and tag v$Version to GitHub" -ForegroundColor Cyan
        git push origin main
        git push origin "v$Version"
        Write-Host "`nDone! GitHub Actions will automatically build & publish Release v$Version." -ForegroundColor Green
        Write-Host "On your other PC: right-click LiteSnap tray icon -> 检查更新 to one-click update!" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
