using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SquadEditor.Core.Ai;

public sealed class AiClient : IDisposable
{
	private readonly HttpClient _http;
	private readonly bool _ownsClient;

	public AiClient(HttpMessageHandler? handler = null)
	{
		if (handler != null)
		{
			_http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(90) };
			_ownsClient = true;
		}
		else
		{
			_http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
			_ownsClient = true;
		}
	}

	public void Dispose()
	{
		if (_ownsClient) _http.Dispose();
	}

	public async Task<AiModelReply> SendAsync(
		AiConfig config,
		string systemPrompt,
		IReadOnlyList<AiChatMessage> history,
		IReadOnlyList<AiToolDef> tools,
		CancellationToken ct = default)
	{
		if (config.RequiresApiKey && string.IsNullOrWhiteSpace(config.ApiKey))
			throw new InvalidOperationException("API key is empty. Please enter your API key in Settings → AI.");

		return config.Provider switch
		{
			AiProviderKind.Gemini => await SendGeminiAsync(config, systemPrompt, history, tools, ct).ConfigureAwait(false),
			AiProviderKind.Anthropic => await SendAnthropicAsync(config, systemPrompt, history, tools, ct).ConfigureAwait(false),
			_ => await SendOpenAiCompatibleAsync(config, systemPrompt, history, tools, ct).ConfigureAwait(false)
		};
	}

	// =========================================================================
	// 1. OpenAI / OpenRouter / Ollama (/chat/completions)
	// =========================================================================
	private async Task<AiModelReply> SendOpenAiCompatibleAsync(
		AiConfig config,
		string systemPrompt,
		IReadOnlyList<AiChatMessage> history,
		IReadOnlyList<AiToolDef> tools,
		CancellationToken ct)
	{
		string url = $"{config.EffectiveBaseUrl}/chat/completions";
		using var ms = new System.IO.MemoryStream();
		using (var w = new Utf8JsonWriter(ms))
		{
			w.WriteStartObject();
			w.WriteString("model", config.EffectiveModel);
			w.WritePropertyName("messages");
			w.WriteStartArray();

			w.WriteStartObject();
			w.WriteString("role", "system");
			w.WriteString("content", systemPrompt);
			w.WriteEndObject();

			foreach (AiChatMessage msg in history)
			{
				if (msg.Role == "user")
				{
					w.WriteStartObject();
					w.WriteString("role", "user");
					w.WriteString("content", msg.Text ?? "");
					w.WriteEndObject();
				}
				else if (msg.Role == "assistant")
				{
					w.WriteStartObject();
					w.WriteString("role", "assistant");
					if (!string.IsNullOrEmpty(msg.Text))
						w.WriteString("content", msg.Text);
					else
						w.WriteNull("content");

					if (msg.ToolCalls is { Count: > 0 })
					{
						w.WritePropertyName("tool_calls");
						w.WriteStartArray();
						foreach (AiToolCall tc in msg.ToolCalls)
						{
							w.WriteStartObject();
							w.WriteString("id", tc.Id);
							w.WriteString("type", "function");
							w.WritePropertyName("function");
							w.WriteStartObject();
							w.WriteString("name", tc.Name);
							w.WriteString("arguments", tc.Arguments.GetRawText());
							w.WriteEndObject();
							w.WriteEndObject();
						}
						w.WriteEndArray();
					}
					w.WriteEndObject();
				}
				else if (msg.Role == "tool" && msg.ToolResults is { Count: > 0 })
				{
					foreach (AiToolResult tr in msg.ToolResults)
					{
						w.WriteStartObject();
						w.WriteString("role", "tool");
						w.WriteString("tool_call_id", tr.CallId);
						w.WriteString("content", tr.ContentJson);
						w.WriteEndObject();
					}
				}
			}
			w.WriteEndArray();

			if (tools.Count > 0)
			{
				w.WritePropertyName("tools");
				w.WriteStartArray();
				foreach (AiToolDef t in tools)
				{
					w.WriteStartObject();
					w.WriteString("type", "function");
					w.WritePropertyName("function");
					w.WriteStartObject();
					w.WriteString("name", t.Name);
					w.WriteString("description", t.Description);
					w.WritePropertyName("parameters");
					t.ParametersSchema.WriteTo(w);
					w.WriteEndObject();
					w.WriteEndObject();
				}
				w.WriteEndArray();
			}

			w.WriteEndObject();
		}

		using var req = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new ByteArrayContent(ms.ToArray())
		};
		req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
		if (!string.IsNullOrWhiteSpace(config.ApiKey))
			req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
		if (config.Provider == AiProviderKind.OpenRouter)
			req.Headers.TryAddWithoutValidation("X-Title", "SquadEditor");

		string raw = await ReadResponseOrThrowAsync(req, ct).ConfigureAwait(false);
		using JsonDocument doc = JsonDocument.Parse(raw);
		JsonElement choice = doc.RootElement.GetProperty("choices")[0].GetProperty("message");

		string? text = choice.TryGetProperty("content", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
			? cEl.GetString()
			: null;

		var calls = new List<AiToolCall>();
		if (choice.TryGetProperty("tool_calls", out JsonElement tcArr) && tcArr.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement item in tcArr.EnumerateArray())
			{
				string id = item.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? Guid.NewGuid().ToString("N")) : Guid.NewGuid().ToString("N");
				JsonElement fn = item.GetProperty("function");
				string name = fn.GetProperty("name").GetString() ?? "";
				string argsRaw = fn.TryGetProperty("arguments", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
					? (aEl.GetString() ?? "{}")
					: "{}";
				JsonElement argsElem = ParseJsonObjectSafe(argsRaw);
				calls.Add(new AiToolCall(id, name, argsElem));
			}
		}

		return new AiModelReply(text, calls);
	}

	// =========================================================================
	// 2. Google Gemini (/v1beta/models/{model}:generateContent)
	// =========================================================================
	private async Task<AiModelReply> SendGeminiAsync(
		AiConfig config,
		string systemPrompt,
		IReadOnlyList<AiChatMessage> history,
		IReadOnlyList<AiToolDef> tools,
		CancellationToken ct)
	{
		bool usingDefaultModel = string.IsNullOrWhiteSpace(config.Model);
		string primary = config.EffectiveModel;
		if (primary.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
			primary = primary["models/".Length..];

		string[] candidates = usingDefaultModel
			? new[] { primary, "gemini-3.5-flash-lite", "gemini-3.8-flash", "gemini-2.5-flash" }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
			: new[] { primary };

		Exception? lastEx = null;
		foreach (string model in candidates)
		{
			try
			{
				return await SendGeminiOnceAsync(config, model, systemPrompt, history, tools, ct).ConfigureAwait(false);
			}
			catch (InvalidOperationException ex) when (usingDefaultModel && (ex.Message.StartsWith("HTTP 404") || ex.Message.StartsWith("HTTP 503") || ex.Message.StartsWith("HTTP 429")))
			{
				lastEx = ex;
			}
		}
		throw lastEx!;
	}

	private async Task<AiModelReply> SendGeminiOnceAsync(
		AiConfig config,
		string model,
		string systemPrompt,
		IReadOnlyList<AiChatMessage> history,
		IReadOnlyList<AiToolDef> tools,
		CancellationToken ct)
	{
		string url = $"{config.EffectiveBaseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

		using var ms = new System.IO.MemoryStream();
		using (var w = new Utf8JsonWriter(ms))
		{
			w.WriteStartObject();

			w.WritePropertyName("systemInstruction");
			w.WriteStartObject();
			w.WritePropertyName("parts");
			w.WriteStartArray();
			w.WriteStartObject();
			w.WriteString("text", systemPrompt);
			w.WriteEndObject();
			w.WriteEndArray();
			w.WriteEndObject();

			w.WritePropertyName("contents");
			w.WriteStartArray();
			foreach (AiChatMessage msg in history)
			{
				if (msg.Role == "user")
				{
					w.WriteStartObject();
					w.WriteString("role", "user");
					w.WritePropertyName("parts");
					w.WriteStartArray();
					w.WriteStartObject();
					w.WriteString("text", msg.Text ?? "");
					w.WriteEndObject();
					w.WriteEndArray();
					w.WriteEndObject();
				}
				else if (msg.Role == "assistant")
				{
					w.WriteStartObject();
					w.WriteString("role", "model");
					w.WritePropertyName("parts");
					w.WriteStartArray();
					if (!string.IsNullOrEmpty(msg.Text))
					{
						w.WriteStartObject();
						w.WriteString("text", msg.Text);
						w.WriteEndObject();
					}
					if (msg.ToolCalls is { Count: > 0 })
					{
						foreach (AiToolCall tc in msg.ToolCalls)
						{
							w.WriteStartObject();
							w.WritePropertyName("functionCall");
							w.WriteStartObject();
							w.WriteString("name", tc.Name);
							w.WritePropertyName("args");
							tc.Arguments.WriteTo(w);
							w.WriteEndObject();
							if (!string.IsNullOrEmpty(tc.ThoughtSignature))
								w.WriteString("thoughtSignature", tc.ThoughtSignature);
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
				else if (msg.Role == "tool" && msg.ToolResults is { Count: > 0 })
				{
					w.WriteStartObject();
					w.WriteString("role", "user");
					w.WritePropertyName("parts");
					w.WriteStartArray();
					foreach (AiToolResult tr in msg.ToolResults)
					{
						w.WriteStartObject();
						w.WritePropertyName("functionResponse");
						w.WriteStartObject();
						w.WriteString("name", tr.Name);
						w.WritePropertyName("response");
						JsonElement respObj = ParseJsonObjectSafe(tr.ContentJson);
						respObj.WriteTo(w);
						w.WriteEndObject();
						w.WriteEndObject();
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
			}
			w.WriteEndArray();

			if (tools.Count > 0)
			{
				w.WritePropertyName("tools");
				w.WriteStartArray();
				w.WriteStartObject();
				w.WritePropertyName("functionDeclarations");
				w.WriteStartArray();
				foreach (AiToolDef t in tools)
				{
					w.WriteStartObject();
					w.WriteString("name", t.Name);
					w.WriteString("description", t.Description);
					w.WritePropertyName("parameters");
					t.ParametersSchema.WriteTo(w);
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteEndObject();
				w.WriteEndArray();
			}

			w.WriteEndObject();
		}

		using var req = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new ByteArrayContent(ms.ToArray())
		};
		req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
		req.Headers.TryAddWithoutValidation("x-goog-api-key", config.ApiKey.Trim());

		string raw = await ReadResponseOrThrowAsync(req, ct).ConfigureAwait(false);
		using JsonDocument doc = JsonDocument.Parse(raw);

		var textBuilder = new StringBuilder();
		var calls = new List<AiToolCall>();

		if (doc.RootElement.TryGetProperty("candidates", out JsonElement cands) &&
			cands.ValueKind == JsonValueKind.Array &&
			cands.GetArrayLength() > 0 &&
			cands[0].TryGetProperty("content", out JsonElement content) &&
			content.TryGetProperty("parts", out JsonElement parts) &&
			parts.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement p in parts.EnumerateArray())
			{
				if (p.TryGetProperty("thought", out JsonElement thEl) && thEl.ValueKind == JsonValueKind.True)
					continue;

				if (p.TryGetProperty("text", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String)
				{
					if (textBuilder.Length > 0) textBuilder.Append('\n');
					textBuilder.Append(tEl.GetString());
				}
				if (p.TryGetProperty("functionCall", out JsonElement fc))
				{
					string name = fc.GetProperty("name").GetString() ?? "";
					JsonElement argsElem = fc.TryGetProperty("args", out JsonElement aEl)
						? aEl.Clone()
						: ParseJsonObjectSafe("{}");
					string? sig = p.TryGetProperty("thoughtSignature", out JsonElement sigEl) && sigEl.ValueKind == JsonValueKind.String
						? sigEl.GetString()
						: null;
					calls.Add(new AiToolCall(Guid.NewGuid().ToString("N"), name, argsElem, sig));
				}
			}
		}

		return new AiModelReply(textBuilder.Length > 0 ? textBuilder.ToString() : null, calls);
	}

	// =========================================================================
	// 3. Anthropic Claude (/v1/messages)
	// =========================================================================
	private async Task<AiModelReply> SendAnthropicAsync(
		AiConfig config,
		string systemPrompt,
		IReadOnlyList<AiChatMessage> history,
		IReadOnlyList<AiToolDef> tools,
		CancellationToken ct)
	{
		string url = $"{config.EffectiveBaseUrl}/messages";
		using var ms = new System.IO.MemoryStream();
		using (var w = new Utf8JsonWriter(ms))
		{
			w.WriteStartObject();
			w.WriteString("model", config.EffectiveModel);
			w.WriteNumber("max_tokens", 2048);
			w.WriteString("system", systemPrompt);

			w.WritePropertyName("messages");
			w.WriteStartArray();
			foreach (AiChatMessage msg in history)
			{
				if (msg.Role == "user")
				{
					w.WriteStartObject();
					w.WriteString("role", "user");
					w.WriteString("content", msg.Text ?? "");
					w.WriteEndObject();
				}
				else if (msg.Role == "assistant")
				{
					w.WriteStartObject();
					w.WriteString("role", "assistant");
					w.WritePropertyName("content");
					w.WriteStartArray();
					if (!string.IsNullOrEmpty(msg.Text))
					{
						w.WriteStartObject();
						w.WriteString("type", "text");
						w.WriteString("text", msg.Text);
						w.WriteEndObject();
					}
					if (msg.ToolCalls is { Count: > 0 })
					{
						foreach (AiToolCall tc in msg.ToolCalls)
						{
							w.WriteStartObject();
							w.WriteString("type", "tool_use");
							w.WriteString("id", tc.Id);
							w.WriteString("name", tc.Name);
							w.WritePropertyName("input");
							tc.Arguments.WriteTo(w);
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
				else if (msg.Role == "tool" && msg.ToolResults is { Count: > 0 })
				{
					w.WriteStartObject();
					w.WriteString("role", "user");
					w.WritePropertyName("content");
					w.WriteStartArray();
					foreach (AiToolResult tr in msg.ToolResults)
					{
						w.WriteStartObject();
						w.WriteString("type", "tool_result");
						w.WriteString("tool_use_id", tr.CallId);
						w.WriteString("content", tr.ContentJson);
						if (tr.IsError) w.WriteBoolean("is_error", true);
						w.WriteEndObject();
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
			}
			w.WriteEndArray();

			if (tools.Count > 0)
			{
				w.WritePropertyName("tools");
				w.WriteStartArray();
				foreach (AiToolDef t in tools)
				{
					w.WriteStartObject();
					w.WriteString("name", t.Name);
					w.WriteString("description", t.Description);
					w.WritePropertyName("input_schema");
					t.ParametersSchema.WriteTo(w);
					w.WriteEndObject();
				}
				w.WriteEndArray();
			}

			w.WriteEndObject();
		}

		using var req = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new ByteArrayContent(ms.ToArray())
		};
		req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
		req.Headers.TryAddWithoutValidation("x-api-key", config.ApiKey.Trim());
		req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

		string raw = await ReadResponseOrThrowAsync(req, ct).ConfigureAwait(false);
		using JsonDocument doc = JsonDocument.Parse(raw);

		var textBuilder = new StringBuilder();
		var calls = new List<AiToolCall>();

		if (doc.RootElement.TryGetProperty("content", out JsonElement blocks) && blocks.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement b in blocks.EnumerateArray())
			{
				string type = b.TryGetProperty("type", out JsonElement tyEl) ? (tyEl.GetString() ?? "") : "";
				if (type == "text" && b.TryGetProperty("text", out JsonElement txEl))
				{
					if (textBuilder.Length > 0) textBuilder.Append('\n');
					textBuilder.Append(txEl.GetString());
				}
				else if (type == "tool_use")
				{
					string id = b.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? Guid.NewGuid().ToString("N")) : Guid.NewGuid().ToString("N");
					string name = b.GetProperty("name").GetString() ?? "";
					JsonElement inputElem = b.TryGetProperty("input", out JsonElement inEl) ? inEl.Clone() : ParseJsonObjectSafe("{}");
					calls.Add(new AiToolCall(id, name, inputElem));
				}
			}
		}

		return new AiModelReply(textBuilder.Length > 0 ? textBuilder.ToString() : null, calls);
	}

	private async Task<string> ReadResponseOrThrowAsync(HttpRequestMessage req, CancellationToken ct)
	{
		using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
		string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
		if (!resp.IsSuccessStatusCode)
		{
			string detail = ExtractApiErrorMessage(body);
			throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {detail}");
		}
		return body;
	}

	private static string ExtractApiErrorMessage(string body)
	{
		if (string.IsNullOrWhiteSpace(body)) return "Empty response";
		try
		{
			using JsonDocument doc = JsonDocument.Parse(body);
			if (doc.RootElement.TryGetProperty("error", out JsonElement err))
			{
				if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? body;
				if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out JsonElement msg))
					return msg.GetString() ?? body;
			}
		}
		catch
		{
		}
		return body.Length > 260 ? body[..260] + "…" : body;
	}

	public static JsonElement ParseJsonObjectSafe(string raw)
	{
		if (!string.IsNullOrWhiteSpace(raw))
		{
			try
			{
				using JsonDocument doc = JsonDocument.Parse(raw);
				if (doc.RootElement.ValueKind == JsonValueKind.Object)
					return doc.RootElement.Clone();
				using JsonDocument wrapped = JsonDocument.Parse("{\"result\":" + raw + "}");
				return wrapped.RootElement.Clone();
			}
			catch
			{
			}
		}
		using JsonDocument fallback = JsonDocument.Parse("{}");
		return fallback.RootElement.Clone();
	}
}
