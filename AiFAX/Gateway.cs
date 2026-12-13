using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiFAX;

public enum ThinkingMode { Default, OllamaOff, OpenAiNone }

public record Settings
{
    public string Folder { get; set; } = "";
    public string DataFolder { get; set; } = Fax.Root;
    public string ArchiveFolder { get; set; } = Path.Combine(Fax.Root, "アーカイブ");
    public string Server { get; set; } = "https://localhost";
    public int Port { get; set; } = 4000;
    public string Model { get; set; } = "";
    public ThinkingMode Thinking { get; set; }
    public int TimeoutMinutes { get; set; } = 3;
    // A new authorization scope prevents replay when changing recipients.
    public string AutoSession { get; set; } = "";
    public string Secret { get; set; } = "";

    public Uri Endpoint()
    {
        if (!Uri.TryCreate(Server, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || Port is < 1 or > 65535)
            throw new ArgumentException("HTTPS のサーバー URL とポートを確認してください。");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) path += "/v1";
        return new UriBuilder(uri) { Port = Port, Path = path + "/" }.Uri;
    }

    public void SetKey(string value) => Secret = value.Length == 0 ? "" :
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    public string GetKey() => Secret == "" ? "" :
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Secret), null, DataProtectionScope.CurrentUser));

    public HttpClient Connect()
    {
        var endpoint = Endpoint();
        var key = GetKey();
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(TimeoutMinutes) };
        if (key != "") client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }
}

public static class Gateway
{
    public static async Task<string[]> Models(HttpClient client, CancellationToken token)
    {
        using var response = await client.GetAsync("models", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        return json.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString() ?? "")
            .Where(id => id.Length > 0).Distinct().Order().ToArray();
    }

    public static async Task<string> ReadPage(HttpClient client, string model, string instruction, byte[] png, int page, int count, CancellationToken token, ThinkingMode thinking = ThinkingMode.Default)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = new object[]{
                new {role="system",content=instruction},
                new {role="user",content=new object[]{
                    new {type="text",text=$"全{count}ページ中{page}ページ目を処理してください。"},
                    new {type="image_url",image_url=new {url="data:image/png;base64,"+Convert.ToBase64String(png)}}
                }}
            }
        };
        if (thinking == ThinkingMode.OllamaOff) payload["think"] = false;
        if (thinking == ThinkingMode.OpenAiNone) payload["reasoning_effort"] = "none";
        using var response = await client.PostAsJsonAsync("chat/completions", payload, token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        var choice = json.RootElement.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() == "length")
            throw new InvalidDataException("モデルの出力上限に達しました。");
        return choice.GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}
