using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenAiChat;

/// <summary>
/// Client for any OpenAI-compatible /v1/chat/completions API
/// (llama.cpp, Ollama, vLLM, LocalAI, LM Studio, OpenAI, etc.)
/// </summary>
public class OpenAiClient : IDisposable
{
    private readonly HttpClient _http;
    private bool _disposed;

    public OpenAiClient(HttpClient http)
    {
        _http = http;
    }

    // ---------- IDisposable ----------

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            _http.Dispose();
        }
        _disposed = true;
    }

    // ---------- Models ----------

    /// <summary>Timeout for the short metadata calls (ping, model list).</summary>
    public static TimeSpan MetadataTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public async Task<List<string>> GetModelsAsync(string baseUrl, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MetadataTimeout);
        string body;
        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/v1/models", cts.Token);
            resp.EnsureSuccessStatusCode();
            body = await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The server did not answer within {MetadataTimeout.TotalSeconds:0} seconds.");
        }
        var json = JsonNode.Parse(body)!;
        var models = json["data"]?.AsArray();
        var result = new List<string>();
        if (models != null)
            foreach (var m in models)
            {
                var id = m?["id"]?.GetValue<string>();
                if (id != null) result.Add(id);
            }
        result.Sort();
        return result;
    }

    public async Task<bool> PingAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(MetadataTimeout);

            // try /v1/models first, fall back to base url
            using (var resp = await _http.GetAsync($"{baseUrl}/v1/models",
                       HttpCompletionOption.ResponseHeadersRead, cts.Token))
            {
                if (resp.IsSuccessStatusCode) return true;
            }
            using (var resp = await _http.GetAsync(baseUrl,
                       HttpCompletionOption.ResponseHeadersRead, cts.Token))
            {
                return resp.IsSuccessStatusCode;
            }
        }
        catch { return false; }
    }

    // ---------- Chat ----------

    /// <summary>
    /// Send a chat completion request. <paramref name="systemPrompt"/>, when
    /// non-empty, is prepended to the history as a system message (used to
    /// inject the working-folder index and tool instructions).
    /// </summary>
    public async Task<ChatReply> SendChatAsync(
        string baseUrl,
        string model,
        List<ChatMessage> history,
        Action<string> onDelta,
        CancellationToken ct = default,
        string? systemPrompt = null)
    {
        var messages = new List<ChatMessage>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(ChatMessage.System(systemPrompt!));
        messages.AddRange(history);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = SerializeMessages(messages),
            ["stream"] = true,
            ["tools"] = BuildTools(),
            ["tool_choice"] = "auto"
        };
        // ask for a final "usage" chunk (token counts for the metrics monitor);
        // dropped automatically for servers that reject the field
        if (!_noStreamOptions)
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };

        // HttpClient.Timeout does NOT cover reading a ResponseHeadersRead body,
        // so a server that stalls mid-stream would hang the request forever.
        // This linked token enforces an idle timeout, re-armed on every line.
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = idleCts.Token;
        try
        {
            using var req = NewChatRequest(baseUrl, payload);
            var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            if (!resp.IsSuccessStatusCode && !_noStreamOptions && (int)resp.StatusCode is 400 or 422)
            {
                var errBody = await resp.Content.ReadAsStringAsync(token);
                if (errBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase))
                {
                    // server does not know stream_options: retry once without it
                    resp.Dispose();
                    _noStreamOptions = true;
                    payload.Remove("stream_options");
                    using var retry = NewChatRequest(baseUrl, payload);
                    resp = await _http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, token);
                }
                else
                {
                    resp.Dispose();
                    throw new HttpRequestException($"API error {(int)resp.StatusCode}: {Truncate(errBody, 500)}");
                }
            }
            using var _ = resp;
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(token);
                throw new HttpRequestException($"API error {(int)resp.StatusCode}: {Truncate(body, 500)}");
            }

            idleCts.CancelAfter(StreamIdleTimeout);
            return await ReadStreamAsync(resp, onDelta, idleCts, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // not a user stop: either our idle timer or HttpClient.Timeout fired
            throw new TimeoutException(idleCts.IsCancellationRequested
                ? $"The server stopped sending data for {StreamIdleTimeout.TotalMinutes:0} minutes. The request was aborted."
                : "The server did not respond in time. The request was aborted.");
        }
    }

    /// <summary>
    /// Longest allowed silence between two lines of the response stream
    /// (generous: local models may take minutes to process a long prompt
    /// before the first token).
    /// </summary>
    public static TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Set once a server rejected "stream_options"; later requests omit it.</summary>
    private bool _noStreamOptions;

    private static HttpRequestMessage NewChatRequest(string baseUrl, JsonObject payload) => new(HttpMethod.Post, $"{baseUrl}/v1/chat/completions")
    {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
    };

    /// <summary>
    /// Read token counts / speeds from a chunk: OpenAI-style "usage" (incl.
    /// prompt_tokens_details.cached_tokens) and llama.cpp "timings"
    /// (cache_n, prompt_n, predicted_n, *_per_second). Later chunks override.
    /// </summary>
    private static ChatUsage? MergeUsage(JsonNode? chunk, ChatUsage? acc)
    {
        if (chunk == null) return acc;
        var usage = chunk["usage"] as JsonObject;
        var timings = chunk["timings"] as JsonObject;
        if (usage == null && timings == null) return acc;

        acc ??= new ChatUsage();
        if (usage != null)
        {
            acc = acc with
            {
                // keep the larger value: some llama.cpp builds exclude cached tokens here,
                // while timings (cache_n + prompt_n) already gave the full prompt size
                PromptTokens = Int(usage["prompt_tokens"]) is int pt ? Math.Max(pt, acc.PromptTokens ?? 0) : acc.PromptTokens,
                CompletionTokens = Int(usage["completion_tokens"]) ?? acc.CompletionTokens,
                CachedTokens = Int(usage["prompt_tokens_details"]?["cached_tokens"]) ?? acc.CachedTokens
            };
        }
        if (timings != null)
        {
            int? cacheN = Int(timings["cache_n"]), promptN = Int(timings["prompt_n"]), predN = Int(timings["predicted_n"]);
            acc = acc with
            {
                // llama.cpp: prompt_n counts only the freshly processed part
                PromptTokens = promptN != null ? promptN + (cacheN ?? 0) : acc.PromptTokens,
                CachedTokens = cacheN ?? acc.CachedTokens,
                CompletionTokens = predN ?? acc.CompletionTokens,
                GenTokensPerSec = Dbl(timings["predicted_per_second"]) ?? acc.GenTokensPerSec,
                PromptTokensPerSec = Dbl(timings["prompt_per_second"]) ?? acc.PromptTokensPerSec
            };
        }
        return acc;
    }

    private static int? Int(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l) && l is >= 0 and <= int.MaxValue) return (int)l;
        if (v.TryGetValue<double>(out var d) && d is >= 0 and <= int.MaxValue) return (int)d;
        return null;
    }

    private static double? Dbl(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) && d > 0 && !double.IsInfinity(d) ? d : null;

    // ---------- context size ----------

    /// <summary>
    /// Best-effort lookup of the model's context window. Tries, in order:
    /// llama.cpp /props (n_ctx), LM Studio /api/v0/models/{id}
    /// (loaded_context_length), the /v1/models entry (vLLM max_model_len and
    /// similar fields), and Ollama /api/show (num_ctx / *.context_length).
    /// Returns null when the server does not expose it. Never throws.
    /// </summary>
    public async Task<int?> GetContextSizeAsync(string baseUrl, string model, CancellationToken ct = default)
    {
        async Task<JsonNode?> GetJson(string url, HttpContent? post = null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                using var resp = post == null
                    ? await _http.GetAsync(url, cts.Token)
                    : await _http.PostAsync(url, post, cts.Token);
                if (!resp.IsSuccessStatusCode) return null;
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonNode.Parse(body);
            }
            catch { return null; }
        }

        // llama.cpp server (router mode accepts ?model=)
        var props = await GetJson($"{baseUrl}/props?model={Uri.EscapeDataString(model)}") ?? await GetJson($"{baseUrl}/props");
        if (Int(props?["default_generation_settings"]?["n_ctx"]) is int n1 && n1 > 0) return n1;
        if (Int(props?["n_ctx"]) is int n2 && n2 > 0) return n2;

        // LM Studio REST API
        var lms = await GetJson($"{baseUrl}/api/v0/models/{Uri.EscapeDataString(model)}");
        if (Int(lms?["loaded_context_length"]) is int n3 && n3 > 0) return n3;
        if (Int(lms?["max_context_length"]) is int n4 && n4 > 0) return n4;

        // fields on the OpenAI-style model entry (vLLM, OpenRouter, others)
        if ((await GetJson($"{baseUrl}/v1/models"))?["data"] is JsonArray data)
        {
            var entry = data.FirstOrDefault(m => Str(m?["id"]) == model);
            foreach (var key in new[] { "max_model_len", "context_length", "context_window", "max_context_length", "n_ctx" })
                if (Int(entry?[key]) is int n && n > 0) return n;
            if (Int(entry?["meta"]?["n_ctx"]) is int n5 && n5 > 0) return n5;
            if (Int(entry?["meta"]?["n_ctx_train"]) is int n6 && n6 > 0) return n6;
        }

        // Ollama native API
        var show = await GetJson($"{baseUrl}/api/show",
            new StringContent(new JsonObject { ["model"] = model }.ToJsonString(), Encoding.UTF8, "application/json"));
        if (show != null)
        {
            var parameters = Str(show["parameters"]) ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(parameters, @"num_ctx\s+(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var nc) && nc > 0) return nc;
            if (show["model_info"] is JsonObject info)
                foreach (var kv in info)
                    if (kv.Key.EndsWith(".context_length") && Int(kv.Value) is int n7 && n7 > 0) return n7;
        }
        return null;
    }

    private static async Task<ChatReply> ReadStreamAsync(
        HttpResponseMessage resp, Action<string> onDelta,
        CancellationTokenSource idleCts, CancellationToken token)
    {
        var fullText = new StringBuilder();
        // accumulate tool calls across stream chunks
        var toolCalls = new Dictionary<int, ToolCallAcc>();
        string? finishReason = null;
        ChatUsage? usage = null;

        using var stream = await resp.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        bool sawSse = false;
        var rawBody = new StringBuilder();   // non-SSE body (server ignored "stream": true)
        const int MaxRawBody = 8 * 1024 * 1024;

        string? line;
        while ((line = await reader.ReadLineAsync(token)) != null)
        {
            token.ThrowIfCancellationRequested();
            idleCts.CancelAfter(StreamIdleTimeout);   // data arrived: re-arm the idle timer

            if (!line.StartsWith("data:"))
            {
                // keep non-SSE content in case the whole body is one JSON reply
                if (!sawSse && rawBody.Length < MaxRawBody) rawBody.AppendLine(line);
                continue;
            }
            sawSse = true;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            if (data.Length == 0) continue;

            JsonNode? chunk;
            try { chunk = JsonNode.Parse(data); } catch { continue; }

            ThrowIfErrorChunk(chunk);
            usage = MergeUsage(chunk, usage);
            finishReason = ProcessChoice(chunk, fullText, toolCalls, onDelta) ?? finishReason;
        }

        // Server ignored the stream flag and returned a plain JSON completion.
        if (!sawSse && rawBody.Length > 0)
        {
            JsonNode? whole = null;
            try { whole = JsonNode.Parse(rawBody.ToString()); } catch { /* not JSON */ }
            if (whole != null)
            {
                ThrowIfErrorChunk(whole);
                usage = MergeUsage(whole, usage);
                finishReason = ProcessChoice(whole, fullText, toolCalls, onDelta) ?? finishReason;
            }
        }

        var toolCallsList = toolCalls.OrderBy(kv => kv.Key)
            .Select(kv => new ToolCall(kv.Value.Id, kv.Value.Name, kv.Value.ArgumentsBuilder.ToString()))
            .Where(tc => tc.Name.Length > 0)
            .ToList();

        return new ChatReply(fullText.ToString(), toolCallsList, finishReason) { Usage = usage };
    }

    /// <summary>A stream chunk / body of the form {"error": {...}} -> exception with the server's message.</summary>
    private static void ThrowIfErrorChunk(JsonNode? node)
    {
        var err = node?["error"];
        if (err == null) return;
        var message = Str(err["message"]) ?? Str(err) ?? err.ToJsonString();
        throw new HttpRequestException("API error: " + Truncate(message, 500));
    }

    /// <summary>
    /// Apply one chunk (streaming "delta") or full completion ("message") to the
    /// accumulated text and tool calls. Returns the chunk's finish_reason.
    /// </summary>
    private static string? ProcessChoice(JsonNode? chunk, StringBuilder fullText,
        Dictionary<int, ToolCallAcc> toolCalls, Action<string> onDelta)
    {
        // Some servers send chunks with an empty "choices" array (Azure
        // content-filter results, OpenAI usage chunks) -> skip them.
        if (chunk?["choices"] is not JsonArray choices || choices.Count == 0) return null;
        var choice = choices[0];
        if (choice == null) return null;

        // streaming chunks carry "delta"; non-streaming replies carry "message"
        var part = choice["delta"] ?? choice["message"];

        var content = ContentText(part?["content"]);
        if (!string.IsNullOrEmpty(content))
        {
            fullText.Append(content);
            onDelta(content);
        }

        if (part?["tool_calls"] is JsonArray tcArray)
        {
            foreach (var tcNode in tcArray)
            {
                if (tcNode == null) continue;
                var id = Str(tcNode["id"]);
                var name = Str(tcNode["function"]?["name"]);

                // Locate the call this fragment belongs to: by "index" when the
                // server sends it; otherwise a new id starts a new call and a
                // fragment without id continues the most recent one.
                int idx;
                if (tcNode["index"] is JsonValue iv && iv.TryGetValue<int>(out var i))
                    idx = i;
                else if (id != null && !toolCalls.Values.Any(a => a.Id == id))
                    idx = toolCalls.Count == 0 ? 0 : toolCalls.Keys.Max() + 1;
                else if (id != null)
                    idx = toolCalls.First(kv => kv.Value.Id == id).Key;
                else
                    idx = toolCalls.Count == 0 ? 0 : toolCalls.Keys.Max();

                if (!toolCalls.TryGetValue(idx, out var acc))
                {
                    acc = new ToolCallAcc { Id = id ?? $"call_{idx}" };
                    toolCalls[idx] = acc;
                }
                if (id != null && acc.Id.StartsWith("call_") && acc.Id != id) acc.Id = id;
                // the name may arrive in a later fragment than the first one
                if (!string.IsNullOrEmpty(name) && acc.Name.Length == 0) acc.Name = name;

                var args = tcNode["function"]?["arguments"];
                if (args is JsonValue av && av.TryGetValue<string>(out var argChunk))
                    acc.ArgumentsBuilder.Append(argChunk);
                else if (args is JsonObject)   // some servers send parsed arguments
                    acc.ArgumentsBuilder.Append(args.ToJsonString());
            }
        }

        return Str(choice["finish_reason"]);
    }

    /// <summary>String value of a JSON node, or null when missing / not a string.</summary>
    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Message content as text: a plain string or an array of {type:"text", text} parts.</summary>
    private static string? ContentText(JsonNode? node)
    {
        if (Str(node) is string s) return s;
        if (node is not JsonArray parts) return null;
        var sb = new StringBuilder();
        foreach (var p in parts)
            if (Str(p?["text"]) is string t) sb.Append(t);
        return sb.ToString();
    }

    private static JsonArray SerializeMessages(List<ChatMessage> history)
    {
        var arr = new JsonArray();
        foreach (var m in history)
        {
            var obj = new JsonObject { ["role"] = m.Role };

            if (m.ToolCallId != null)
            {
                obj["tool_call_id"] = m.ToolCallId;
                obj["content"] = m.Content;
                arr.Add(obj);
                continue;
            }

            if (m.ToolCalls != null && m.ToolCalls.Count > 0)
            {
                obj["content"] = string.IsNullOrEmpty(m.Content) ? null : m.Content;
                var tcs = new JsonArray();
                foreach (var tc in m.ToolCalls)
                {
                    tcs.Add(new JsonObject
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = tc.Arguments
                        }
                    });
                }
                obj["tool_calls"] = tcs;
                arr.Add(obj);
                continue;
            }

            // multimodal content (text + images) or plain string
            if (m.ContentParts != null && m.ContentParts.Count > 0)
            {
                var parts = new JsonArray();
                foreach (var (kind, text) in m.ContentParts)
                {
                    if (kind == ContentPartKind.Text && !string.IsNullOrEmpty(text))
                    {
                        parts.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = text
                        });
                    }
                    else if (kind == ContentPartKind.Image && !string.IsNullOrEmpty(text))
                    {
                        // text is a data URI: data:image/png;base64,....
                        parts.Add(new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = text }
                        });
                    }
                }
                obj["content"] = parts;
            }
            else
            {
                obj["content"] = m.Content;
            }

            arr.Add(obj);
        }
        return arr;
    }

    private static JsonArray BuildTools() => new JsonArray
    {
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "list_directory",
                ["description"] = "List the files and subdirectories of a folder inside the user's working folder. Use to explore the folder structure. Returns one entry per line: name, size, and last-modified date.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["path"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Folder path. May be absolute or relative to the working folder (empty string means the working folder root)."
                        }
                    },
                    ["required"] = new JsonArray("path")
                }
            }
        },
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "read_file",
                ["description"] = "Read a text file from the user's working folder. Use when you need the contents of an existing file. Binary files and files larger than the size limit are refused.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["path"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "File path, absolute or relative to the working folder."
                        }
                    },
                    ["required"] = new JsonArray("path")
                }
            }
        },
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "write_file",
                ["description"] = "Create or overwrite a text file. Use when the user asks you to create, save, or write a file. Prefer a path relative to the working folder; absolute paths outside the working folder always require the user's confirmation.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["path"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "File path, relative to the working folder (e.g. notes/todo.md) or absolute."
                        },
                        ["content"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Full text content of the file to create"
                        }
                    },
                    ["required"] = new JsonArray("path", "content")
                }
            }
        },
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "fetch_web_page",
                ["description"] = "Fetch the content of a web page over HTTP(S) and return its text. Use when you need up-to-date information from a URL. HTML markup is stripped to plain text; the response is limited to a maximum size. The user may be asked to confirm before the fetch is performed.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["url"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Full absolute URL to fetch, including scheme, e.g. https://example.com/page"
                        }
                    },
                    ["required"] = new JsonArray("url")
                }
            }
        },
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "run_command",
                ["description"] = "Run a command line on the user's Windows machine with cmd.exe (not PowerShell) and return its exit code and combined stdout/stderr. Use for builds, tests, git, scripts and other command-line tools. The command runs in the working folder unless working_directory is given. It runs without a console window and with no input (stdin is closed), so never run interactive commands. The user is asked to confirm the command first and may refuse it.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["command"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "The full command line, e.g. git status or dotnet build. Prefer one simple command per call."
                        },
                        ["working_directory"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional folder to run in, relative to the working folder or absolute; must be inside the working folder."
                        },
                        ["timeout_seconds"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "Optional time limit in seconds (default 120, maximum 600). The command is killed when it is exceeded."
                        }
                    },
                    ["required"] = new JsonArray("command")
                }
            }
        }
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    private class ToolCallAcc
    {
        public string Id = "";
        public string Name = "";
        public StringBuilder ArgumentsBuilder = new();
    }
}

