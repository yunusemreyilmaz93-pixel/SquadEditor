using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SquadEditor.Core.Ai;
using Xunit;

namespace SquadEditor.Tests;

public sealed class AiEngineTests
{
	private sealed class FakeHttpHandler : HttpMessageHandler
	{
		private readonly Queue<Func<HttpRequestMessage, string, HttpResponseMessage>> _steps = new();
		public List<(HttpRequestMessage Request, string Body)> Captured { get; } = new();

		public void EnqueueJson(string json, HttpStatusCode status = HttpStatusCode.OK)
		{
			_steps.Enqueue((_, _) => new HttpResponseMessage(status)
			{
				Content = new StringContent(json, Encoding.UTF8, "application/json")
			});
		}

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
			Captured.Add((request, body));
			if (_steps.Count == 0)
				throw new InvalidOperationException("Unexpected HTTP call in test.");
			return _steps.Dequeue()(request, body);
		}
	}

	private sealed class FakeToolHost : IAiToolHost
	{
		public bool IsGameConnected { get; set; } = true;
		public bool IsReadOnlyMode { get; set; }
		public int ReadCalls { get; private set; }
		public int WriteBatchesExecuted { get; private set; }

		public IReadOnlyList<AiToolDef> Tools { get; } = new[]
		{
			new AiToolDef("search_players", "Search players", JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone(), IsWriteAction: false),
			new AiToolDef("edit_player", "Edit player", JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone(), IsWriteAction: true)
		};

		public string BuildSystemPrompt(string uiLanguage) => $"Lang={uiLanguage}";

		public Task<AiToolResult> ExecuteReadAsync(AiToolCall call, CancellationToken ct)
		{
			ReadCalls++;
			return Task.FromResult(new AiToolResult(call.Id, call.Name, "{\"ok\":true,\"players\":[{\"uid\":10,\"name\":\"Arda Guler\",\"pa\":188}]}"));
		}

		public PendingWritePreview PreviewWrite(AiToolCall call) =>
			new(call, "Edit Player: Arda Guler", new[] { "Finishing: 15 -> 18" });

		public Task<IReadOnlyList<AiToolResult>> ExecuteWritesBatchAsync(IReadOnlyList<AiToolCall> calls, CancellationToken ct)
		{
			WriteBatchesExecuted++;
			var list = new List<AiToolResult>();
			foreach (AiToolCall c in calls)
				list.Add(new AiToolResult(c.Id, c.Name, "{\"ok\":true,\"changes_applied\":1}"));
			return Task.FromResult<IReadOnlyList<AiToolResult>>(list);
		}
	}

	[Fact]
	public async Task Gemini_MultiTurnReadTool_PreservesThoughtSignature_AndReturnsFinalAnswer()
	{
		var handler = new FakeHttpHandler();
		handler.EnqueueJson("""
		{
		  "candidates": [{
		    "content": {
		      "role": "model",
		      "parts": [{
		        "functionCall": { "name": "search_players", "args": { "max_age": 20 } },
		        "thoughtSignature": "sig_abc_123"
		      }]
		    }
		  }]
		}
		""");
		handler.EnqueueJson("""
		{
		  "candidates": [{
		    "content": {
		      "role": "model",
		      "parts": [
		        { "thought": true, "text": "internal reasoning" },
		        { "text": "Found Arda Guler (PA 188)." }
		      ]
		    }
		  }]
		}
		""");

		using var client = new AiClient(handler);
		var runner = new AiConversationRunner(client);
		var host = new FakeToolHost();
		var cfg = new AiConfig(AiProviderKind.Gemini, "test-gemini-key", "gemini-2.5-flash");

		string reply = await runner.SendUserMessageAsync(cfg, host, "tr", "U20 bul", (_, _) => Task.FromResult(true));

		Assert.Equal("Found Arda Guler (PA 188).", reply);
		Assert.Equal(1, host.ReadCalls);
		Assert.Equal(2, handler.Captured.Count);
		Assert.Contains("sig_abc_123", handler.Captured[1].Body);
		Assert.Contains("functionResponse", handler.Captured[1].Body);
	}

	[Fact]
	public async Task OpenAI_And_Ollama_WriteTool_RespectsUserApprovalAndRejection()
	{
		var handlerApprove = new FakeHttpHandler();
		handlerApprove.EnqueueJson("""
		{
		  "choices": [{
		    "message": {
		      "role": "assistant",
		      "content": null,
		      "tool_calls": [{
		        "id": "call_1",
		        "type": "function",
		        "function": { "name": "edit_player", "arguments": "{\"uid\":10,\"fields\":{\"Finishing\":18}}" }
		      }]
		    }
		  }]
		}
		""");
		handlerApprove.EnqueueJson("""
		{
		  "choices": [{
		    "message": { "role": "assistant", "content": "Updated Finishing to 18." }
		  }]
		}
		""");

		using var client1 = new AiClient(handlerApprove);
		var runner1 = new AiConversationRunner(client1);
		var host1 = new FakeToolHost();
		var ollamaCfg = new AiConfig(AiProviderKind.Ollama, "", "qwen2.5:7b");

		bool confirmPrompted = false;
		string res1 = await runner1.SendUserMessageAsync(ollamaCfg, host1, "en", "Boost finishing", (previews, _) =>
		{
			confirmPrompted = true;
			Assert.Single(previews);
			Assert.Equal("Edit Player: Arda Guler", previews[0].Title);
			return Task.FromResult(true);
		});

		Assert.True(confirmPrompted);
		Assert.Equal(1, host1.WriteBatchesExecuted);
		Assert.Equal("Updated Finishing to 18.", res1);

		var handlerReject = new FakeHttpHandler();
		handlerReject.EnqueueJson("""
		{
		  "choices": [{
		    "message": {
		      "role": "assistant",
		      "content": null,
		      "tool_calls": [{
		        "id": "call_2",
		        "type": "function",
		        "function": { "name": "edit_player", "arguments": "{\"uid\":10}" }
		      }]
		    }
		  }]
		}
		""");
		handlerReject.EnqueueJson("""
		{
		  "choices": [{
		    "message": { "role": "assistant", "content": "No problem, nothing was changed." }
		  }]
		}
		""");

		using var client2 = new AiClient(handlerReject);
		var runner2 = new AiConversationRunner(client2);
		var host2 = new FakeToolHost();
		var openAiCfg = new AiConfig(AiProviderKind.OpenAI, "sk-test", "gpt-4o-mini");

		string res2 = await runner2.SendUserMessageAsync(openAiCfg, host2, "en", "Boost finishing", (_, _) => Task.FromResult(false));

		Assert.Equal(0, host2.WriteBatchesExecuted);
		Assert.Contains("cancelled_by_user", handlerReject.Captured[1].Body);
		Assert.Equal("No problem, nothing was changed.", res2);
	}

	[Fact]
	public async Task Anthropic_ReadOnlyMode_BlocksWriteAutomaticallyWithoutTouchingMemory()
	{
		var handler = new FakeHttpHandler();
		handler.EnqueueJson("""
		{
		  "content": [
		    { "type": "text", "text": "Let me update that." },
		    { "type": "tool_use", "id": "toolu_01", "name": "edit_player", "input": { "uid": 10 } }
		  ]
		}
		""");
		handler.EnqueueJson("""
		{
		  "content": [
		    { "type": "text", "text": "Read-Only Mode is active, so I did not edit your save." }
		  ]
		}
		""");

		using var client = new AiClient(handler);
		var runner = new AiConversationRunner(client);
		var host = new FakeToolHost { IsReadOnlyMode = true };
		var claudeCfg = new AiConfig(AiProviderKind.Anthropic, "sk-ant-test", "claude-3-5-haiku-latest");

		bool confirmationAsked = false;
		string reply = await runner.SendUserMessageAsync(claudeCfg, host, "en", "Edit player", (_, _) =>
		{
			confirmationAsked = true;
			return Task.FromResult(true);
		});

		Assert.False(confirmationAsked);
		Assert.Equal(0, host.WriteBatchesExecuted);
		Assert.Contains("Read-Only Mode", handler.Captured[1].Body);
		Assert.Equal("Read-Only Mode is active, so I did not edit your save.", reply);
	}

	[Fact]
	public async Task CloudProvider_WithoutApiKey_ThrowsClearError()
	{
		using var client = new AiClient(new FakeHttpHandler());
		var runner = new AiConversationRunner(client);
		var host = new FakeToolHost();
		var badCfg = new AiConfig(AiProviderKind.OpenRouter, "", "");

		await Assert.ThrowsAsync<InvalidOperationException>(() =>
			runner.SendUserMessageAsync(badCfg, host, "tr", "Merhaba", (_, _) => Task.FromResult(true)));
	}

	[Fact]
	public void DetectProviderFromKey_RecognizesAll12ProvidersAndPreservesDeepSeek()
	{
		Assert.Equal(12, Enum.GetValues<AiProviderKind>().Length);
		Assert.Equal(AiProviderKind.Gemini, AiConfig.DetectProviderFromKey("AIzaSyTest123456"));
		Assert.Equal(AiProviderKind.Gemini, AiConfig.DetectProviderFromKey("AQ.Ab8RN6TestKey"));
		Assert.Equal(AiProviderKind.Anthropic, AiConfig.DetectProviderFromKey("sk-ant-api03-xyz"));
		Assert.Equal(AiProviderKind.OpenRouter, AiConfig.DetectProviderFromKey("sk-or-v1-abc"));
		Assert.Equal(AiProviderKind.Groq, AiConfig.DetectProviderFromKey("gsk_free_key_123"));
		Assert.Equal(AiProviderKind.Xai, AiConfig.DetectProviderFromKey("xai-grok-key-999"));
		Assert.Equal(AiProviderKind.Cerebras, AiConfig.DetectProviderFromKey("csk-fast-key-888"));
		Assert.Equal(AiProviderKind.OpenAI, AiConfig.DetectProviderFromKey("sk-proj-openai123"));
		// Plain sk- preserves DeepSeek / Custom when already selected
		Assert.Equal(AiProviderKind.DeepSeek, AiConfig.DetectProviderFromKey("sk-deepseek123", AiProviderKind.DeepSeek));
		Assert.Equal(AiProviderKind.Custom, AiConfig.DetectProviderFromKey("sk-custom123", AiProviderKind.Custom));
		Assert.Equal(AiProviderKind.OpenAI, AiConfig.DetectProviderFromKey("sk-plain123", AiProviderKind.Gemini));
		Assert.Null(AiConfig.DetectProviderFromKey(""));

		foreach (AiProviderKind kind in Enum.GetValues<AiProviderKind>())
		{
			string key = AiConfig.ProviderKey(kind);
			Assert.Equal(kind, AiConfig.ParseProvider(key));
			Assert.False(string.IsNullOrWhiteSpace(AiConfig.DefaultModel(kind)));
			Assert.StartsWith("http", AiConfig.DefaultBaseUrl(kind));
		}
		Assert.False(new AiConfig(AiProviderKind.Ollama, "", "").RequiresApiKey);
		Assert.False(new AiConfig(AiProviderKind.LmStudio, "", "").RequiresApiKey);
		Assert.False(new AiConfig(AiProviderKind.Custom, "", "").RequiresApiKey);
		Assert.True(new AiConfig(AiProviderKind.DeepSeek, "", "").RequiresApiKey);
	}
}
