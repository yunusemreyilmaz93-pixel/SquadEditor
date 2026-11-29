using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SquadEditor.Core.Ai;

public enum AiProviderKind
{
	Gemini,
	OpenAI,
	Anthropic,
	DeepSeek,
	Xai,
	Mistral,
	Groq,
	Cerebras,
	OpenRouter,
	Ollama,
	LmStudio,
	Custom
}

public sealed record AiConfig(
	AiProviderKind Provider,
	string ApiKey,
	string Model,
	string BaseUrl = "")
{
	public static AiProviderKind? DetectProviderFromKey(string? apiKey, AiProviderKind? currentProvider = null)
	{
		if (string.IsNullOrWhiteSpace(apiKey)) return null;
		string k = apiKey.Trim();
		if (k.StartsWith("AIza", StringComparison.Ordinal) || k.StartsWith("AQ.", StringComparison.Ordinal)) return AiProviderKind.Gemini;
		if (k.StartsWith("sk-ant-", StringComparison.OrdinalIgnoreCase)) return AiProviderKind.Anthropic;
		if (k.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase)) return AiProviderKind.OpenRouter;
		if (k.StartsWith("gsk_", StringComparison.OrdinalIgnoreCase)) return AiProviderKind.Groq;
		if (k.StartsWith("xai-", StringComparison.OrdinalIgnoreCase)) return AiProviderKind.Xai;
		if (k.StartsWith("csk-", StringComparison.OrdinalIgnoreCase)) return AiProviderKind.Cerebras;
		if (k.StartsWith("sk-proj-", StringComparison.OrdinalIgnoreCase) || k.StartsWith("sk-svcacct-", StringComparison.OrdinalIgnoreCase)) return AiProviderKind.OpenAI;
		if (k.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
		{
			if (currentProvider is AiProviderKind.DeepSeek or AiProviderKind.Custom or AiProviderKind.OpenAI)
				return currentProvider;
			return AiProviderKind.OpenAI;
		}
		return null;
	}

	public static string ProviderDisplayName(AiProviderKind kind) => kind switch
	{
		AiProviderKind.Gemini => "Google Gemini",
		AiProviderKind.OpenAI => "OpenAI (ChatGPT)",
		AiProviderKind.Anthropic => "Anthropic (Claude)",
		AiProviderKind.DeepSeek => "DeepSeek",
		AiProviderKind.Xai => "xAI (Grok)",
		AiProviderKind.Mistral => "Mistral AI",
		AiProviderKind.Groq => "Groq",
		AiProviderKind.Cerebras => "Cerebras",
		AiProviderKind.OpenRouter => "OpenRouter (300+ Models)",
		AiProviderKind.Ollama => "Ollama (Local / Free)",
		AiProviderKind.LmStudio => "LM Studio (Local / Free)",
		AiProviderKind.Custom => "Custom (OpenAI-Compatible)",
		_ => "Google Gemini"
	};

	public static AiProviderKind ParseProvider(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
	{
		"openai" => AiProviderKind.OpenAI,
		"anthropic" or "claude" => AiProviderKind.Anthropic,
		"deepseek" => AiProviderKind.DeepSeek,
		"xai" or "grok" => AiProviderKind.Xai,
		"mistral" => AiProviderKind.Mistral,
		"groq" => AiProviderKind.Groq,
		"cerebras" => AiProviderKind.Cerebras,
		"openrouter" => AiProviderKind.OpenRouter,
		"ollama" => AiProviderKind.Ollama,
		"lmstudio" => AiProviderKind.LmStudio,
		"custom" => AiProviderKind.Custom,
		_ => AiProviderKind.Gemini
	};

	public static string ProviderKey(AiProviderKind kind) => kind switch
	{
		AiProviderKind.OpenAI => "openai",
		AiProviderKind.Anthropic => "anthropic",
		AiProviderKind.DeepSeek => "deepseek",
		AiProviderKind.Xai => "xai",
		AiProviderKind.Mistral => "mistral",
		AiProviderKind.Groq => "groq",
		AiProviderKind.Cerebras => "cerebras",
		AiProviderKind.OpenRouter => "openrouter",
		AiProviderKind.Ollama => "ollama",
		AiProviderKind.LmStudio => "lmstudio",
		AiProviderKind.Custom => "custom",
		_ => "gemini"
	};

	public static string DefaultModel(AiProviderKind kind) => kind switch
	{
		AiProviderKind.Gemini => "gemini-flash-lite-latest",
		AiProviderKind.OpenAI => "gpt-4o-mini",
		AiProviderKind.Anthropic => "claude-3-5-haiku-latest",
		AiProviderKind.DeepSeek => "deepseek-chat",
		AiProviderKind.Xai => "grok-3-mini",
		AiProviderKind.Mistral => "mistral-small-latest",
		AiProviderKind.Groq => "llama-3.3-70b-versatile",
		AiProviderKind.Cerebras => "llama-3.3-70b",
		AiProviderKind.OpenRouter => "google/gemini-2.5-flash",
		AiProviderKind.Ollama => "qwen2.5:7b",
		AiProviderKind.LmStudio => "local-model",
		AiProviderKind.Custom => "gpt-4o-mini",
		_ => "gemini-flash-lite-latest"
	};

	public static string DefaultBaseUrl(AiProviderKind kind) => kind switch
	{
		AiProviderKind.Gemini => "https://generativelanguage.googleapis.com",
		AiProviderKind.OpenAI => "https://api.openai.com/v1",
		AiProviderKind.Anthropic => "https://api.anthropic.com/v1",
		AiProviderKind.DeepSeek => "https://api.deepseek.com/v1",
		AiProviderKind.Xai => "https://api.x.ai/v1",
		AiProviderKind.Mistral => "https://api.mistral.ai/v1",
		AiProviderKind.Groq => "https://api.groq.com/openai/v1",
		AiProviderKind.Cerebras => "https://api.cerebras.ai/v1",
		AiProviderKind.OpenRouter => "https://openrouter.ai/api/v1",
		AiProviderKind.Ollama => "http://localhost:11434/v1",
		AiProviderKind.LmStudio => "http://localhost:1234/v1",
		AiProviderKind.Custom => "https://api.openai.com/v1",
		_ => "https://generativelanguage.googleapis.com"
	};

	public string EffectiveModel => string.IsNullOrWhiteSpace(Model) ? DefaultModel(Provider) : Model.Trim();

	public string EffectiveBaseUrl => (string.IsNullOrWhiteSpace(BaseUrl) ? DefaultBaseUrl(Provider) : BaseUrl.Trim()).TrimEnd('/');

	public bool RequiresApiKey => Provider is not (AiProviderKind.Ollama or AiProviderKind.LmStudio or AiProviderKind.Custom);
}

public sealed record AiToolDef(
	string Name,
	string Description,
	JsonElement ParametersSchema,
	bool IsWriteAction);

public sealed record AiToolCall(
	string Id,
	string Name,
	JsonElement Arguments,
	string? ThoughtSignature = null);

public sealed record AiToolResult(
	string CallId,
	string Name,
	string ContentJson,
	bool IsError = false);

public sealed record AiChatMessage(
	string Role,
	string? Text = null,
	IReadOnlyList<AiToolCall>? ToolCalls = null,
	IReadOnlyList<AiToolResult>? ToolResults = null);

public sealed record AiModelReply(
	string? Text,
	IReadOnlyList<AiToolCall> ToolCalls);

public sealed record PendingWritePreview(
	AiToolCall Call,
	string Title,
	IReadOnlyList<string> Details);

public interface IAiToolHost
{
	bool IsGameConnected { get; }
	bool IsReadOnlyMode { get; }
	IReadOnlyList<AiToolDef> Tools { get; }
	string BuildSystemPrompt(string uiLanguage);
	Task<AiToolResult> ExecuteReadAsync(AiToolCall call, CancellationToken ct);
	PendingWritePreview PreviewWrite(AiToolCall call);
	Task<IReadOnlyList<AiToolResult>> ExecuteWritesBatchAsync(IReadOnlyList<AiToolCall> calls, CancellationToken ct);
}