// ---------- DTOs ----------

public enum ContentPartKind { Text, Image }

public class ChatMessage
{
    public string Role { get; set; } = "user";       // system | user | assistant | tool
    public string? Content { get; set; }
    public List<(ContentPartKind Kind, string Text)>? ContentParts { get; set; }
    public string? ToolCallId { get; set; }
    public List<ToolCall>? ToolCalls { get; set; }

    public static ChatMessage System(string text) => new() { Role = "system", Content = text };
    public static ChatMessage User(string text) => new() { Role = "user", Content = text };
    public static ChatMessage UserMulti(List<(ContentPartKind Kind, string Text)> parts)
        => new() { Role = "user", ContentParts = parts };
    public static ChatMessage Assistant(string text) => new() { Role = "assistant", Content = text };
    public static ChatMessage AssistantToolCalls(List<ToolCall> calls, string? content)
        => new() { Role = "assistant", Content = content, ToolCalls = calls };
    public static ChatMessage ToolResult(string toolCallId, string result)
        => new() { Role = "tool", ToolCallId = toolCallId, Content = result };
}

public record ToolCall(string Id, string Name, string Arguments);

public record ChatReply(string Text, List<ToolCall> ToolCalls, string? FinishReason)
{
    public bool HasToolCalls => ToolCalls.Count > 0;

    /// <summary>Token counts / speeds reported by the server, if any.</summary>
    public ChatUsage? Usage { get; init; }
}

/// <summary>Token usage of one request (any field may be missing, depending on the server).</summary>
public record ChatUsage
{
    /// <summary>All prompt tokens in the context, including cached ones.</summary>
    public int? PromptTokens { get; init; }
    public int? CachedTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public double? GenTokensPerSec { get; init; }
    public double? PromptTokensPerSec { get; init; }
}