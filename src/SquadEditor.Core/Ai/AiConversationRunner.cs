using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SquadEditor.Core.Ai;

public sealed class AiConversationRunner
{
	public const int MaxToolIterations = 10;

	private readonly AiClient _client;
	private readonly List<AiChatMessage> _history = new();

	public AiConversationRunner(AiClient client)
	{
		_client = client;
	}

	public IReadOnlyList<AiChatMessage> History => _history;

	public void Clear() => _history.Clear();

	public async Task<string> SendUserMessageAsync(
		AiConfig config,
		IAiToolHost host,
		string uiLanguage,
		string userMessage,
		Func<IReadOnlyList<PendingWritePreview>, CancellationToken, Task<bool>> confirmWritesAsync,
		Action<string>? onToolStatus = null,
		CancellationToken ct = default)
	{
		_history.Add(new AiChatMessage("user", Text: userMessage));
		var toolsByName = host.Tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

		for (int step = 0; step < MaxToolIterations; step++)
		{
			string sys = host.BuildSystemPrompt(uiLanguage);
			AiModelReply reply = await _client.SendAsync(
				config,
				sys,
				_history,
				host.IsGameConnected ? host.Tools : Array.Empty<AiToolDef>(),
				ct).ConfigureAwait(false);

			if (reply.ToolCalls.Count == 0)
			{
				string finalText = string.IsNullOrWhiteSpace(reply.Text) ? "—" : reply.Text.Trim();
				_history.Add(new AiChatMessage("assistant", Text: finalText));
				return finalText;
			}

			_history.Add(new AiChatMessage("assistant", Text: reply.Text, ToolCalls: reply.ToolCalls));

			var readCalls = new List<AiToolCall>();
			var writeCalls = new List<AiToolCall>();

			foreach (AiToolCall call in reply.ToolCalls)
			{
				if (toolsByName.TryGetValue(call.Name, out AiToolDef? def) && def.IsWriteAction)
					writeCalls.Add(call);
				else
					readCalls.Add(call);
			}

			var resultsById = new Dictionary<string, AiToolResult>(StringComparer.Ordinal);

			// 1. Execute read-only tools immediately
			foreach (AiToolCall rc in readCalls)
			{
				onToolStatus?.Invoke($"🔍 {rc.Name}");
				try
				{
					resultsById[rc.Id] = await host.ExecuteReadAsync(rc, ct).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					resultsById[rc.Id] = ErrorResult(rc, ex.Message);
				}
			}

			// 2. Preview & confirm write tools before touching memory
			if (writeCalls.Count > 0)
			{
				if (host.IsReadOnlyMode)
				{
					foreach (AiToolCall wc in writeCalls)
						resultsById[wc.Id] = ErrorResult(wc, "Read-Only Mode is currently enabled in Settings. Disable Read-Only Mode to apply live edits.");
				}
				else
				{
					var previews = new List<PendingWritePreview>();
					var validWriteCalls = new List<AiToolCall>();

					foreach (AiToolCall wc in writeCalls)
					{
						try
						{
							previews.Add(host.PreviewWrite(wc));
							validWriteCalls.Add(wc);
						}
						catch (Exception ex)
						{
							resultsById[wc.Id] = ErrorResult(wc, ex.Message);
						}
					}

					if (previews.Count > 0)
					{
						bool approved = await confirmWritesAsync(previews, ct).ConfigureAwait(false);
						if (!approved)
						{
							foreach (AiToolCall wc in validWriteCalls)
								resultsById[wc.Id] = new AiToolResult(wc.Id, wc.Name, "{\"status\":\"cancelled_by_user\"}");
						}
						else
						{
							onToolStatus?.Invoke($"✏️ {string.Join(", ", validWriteCalls.Select(c => c.Name))}");
							try
							{
								IReadOnlyList<AiToolResult> applied = await host.ExecuteWritesBatchAsync(validWriteCalls, ct).ConfigureAwait(false);
								foreach (AiToolResult r in applied)
									resultsById[r.CallId] = r;
							}
							catch (Exception ex)
							{
								foreach (AiToolCall wc in validWriteCalls)
									if (!resultsById.ContainsKey(wc.Id))
										resultsById[wc.Id] = ErrorResult(wc, ex.Message);
							}
						}
					}
				}
			}

			// Preserve exact tool call order for strict providers (OpenAI / Anthropic / Gemini)
			var orderedResults = reply.ToolCalls
				.Select(tc => resultsById.TryGetValue(tc.Id, out AiToolResult? r)
					? r
					: ErrorResult(tc, "Tool did not return a result."))
				.ToList();

			_history.Add(new AiChatMessage("tool", ToolResults: orderedResults));
		}

		// Reached tool step cap: ask the model one final time with tools disabled so it summarizes everything gathered so far!
		string finalSys = host.BuildSystemPrompt(uiLanguage) + "\nTool step limit reached — provide your best final answer now using the data gathered above.";
		AiModelReply finalReply = await _client.SendAsync(config, finalSys, _history, Array.Empty<AiToolDef>(), ct).ConfigureAwait(false);
		string summaryText = string.IsNullOrWhiteSpace(finalReply.Text) ? "—" : finalReply.Text.Trim();
		_history.Add(new AiChatMessage("assistant", Text: summaryText));
		return summaryText;
	}

	private static AiToolResult ErrorResult(AiToolCall call, string message)
	{
		string json = JsonSerializer.Serialize(new { ok = false, error = message });
		return new AiToolResult(call.Id, call.Name, json, IsError: true);
	}
}
