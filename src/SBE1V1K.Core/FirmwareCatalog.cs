using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SBE1V1K.Core;

public record FirmwareAsset(string Source, string Release, string Name, long? Bytes,
    string? Sha256, Uri DownloadUrl)
{
    public string SizeText => Bytes is long n ? $"{n/1048576d:F2} MiB" : "未列出";
    public string DigestText => Sha256 is null ? "需要可信 SHA256" : "已列出 SHA256";
}

public static class FirmwareCatalog
{
    private const string OfficialRoot = "https://downloads.openwrt.org/snapshots/targets/qualcommbe/ipq95xx/";
    private const string OfficialFile = "openwrt-qualcommbe-ipq95xx-askey_sbe1v1k-squashfs-sysupgrade.bin";
    private const long MaxAssetBytes = 256L * 1024 * 1024;
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "downloads.openwrt.org", "api.github.com", "github.com",
        "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    };
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    { Timeout = Timeout.InfiniteTimeSpan };

    private static bool AllowedUrl(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 &&
        uri.UserInfo.Length == 0 && AllowedHosts.Contains(uri.Host);

    public static bool IsCandidate(string name) =>
        !name.Contains('/') && !name.Contains('\\') && name.Length <= 240 &&
        Regex.IsMatch(name, @"^[A-Za-z0-9._+-]+$") &&
        name.Contains("sbe1v1k", StringComparison.OrdinalIgnoreCase) &&
        (name.EndsWith("-sysupgrade.bin", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith("-sysupgrade.tar", StringComparison.OrdinalIgnoreCase));

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, bool githubApi, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            if (!AllowedUrl(uri)) throw new InvalidDataException("拒绝非受支持的 HTTPS 下载地址");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("SBE1V1K-Flasher/0.2");
            if (githubApi && uri.Host == "api.github.com")
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
            var result = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (result.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = result.Headers.Location;
                result.Dispose();
                if (location == null) throw new IOException("重定向没有目标");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            if (!result.IsSuccessStatusCode)
            {
                var status = result.StatusCode;
                result.Dispose();
                throw new HttpRequestException($"请求失败：HTTP {(int)status} {status}。GitHub 公共 API 可能存在速率限制。");
            }
            return result;
        }
        throw new IOException("重定向次数超限");
    }

    private static async Task<string> ReadTextAsync(Uri uri, bool api, int maxBytes, CancellationToken token)
    {
        using var result = await GetAsync(uri, api, token);
        if (result.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("响应过大");
        await using var input = await result.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        int n;
        while ((n = await input.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (output.Length + n > maxBytes) throw new InvalidDataException("响应过大");
            output.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    public static async Task<IReadOnlyList<FirmwareAsset>> OfficialAsync(CancellationToken token)
    {
        string text = await ReadTextAsync(new Uri(OfficialRoot + "sha256sums"), false, 20 * 1024 * 1024, token);
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(text);
        while (lines.ReadLine() is string line)
        {
            var match = Regex.Match(line.Trim(), @"^([a-fA-F0-9]{64})\s+\*?(\S+)$");
            if (match.Success && match.Groups[2].Value == OfficialFile)
                values.Add(match.Groups[1].Value.ToLowerInvariant());
        }
        if (values.Count != 1) throw new InvalidDataException("官方清单没有唯一匹配的 SBE1V1K 固件条目");
        return new[] { new FirmwareAsset("OpenWrt 官方", "Snapshot（滚动版本）",
            OfficialFile, null, values.Single(), new Uri(OfficialRoot + OfficialFile)) };
    }

    public static async Task<IReadOnlyList<FirmwareAsset>> GitHubAsync(string repository, CancellationToken token)
    {
        repository = repository.Trim();
        if (!Regex.IsMatch(repository, @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9_.-]{1,100}$"))
            throw new ArgumentException("GitHub 仓库格式应为 owner/repo，例如 openwrt/openwrt");
        var url = new Uri($"https://api.github.com/repos/{repository}/releases?per_page=25");
        string text = await ReadTextAsync(url, true, 12 * 1024 * 1024, token);
        using var parsed = JsonDocument.Parse(text);
        if (parsed.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Release 响应格式不正确");
        var assets = new List<FirmwareAsset>();
        foreach (var release in parsed.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            string tag = StringValue(release, "tag_name") ?? "未知版本";
            if (release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
                tag += " [预发布]";
            if (!release.TryGetProperty("assets", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                string name = StringValue(item, "name") ?? "";
                if (!IsCandidate(name)) continue;
                string? href = StringValue(item, "browser_download_url");
                if (!Uri.TryCreate(href, UriKind.Absolute, out var link) || !AllowedUrl(link) ||
                    !link.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                    !link.AbsolutePath.StartsWith("/" + repository + "/releases/download/", StringComparison.OrdinalIgnoreCase))
                    continue;
                long? size = item.TryGetProperty("size", out var len) && len.TryGetInt64(out long n) ? n : null;
                if (size is <= 0 or > MaxAssetBytes) continue;
                string? digest = StringValue(item, "digest");
                string? sha = digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true
                    && Inspection.ValidHash(digest[7..]) ? digest[7..].ToLowerInvariant() : null;
                assets.Add(new("GitHub · " + repository, tag, name, size, sha, link));
            }
        }
        return assets;
    }

    private static string? StringValue(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static async Task<FirmwareReport> DownloadAsync(FirmwareAsset asset, string expected,
        string destination, CancellationToken token, IProgress<double>? progress = null)
    {
        if (!IsCandidate(asset.Name) || !AllowedUrl(asset.DownloadUrl) || !Inspection.ValidHash(expected))
            throw new ArgumentException("请使用允许的 sysupgrade 镜像与可信 SHA256");
        if (asset.Sha256 != null && !asset.Sha256.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("输入的 SHA256 与目录列出的值不一致");
        if (File.Exists(destination)) throw new IOException("目标文件已存在，请使用新文件名");
        string parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        string temp = Path.Combine(parent, $".sbe-download-{Guid.NewGuid():N}.partial");
        try
        {
            using var result = await GetAsync(asset.DownloadUrl, false, token);
            long? total = result.Content.Headers.ContentLength ?? asset.Bytes;
            if (total is <= 0 or > MaxAssetBytes) throw new InvalidDataException("固件长度不合理");
            await using (var input = await result.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[1024 * 1024];
                long received = 0;
                int count;
                while ((count = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
                {
                    received += count;
                    if (received > MaxAssetBytes) throw new InvalidDataException("下载超过容量限制");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    if (total is > 0) progress?.Report(Math.Clamp((double)received / total.Value * 92, 0, 92));
                }
                if (received == 0 || (total.HasValue && received != total.Value))
                    throw new EndOfStreamException("下载大小不匹配");
                await output.FlushAsync(token);
            }
            progress?.Report(94);
            var report = await Inspection.InspectFirmwareAsync(temp, token);
            if (!report.StructureOk) throw new InvalidDataException(report.Message);
            if (!report.Sha256.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载文件 SHA256 不匹配。Snapshot 可能已更新，请刷新目录。");
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: false);
            progress?.Report(100);
            return report with { FileName = Path.GetFileName(destination) };
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
