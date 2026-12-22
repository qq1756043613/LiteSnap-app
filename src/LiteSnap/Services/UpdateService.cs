using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LiteSnap.Models;

namespace LiteSnap.Services;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    Version CurrentVersion,
    Version? LatestVersion,
    string TagName,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? AssetDownloadUrl,
    long AssetSizeBytes,
    string? ErrorMessage);

public sealed class UpdateService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LiteSnap", GetCurrentVersionString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        if (v is null) return new Version(1, 0, 0);
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static string GetCurrentVersionString()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static string NormalizeRepoSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return AppSettings.DefaultUpdateRepo;

        var s = raw.Trim();
        if (s.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["https://github.com/".Length..];
        else if (s.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["http://github.com/".Length..];
        else if (s.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
            s = s["git@github.com:".Length..];

        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        s = s.Trim('/');
        return s.Contains('/') ? s : AppSettings.DefaultUpdateRepo;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(AppSettings settings, CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        var repo = NormalizeRepoSlug(settings.UpdateRepo);
        var url = $"https://api.github.com/repos/{repo}/releases/latest";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(settings.GitHubToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.GitHubToken.Trim());
            }

            using var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    Success: true,
                    HasUpdate: false,
                    CurrentVersion: current,
                    LatestVersion: current,
                    TagName: $"v{GetCurrentVersionString()}",
                    ReleaseNotes: string.Empty,
                    ReleasePageUrl: $"https://github.com/{repo}/releases",
                    AssetDownloadUrl: null,
                    AssetSizeBytes: 0,
                    ErrorMessage: "仓库尚未发布任何 Release 版本");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false, false, current, null, string.Empty, string.Empty,
                    $"https://github.com/{repo}/releases", null, 0,
                    $"GitHub 接口返回 {(int)resp.StatusCode} ({resp.ReasonPhrase})");
            }

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
            string htmlUrl = root.TryGetProperty("html_url", out var htmlProp)
                ? htmlProp.GetString() ?? $"https://github.com/{repo}/releases"
                : $"https://github.com/{repo}/releases";

            Version? latest = ParseTagVersion(tagName);
            string? exeUrl = null;
            long exeSize = 0;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
                    string dlUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() ?? "" : "";
                    long size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var s) ? s : 0;

                    if (name.Equals("LiteSnap.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = dlUrl;
                        exeSize = size;
                        break;
                    }
                    if (exeUrl is null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = dlUrl;
                        exeSize = size;
                    }
                }
            }

            bool hasUpdate = latest is not null && latest > current;
            return new UpdateCheckResult(
                Success: true,
                HasUpdate: hasUpdate,
                CurrentVersion: current,
                LatestVersion: latest,
                TagName: tagName,
                ReleaseNotes: string.IsNullOrWhiteSpace(body) ? "包含最新功能优化与问题修复。" : body.Trim(),
                ReleasePageUrl: htmlUrl,
                AssetDownloadUrl: exeUrl,
                AssetSizeBytes: exeSize,
                ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(false, false, current, null, string.Empty, string.Empty,
                $"https://github.com/{repo}/releases", null, 0, "检查更新已取消");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, current, null, string.Empty, string.Empty,
                $"https://github.com/{repo}/releases", null, 0, $"无法连接 GitHub：{ex.Message}");
        }
    }

    public async Task<string> DownloadAssetToTempAsync(
        UpdateCheckResult info,
        AppSettings settings,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl))
            throw new InvalidOperationException("该 Release 未包含可下载的 LiteSnap.exe 文件。");

        string safeTag = string.Concat(info.TagName.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-'));
        if (string.IsNullOrWhiteSpace(safeTag)) safeTag = "latest";

        string tempPath = Path.Combine(Path.GetTempPath(), $"LiteSnap_update_{safeTag}_{Guid.NewGuid():N}.exe");

        using var req = new HttpRequestMessage(HttpMethod.Get, info.AssetDownloadUrl);
        if (!string.IsNullOrWhiteSpace(settings.GitHubToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.GitHubToken.Trim());
        }

        using var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        dlClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LiteSnap", GetCurrentVersionString()));

        using var resp = await dlClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;
        await using var srcStream = await resp.Content.ReadAsStreamAsync(ct);
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            byte[] buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await srcStream.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                if (totalBytes > 0)
                {
                    progress?.Report(Math.Clamp((double)received / totalBytes, 0.0, 1.0));
                }
            }
        }

        // Verify downloaded file is a valid Windows PE executable ('MZ' header)
        var fi = new FileInfo(tempPath);
        if (!fi.Exists || fi.Length < 10240)
        {
            TryDeleteFile(tempPath);
            throw new InvalidOperationException("下载文件不完整，已取消更新。");
        }

        byte[] header = new byte[2];
        await using (var checkFs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _ = await checkFs.ReadAsync(header.AsMemory(0, 2), ct);
        }
        if (header[0] != 0x4D || header[1] != 0x5A) // 'M', 'Z'
        {
            TryDeleteFile(tempPath);
            throw new InvalidOperationException("下载内容不是有效的可执行程序（可能被网络代理拦截），请点击「在浏览器打开」手动下载。");
        }

        progress?.Report(1.0);
        return tempPath;
    }

    public static void LaunchSelfReplaceAndRestart(string downloadedExePath)
    {
        string currentExe = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法定位当前程序路径。");

        int pid = Environment.ProcessId;
        string scriptPath = Path.Combine(Path.GetTempPath(), $"litesnap_apply_{Guid.NewGuid():N}.cmd");

        // Escape '%' just in case paths contain '%'
        string safeTarget = currentExe.Replace("%", "%%");
        string safeSource = downloadedExePath.Replace("%", "%%");

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("setlocal");
        sb.AppendLine($"set \"PID={pid}\"");
        sb.AppendLine($"set \"SRC={safeSource}\"");
        sb.AppendLine($"set \"DST={safeTarget}\"");
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":waitloop");
        sb.AppendLine("tasklist /FI \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul");
        sb.AppendLine("if %errorlevel%==0 (");
        sb.AppendLine("  set /a tries+=1");
        sb.AppendLine("  if %tries% GEQ 40 goto do_copy");
        sb.AppendLine("  ping 127.0.0.1 -n 2 >nul");
        sb.AppendLine("  goto waitloop");
        sb.AppendLine(")");
        sb.AppendLine(":do_copy");
        sb.AppendLine("set /a ctry=0");
        sb.AppendLine(":copyloop");
        sb.AppendLine("copy /Y \"%SRC%\" \"%DST%\" >nul 2>&1");
        sb.AppendLine("if %errorlevel% NEQ 0 (");
        sb.AppendLine("  set /a ctry+=1");
        sb.AppendLine("  if %ctry% LSS 15 (");
        sb.AppendLine("    ping 127.0.0.1 -n 2 >nul");
        sb.AppendLine("    goto copyloop");
        sb.AppendLine("  )");
        sb.AppendLine(")");
        sb.AppendLine("del /F /Q \"%SRC%\" >nul 2>&1");
        sb.AppendLine("start \"\" \"%DST%\"");
        sb.AppendLine("del /F /Q \"%~f0\" >nul 2>&1");

        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/C \"\"{scriptPath}\"\"",
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }

    private static Version? ParseTagVersion(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        string s = tag.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash >= 0) s = s[..dash];
        var parts = s.Split('.');
        if (parts.Length == 2) s += ".0";
        return Version.TryParse(s, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
