param(
    [ValidateSet("publish", "update")]
    [string]$Mode = "publish"
)

$OutputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$ScriptDir  = Split-Path -Parent $MyInvocation.MyCommand.Path
$RootDir    = Split-Path -Parent $ScriptDir
$CsprojPath = Join-Path $ScriptDir "LiteSnap\LiteSnap.csproj"
$PublishDir = Join-Path $ScriptDir "publish"
$ExePath    = Join-Path $RootDir "LiteSnap.exe"
$DefaultRepoUrl = "https://github.com/qq1756043613/LiteSnap-app.git"
$RawExeUrl      = "https://raw.githubusercontent.com/qq1756043613/LiteSnap-app/main/LiteSnap.exe"
$ReleaseExeUrl  = "https://github.com/qq1756043613/LiteSnap-app/releases/latest/download/LiteSnap.exe"

function Find-Git {
    $candidates = @(
        "D:\Git\cmd\git.exe",
        "C:\Program Files\Git\cmd\git.exe",
        "C:\Program Files (x86)\Git\cmd\git.exe"
    )
    foreach ($p in $candidates) {
        if (Test-Path $p) { return $p }
    }
    $cmd = Get-Command git -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

function Find-Dotnet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = "C:\Program Files\dotnet\dotnet.exe"
    if (Test-Path $fallback) { return $fallback }
    return $null
}

function Pause-Exit([int]$Code = 0) {
    Write-Host ""
    Read-Host "按回车键关闭窗口..." | Out-Null
    exit $Code
}

function Stop-LiteSnap {
    $procs = Get-Process -Name "LiteSnap" -ErrorAction SilentlyContinue
    if ($procs) {
        $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 450
    }
}

function Start-LiteSnap {
    if (Test-Path $ExePath) {
        Start-Process -FilePath $ExePath -WorkingDirectory $RootDir
    }
}

function Invoke-GitCapture([string]$GitExe, [string[]]$GitArgs) {
    Push-Location $RootDir
    try {
        $output = & $GitExe @GitArgs 2>&1
        return @{
            Ok  = ($LASTEXITCODE -eq 0)
            Out = ($output -join "`n").Trim()
        }
    }
    finally {
        Pop-Location
    }
}

function Invoke-GitLive([string]$GitExe, [string[]]$GitArgs) {
    Push-Location $RootDir
    try {
        & $GitExe @GitArgs
        return ($LASTEXITCODE -eq 0)
    }
    finally {
        Pop-Location
    }
}

function Rebuild-LocalExeIfNeeded {
    $dotnet = Find-Dotnet
    if (-not $dotnet -or -not (Test-Path $CsprojPath)) {
        return $true
    }

    # Rebuild if LiteSnap.exe is missing or any source file is newer than LiteSnap.exe
    $needBuild = -not (Test-Path $ExePath)
    if (-not $needBuild) {
        $exeTime = (Get-Item $ExePath).LastWriteTimeUtc
        $newerSrc = Get-ChildItem (Join-Path $ScriptDir "LiteSnap") -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object {
                $_.FullName -notmatch '\\(bin|obj)\\' -and $_.LastWriteTimeUtc -gt $exeTime
            } | Select-Object -First 1
        if ($newerSrc) { $needBuild = $true }
    }

    if (-not $needBuild) {
        return $true
    }

    Write-Host "检测到源码更新，正在重新编译单文件 LiteSnap.exe ..." -ForegroundColor Cyan
    Stop-LiteSnap
    if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force -ErrorAction SilentlyContinue }

    & $dotnet publish $CsprojPath -c Release -r win-x64 `
        -p:SelfContained=false `
        -p:PublishSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $PublishDir

    if ($LASTEXITCODE -ne 0) {
        Write-Host "[错误] 编译 LiteSnap.exe 失败，已终止发布。" -ForegroundColor Red
        Start-LiteSnap
        return $false
    }

    Copy-Item (Join-Path $PublishDir "LiteSnap.exe") $ExePath -Force

    # Auto-clean temporary build directories (obj/bin/publish) to keep folder under ~1 MB
    foreach ($tmpDir in @($PublishDir, (Join-Path $ScriptDir "LiteSnap\bin"), (Join-Path $ScriptDir "LiteSnap\obj"))) {
        if (Test-Path $tmpDir) { Remove-Item $tmpDir -Recurse -Force -ErrorAction SilentlyContinue }
    }

    Start-LiteSnap
    Write-Host "本地 LiteSnap.exe 已更新编译并清理临时缓存。" -ForegroundColor Green
    Write-Host ""
    return $true
}

