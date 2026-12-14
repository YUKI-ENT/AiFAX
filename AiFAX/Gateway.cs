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
    public string SenderModel { get; set; } = "";
    public ThinkingMode SenderThinking { get; set; }
    public ThinkingMode Thinking { get; set; }
    public bool SendTogether { get; set; }
    public int TimeoutMinutes { get; set; } = 3;
    // A new authorization scope prevents replay when changing recipients.
    public string AutoSession { get; set; } = "";
    public string SenderSession { get; set; } = "";
    public bool HasAutomaticSend() => AutoSession.Length > 0 || SenderSession.Length > 0;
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
    // Keep model lists separate from the shared fax database and from legacy fax JSON.
    static string ModelListKey(Settings config)
    {
        string scope = config.Endpoint().AbsoluteUri + "\n" + config.GetKey();
        return "models-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".json";
    }

    public static string[] LoadModels(Settings config, string? directory = null) =>
        Fax.Load<List<string>>(ModelListKey(config), directory).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();

    public static void SaveModels(Settings config, string[] names, string? directory = null) =>
        Fax.Save(ModelListKey(config), names, directory);

    public static async Task<string[]> Models(HttpClient client, CancellationToken token)
    {
        using var response = await client.GetAsync("models", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        return json.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString() ?? "")
            .Where(id => id.Length > 0).Distinct().Order().ToArray();
    }

    public static async Task<string> ReadPages(HttpClient client, string model, string instruction, IReadOnlyList<byte[]> pages, CancellationToken token, ThinkingMode thinking = ThinkingMode.Default, AiDiagnostics? diagnostics = null, int? maxTokens = null)
    {
        var content = new List<object>
        {
            new { type = "text", text = pages.Count == 1 ? "この画像1枚を処理してください。" : $"添付した{pages.Count}枚を順番に処理してください。" }
        };
        foreach (var png in pages)
            content.Add(new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(png) } });
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = new object[]{
                new {role="system",content=instruction},
                new {role="user",content}
            }
        };
        if (thinking == ThinkingMode.OllamaOff) payload["think"] = false;
        if (maxTokens.HasValue) payload["max_tokens"] = maxTokens.Value;
        if (thinking == ThinkingMode.OpenAiNone) payload["reasoning_effort"] = "none";
        using var response = await client.PostAsJsonAsync("chat/completions", payload, token);
        diagnostics?.HttpStatus((int)response.StatusCode);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        diagnostics?.ReadResponse(json.RootElement);
        var choice = json.RootElement.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() == "length")
            throw new InvalidDataException("モデルの出力上限に達しました。");
        return choice.GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}
