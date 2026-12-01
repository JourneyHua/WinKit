using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

/// <summary>由 Windows 验证嵌入式或目录签名；兼容性认证签名不证明微软产品身份，版本信息和位置也不构成凭据。</summary>
internal static class PublisherSignatureVerifier
{
    internal sealed record Signature(string Publisher, bool IsMicrosoft);
    private sealed record Cached(long Length, DateTime Modified, DateTime Checked, Signature Signature);
    private static readonly ConcurrentDictionary<string, Cached> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<Dictionary<string, Signature>> VerifyAsync(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, Signature>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<(string Path, long Length, DateTime Modified)>();
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                if (Cache.TryGetValue(path, out var cached) && cached.Length == info.Length
                    && cached.Modified == info.LastWriteTimeUtc && DateTime.UtcNow - cached.Checked < TimeSpan.FromMinutes(5))
                    result[path] = cached.Signature;
                else pending.Add((path, info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception) { } // 无法验证时保持未知，不能按文件位置隐藏。
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        for (var index = 0; index < pending.Count;)
        {
            if (DateTime.UtcNow >= deadline) break;
            var batch = new List<(string Path, long Length, DateTime Modified)>();
            var characters = 0;
            while (index < pending.Count && batch.Count < 32 && characters + pending[index].Path.Length < 5000)
            {
                var item = pending[index++];
                batch.Add(item);
                characters += item.Path.Length;
            }
            if (batch.Count == 0) { index++; continue; }
            var quoted = string.Join(",", batch.Select(i => "'" + i.Path.Replace("'", "''", StringComparison.Ordinal) + "'"));
            var script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ErrorActionPreference='Stop'; "
                + "Import-Module ($PSHOME+'\\Modules\\Microsoft.PowerShell.Security\\Microsoft.PowerShell.Security.psd1'); "
                + "Import-Module ($PSHOME+'\\Modules\\Microsoft.PowerShell.Utility\\Microsoft.PowerShell.Utility.psd1'); "
                + "$rows=@(Get-AuthenticodeSignature -LiteralPath @(" + quoted + ") | ForEach-Object { "
                + "$valid=$_.Status -eq 'Valid'; $cert=$_.SignerCertificate; $name=''; $ms=$false; "
                + "if($valid -and $null -ne $cert){$name=$cert.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName,$false); "
                + "$ms=($cert.Subject -match '(?:^|,\\s*)O=Microsoft Corporation(?:,|$)') -and ($name -notmatch 'Hardware Compatibility Publisher|Third Party')}; "
                + "[pscustomobject]@{Path=$_.Path;Publisher=$name;IsMicrosoft=$ms}}); ConvertTo-Json -InputObject $rows -Compress";
            try
            {
                var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                var (code, output, _) = await AppManagerService.RunProcessAsync(
                    Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    $"-NoProfile -NonInteractive -EncodedCommand {encoded}",
                    remaining < TimeSpan.FromSeconds(8) ? remaining : TimeSpan.FromSeconds(8), Encoding.UTF8).ConfigureAwait(false);
                if (code != 0) continue;
                using var document = JsonDocument.Parse(output.Trim().TrimStart('\uFEFF'));
                if (document.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var row in document.RootElement.EnumerateArray())
                {
                    var path = row.GetProperty("Path").GetString() ?? "";
                    var item = batch.FirstOrDefault(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                    if (item.Path is null) continue;
                    var signature = new Signature(row.GetProperty("Publisher").GetString() ?? "", row.GetProperty("IsMicrosoft").GetBoolean());
                    result[path] = signature;
                    Cache[path] = new(item.Length, item.Modified, DateTime.UtcNow, signature);
                }
            }
            catch (Exception) { } // 超时、无签名、信任失败均不能提升为“微软”。
        }
        return result;
    }
}