function Do-Publish {
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host "   LiteSnap 程序发布更新（推送到 GitHub）" -ForegroundColor Cyan
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host ""

    $git = Find-Git
    if (-not $git) {
        Write-Host "[错误] 未检测到 Git，请先安装 Git 后再执行发布。" -ForegroundColor Red
        Pause-Exit 1
    }

    if (-not (Test-Path (Join-Path $RootDir ".git"))) {
        Write-Host "[错误] 当前目录尚未初始化 Git 仓库。" -ForegroundColor Red
        Pause-Exit 1
    }

    $remote = Invoke-GitCapture $git @("remote", "get-url", "origin")
    if (-not $remote.Ok -or -not $remote.Out) {
        Write-Host "尚未绑定程序仓库地址，默认参考：$DefaultRepoUrl"
        $url = (Read-Host "请粘贴 GitHub 仓库 HTTPS 地址后回车").Trim()
        if (-not $url) {
            Write-Host "`n已取消。"
            Pause-Exit 0
        }
        $added = Invoke-GitCapture $git @("remote", "add", "origin", $url)
        if (-not $added.Ok) {
            Write-Host "`n[错误] 绑定远程仓库失败：$($added.Out)" -ForegroundColor Red
            Pause-Exit 1
        }
        Write-Host "`n已绑定程序仓库: $url`n" -ForegroundColor Green
    } else {
        Write-Host "当前程序仓库: $($remote.Out)" -ForegroundColor Gray
        Write-Host ""
    }

    if (-not (Rebuild-LocalExeIfNeeded)) {
        Pause-Exit 1
    }

    $status = Invoke-GitCapture $git @("status", "--porcelain")
    if ($status.Ok -and $status.Out) {
        Write-Host "检测到以下程序文件变更（已自动忽略所有截图图片）：" -ForegroundColor Yellow
        Invoke-GitLive $git @("status", "-s") | Out-Null
        Write-Host ""
        $note = (Read-Host "请输入本次更新说明（直接回车使用默认时间）").Trim()
        $msg = if ($note) { $note } else { "update: $(Get-Date -Format 'yyyy-MM-dd HH:mm')" }

        if (-not (Invoke-GitLive $git @("add", "-A")) -or -not (Invoke-GitLive $git @("commit", "-m", $msg))) {
            Write-Host "`n[错误] 提交变更失败。" -ForegroundColor Red
            Pause-Exit 1
        }
    } else {
        Write-Host "本地程序没有新的未提交改动，将直接推送到 GitHub..." -ForegroundColor Gray
    }

    Write-Host "`n正在推送到 GitHub..." -ForegroundColor Cyan
    Invoke-GitCapture $git @("branch", "-M", "main") | Out-Null
    $pushed = Invoke-GitLive $git @("push", "-u", "origin", "main")
    if (-not $pushed) {
        Write-Host "`n[提示] 推送失败，请检查网络连接或 GitHub 登录授权。" -ForegroundColor Red
        Pause-Exit 1
    }

    Write-Host "`n[完成] 最新版 LiteSnap 程序已发布到 GitHub！" -ForegroundColor Green
    Write-Host "在其他电脑上双击「更新程序.bat」即可自动同步升级。" -ForegroundColor Green
    Pause-Exit 0
}

function Download-LatestExeFallback {
    $tempFile = Join-Path $env:TEMP ("LiteSnap_dl_" + [Guid]::NewGuid().ToString("N") + ".exe")
    $urls = @($RawExeUrl, $ReleaseExeUrl)

    foreach ($url in $urls) {
        try {
            Write-Host "  尝试下载: $url" -ForegroundColor Gray
            Invoke-WebRequest -Uri $url -OutFile $tempFile -UseBasicParsing -TimeoutSec 30
            $bytes = [System.IO.File]::ReadAllBytes($tempFile)
            if ($bytes.Length -ge 10240 -and $bytes[0] -eq 0x4D -and $bytes[1] -eq 0x5A) {
                Copy-Item $tempFile $ExePath -Force
                Remove-Item $tempFile -Force -ErrorAction SilentlyContinue
                return $true
            }
            Remove-Item $tempFile -Force -ErrorAction SilentlyContinue
        }
        catch {
            Remove-Item $tempFile -Force -ErrorAction SilentlyContinue
        }
    }
    return $false
}

function Do-Update {
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host "       LiteSnap 自动同步升级程序" -ForegroundColor Cyan
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host ""

    Write-Host "[1/3] 正在安全关闭运行中的 LiteSnap（不会影响你的截图文件）..." -ForegroundColor Yellow
    Stop-LiteSnap

    Write-Host "[2/3] 正在从 GitHub 拉取最新版程序..." -ForegroundColor Yellow
    $git = Find-Git
    $hasGitRepo = Test-Path (Join-Path $RootDir ".git")
    $updated = $false

    if ($git -and $hasGitRepo) {
        $updated = Invoke-GitLive $git @("pull", "--ff-only", "origin", "main")
        if (-not $updated) {
            Write-Host "`n快速合并未命中，尝试 rebase 拉取..." -ForegroundColor Gray
            $updated = Invoke-GitLive $git @("pull", "--rebase", "origin", "main")
        }
    } else {
        Write-Host "未检测到 Git 仓库，自动切换为直接从 GitHub 下载最新版 LiteSnap.exe ..." -ForegroundColor Gray
        $updated = Download-LatestExeFallback
    }

    if (-not $updated) {
        Write-Host "`n[错误] 拉取更新失败，请检查网络连接或本地是否有冲突。" -ForegroundColor Red
        Start-LiteSnap
        Pause-Exit 1
    }

    Write-Host "`n[3/3] 更新完成，正在重新启动 LiteSnap..." -ForegroundColor Yellow
    Start-LiteSnap

    Write-Host "`n[完成] 已成功升级到最新版本！" -ForegroundColor Green
    Start-Sleep -Milliseconds 1500
    exit 0
}

if ($Mode -eq "update") {
    Do-Update
} else {
    Do-Publish
}
