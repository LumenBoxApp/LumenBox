using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Invitation as a link: uploads the .lumenbox to the broker (with the group's credentials) and gets back
/// {broker}/i/&lt;id&gt;, a page that downloads the same .zip. If the broker doesn't have the friend program yet, uploads it once.
/// </summary>
static class InviteLink
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public static async Task<(string Url, DateTime Until)> CreateAsync(InvitePayload p, string owner, string invite, string file, string exePath)
    {
        if (p.Broker is null || p.GroupId is null || p.GroupSecret is null || p.Tag is null)
            throw new InvalidOperationException(L.T("this PC doesn’t use the broker"));
        var broker = p.Broker.TrimEnd('/');
        var exe = await File.ReadAllBytesAsync(exePath);
        var sha = Convert.ToHexStringLower(SHA256.HashData(exe));
        static string Clean(string s) { s = new string(s.Where(c => c >= ' ' && c != '<' && c != '>').ToArray()).Trim(); return s.Length > 60 ? s[..60] : s.Length == 0 ? "?" : s; }
        var body = JsonSerializer.Serialize(new
        {
            groupId = p.GroupId, groupSecret = p.GroupSecret, tag = p.Tag, invite, file,
            friend = Clean(p.Friend), machine = Clean(p.Machine), owner = Clean(owner),
            expires = p.ExpiresUtc.ToUniversalTime().ToString("o"), exe = sha,
        });
        for (int attempt = 0; ; attempt++)
        {
            using var res = await Http.PostAsync(broker + "/v1/link", new StringContent(body, Encoding.UTF8, "application/json"));
            var text = await res.Content.ReadAsStringAsync();
            using var doc = TryParse(text);
            var root = doc?.RootElement;
            if (res.IsSuccessStatusCode && root?.TryGetProperty("id", out var id) == true)
            {
                var until = root.Value.TryGetProperty("expires", out var ex) && ex.TryGetDateTime(out var d) ? d.ToUniversalTime() : p.ExpiresUtc;
                return ($"{broker}/i/{id.GetString()}", until);
            }
            if (res.StatusCode == HttpStatusCode.Conflict && attempt == 0 && root?.TryGetProperty("needExe", out var ne) == true && ne.ValueKind == JsonValueKind.True)
            {
                using var put = new HttpRequestMessage(HttpMethod.Put, broker + "/v1/exe") { Content = new ByteArrayContent(exe) };
                put.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                put.Headers.Add("X-Group", p.GroupId);
                put.Headers.Add("X-Secret", p.GroupSecret);
                put.Headers.Add("X-Sha256", sha);
                using var up = await Http.SendAsync(put);
                if (!up.IsSuccessStatusCode) throw new InvalidOperationException(Error(await up.Content.ReadAsStringAsync(), up.StatusCode));
                continue;
            }
            if (res.StatusCode == HttpStatusCode.NotImplemented || res.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException(L.T("the broker doesn’t offer links"));
            throw new InvalidOperationException(Error(text, res.StatusCode));
        }
    }

    private static JsonDocument? TryParse(string s) { try { return JsonDocument.Parse(s); } catch { return null; } }

    private static string Error(string text, HttpStatusCode code)
    {
        using var doc = TryParse(text);
        return doc?.RootElement.TryGetProperty("error", out var e) == true && e.GetString() is { Length: > 0 } m ? m : $"HTTP {(int)code}";
    }
}
