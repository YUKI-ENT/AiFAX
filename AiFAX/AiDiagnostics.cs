using System.Diagnostics;
using System.Text.Json;

namespace AiFAX;

// Keep only diagnostic metadata. Never persist HTTP bodies, headers or exception messages.
public sealed class AiDiagnostics
{
    const string Unknown = "取得不可";
    public static string LogPath => Path.Combine(Fax.Root, "AI-errors.txt");
    readonly Stopwatch timer = Stopwatch.StartNew();
    public string Stage { get; set; } = "接続準備";
    string page = Unknown, finish = Unknown, thinking = Unknown;
    int? status, prompt, completion, total, reasoning, characters;
    int images;
    long pngBytes;
    string dimensions = "";
    string repetition = Unknown;

    public void BeginPage(string label)
    {
        page = label;
        Stage = "画像変換";
        status = prompt = completion = total = reasoning = characters = null;
        finish = thinking = Unknown;
        images = 0;
        pngBytes = 0;
        dimensions = "";
        repetition = Unknown;
        timer.Restart();
    }

    public void ImageReady(Size size, long bytes)
    {
        images++;
        pngBytes += bytes;
        dimensions = $"{size.Width}×{size.Height}";
    }

    public void HttpStatus(int code)
    {
        status = code;
        Stage = code is >= 200 and < 300 ? "API 応答の読み取り" : "HTTP エラー";
    }

    static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    static int? Number(JsonElement element, string key)
    {
        var value = Field(element, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n : null;
    }

    public void ReadResponse(JsonElement root)
    {
        var usage = Field(root, "usage");
        prompt = Number(usage, "prompt_tokens");
        completion = Number(usage, "completion_tokens");
        total = Number(usage, "total_tokens");
        reasoning = Number(Field(usage, "completion_tokens_details"), "reasoning_tokens") ?? Number(usage, "reasoning_tokens");
        var choices = Field(root, "choices");
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return;
        var choice = choices[0];
        var reason = Field(choice, "finish_reason");
        if (reason.ValueKind == JsonValueKind.String)
            finish = reason.GetString() switch
            {
                "length" => "length",
                "stop" => "stop",
                "content_filter" => "content_filter",
                "tool_calls" => "tool_calls",
                _ => "その他"
            };
        if (finish == "length") Stage = "生成上限に到達";
        var message = Field(choice, "message");
        var content = Field(message, "content");
        if (content.ValueKind == JsonValueKind.String)
        {
            string text = content.GetString()!;
            characters = text.Length;
            if (finish == "length") repetition = RepetitionSummary(text);
        }
        foreach (var key in new[] { "reasoning_content", "thinking", "reasoning" })
        {
            var field = Field(message, key);
            if (field.ValueKind != JsonValueKind.String) continue;
            if (!string.IsNullOrWhiteSpace(field.GetString())) { thinking = "あり"; break; }
            thinking = "空欄";
        }
        if (reasoning > 0) thinking = "あり";
    }

    // Scan the raw response even when the final JSON string was cut off.
    // Report only counts and fixed categories. Never log the repeated string.
    static string RepetitionSummary(ReadOnlySpan<char> text)
    {
        if (text.Length > 8192) text = text[^8192..];
        int best = 0, period = 0, start = 0;
        for (int step = 1; step <= Math.Min(256, text.Length / 4); step++)
        {
            int matched = 0;
            for (int i = step; i < text.Length; i++)
            {
                matched = text[i] == text[i - step] ? matched + 1 : 0;
                int length = matched + step;
                if (length >= 4 * step && length > best)
                {
                    best = length;
                    period = step;
                    start = i + 1 - length;
                }
            }
        }
        if (best < 80) return "長い連続反復は未検出";
        string kind = text.Slice(start, period) switch
        {
            @"\t" or "t\\" or "\t" => "タブ",
            @"\n" or "n\\" or @"\r\n" or "\n" or "\r\n" => "改行",
            var unit when unit.Trim().IsEmpty => "空白類",
            var unit when unit.IndexOfAnyExcept("|｜─━-+ 　│┼") < 0 => "罫線・区切り記号",
            var unit when unit.IndexOfAnyExcept("\",[]{} \t\r\n") < 0 => "JSON記号・空白",
            _ => "その他"
        };
        return $"{period} 文字単位で {best / period} 回連続（{kind}）";
    }

    public string Report(Settings config, bool automatic, Exception exception, AnalysisKind kind = AnalysisKind.Detail)
    {
        static string Value(int? n) => n?.ToString() ?? Unknown;
        bool firstPage = kind != AnalysisKind.Detail;
        string requested = (firstPage ? config.SenderThinking : config.Thinking) switch
        {
            ThinkingMode.OllamaOff => "think=false",
            ThinkingMode.OpenAiNone => "reasoning_effort=none",
            _ => "指定なし"
        };
        var errors = new List<string>();
        for (Exception? e = exception; e != null; e = e.InnerException)
            errors.Add(e switch
            {
                HttpRequestException http => $"HttpRequestException ({http.HttpRequestError})",
                System.Net.Sockets.SocketException socket => $"SocketException ({socket.SocketErrorCode})",
                JsonException json => $"JsonException (行 {json.LineNumber}, バイト {json.BytePositionInLine})",
                _ => e.GetType().Name
            });
        string model = (firstPage ? config.SenderModel : config.Model).ReplaceLineEndings(" ");
        string mode = kind == AnalysisKind.Title ? "AIタイトル取得" : firstPage ? "送信元特定" : config.SendTogether ? "詳細OCR 一括" : "詳細OCR 分割";
        return $"""
            [{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] AiFAX {typeof(Fax).Assembly.GetName().Version}  {(automatic ? "自動" : "手動")} AI 送信
            モデル　{model}　{mode}　対象　{page}
            処理　{Stage}　経過 {timer.Elapsed.TotalSeconds:F1} 秒　制限 {config.TimeoutMinutes} 分
            画像　{images} 枚　PNG 合計 {pngBytes} bytes　最終画像 {dimensions}
            HTTP {Value(status)}　finish_reason={finish}
            Thinking 指定　{requested}　応答の思考情報　{thinking}
            AiFAX の指定　max_tokens {(firstPage ? Fax.SenderTokenLimit.ToString() : "未指定")}　num_ctx 未指定
            トークン　入力 {Value(prompt)}　出力 {Value(completion)}　合計 {Value(total)}　うち推論 {Value(reasoning)}
            本文の文字数　{Value(characters)}{(finish == "length" ? $"　反復調査　{repetition}" : "")}
            例外　{string.Join(" → ", errors)}
            """;
    }

    public static bool TrySave(string report, string? directory = null)
    {
        try
        {
            string path = Path.Combine(directory ?? Fax.Root, Path.GetFileName(LogPath));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024)
                File.Move(path, Path.ChangeExtension(path, "previous.txt"), true);
            File.AppendAllText(path, report + Environment.NewLine + Environment.NewLine);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
