using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SquadEditor.Core.Ai;

namespace SquadEditor.App.Ui;

public enum AiDisplayMode
{
	Split,
	Tab,
	PopOut
}

public sealed class AiTabPage : UserControl, IPage
{
	private readonly Border _frame;

	public AiTabPage()
	{
		Background = Build.Res("Bg");
		_frame = new Border
		{
			MaxWidth = 1040,
			Margin = new Thickness(24, 14, 24, 14),
			Background = Build.Res("Bg"),
			BorderBrush = Build.Res("StrokeSoft"),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(10),
			ClipToBounds = true
		};
		Content = _frame;
	}

	public string Key => "ai";
	public string Title => "✦ SquadEditor AI";
	public ImageSource? Icon => null;
	public void RefreshValues() { }

	public void Attach(AiAssistantPanel panel) => _frame.Child = panel;
	public void Detach() => _frame.Child = null;
}

public sealed class AiAssistantPanel : UserControl, IDisposable
{
	private readonly GameAiHost _host;
	private readonly INavigator _nav;
	private readonly Action<AiDisplayMode> _switchMode;
	private readonly Action _closePanel;
	private readonly AiClient _client = new();
	private readonly AiConversationRunner _runner;
	private readonly StackPanel _messages = new() { Margin = new Thickness(0, 0, 4, 0) };
	private readonly ScrollViewer _scroll;
	private readonly TextBox _input;
	private readonly Button _sendBtn;
	private readonly Button _tabModeBtn;
	private readonly Button _popBtn;
	private readonly Button _closeBtn;
	private readonly WrapPanel _starterChips;
	private readonly TextBlock _statusLabel;
	private readonly TextBlock _modelBadge;
	private readonly Border _configCard;
	private readonly ComboBox _provCombo;
	private readonly PasswordBox _keyBox;
	private readonly TextBox _modelBox;
	private readonly TextBox _urlBox;
	private AiDisplayMode _mode = AiDisplayMode.Split;
	private CancellationTokenSource? _activeCts;

	public static UIElement CreateVectorIcon(double size = 14) => new Path
	{
		Width = size,
		Height = size,
		Stretch = Stretch.Uniform,
		Fill = Build.Res("Accent"),
		VerticalAlignment = VerticalAlignment.Center,
		Data = Geometry.Parse("M8 1 L9.7 6.3 L15 8 L9.7 9.7 L8 15 L6.3 9.7 L1 8 L6.3 6.3 Z M13.3 1.5 L13.8 3.1 L15.4 3.6 L13.8 4.1 L13.3 5.7 L12.8 4.1 L11.2 3.6 L12.8 3.1 Z")
	};

	public AiAssistantPanel(GameAiHost host, INavigator nav, Action<AiDisplayMode> switchMode, Action closePanel)
	{
		_host = host;
		_nav = nav;
		_switchMode = switchMode;
		_closePanel = closePanel;
		_runner = new AiConversationRunner(_client);

		Background = Build.Res("Bg");
		var root = new Grid { Margin = new Thickness(14, 12, 14, 12) };
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		// 0. Header
		var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
		var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
		var clearBtn = MakeGhostBtn("🗑", L("clear"));
		clearBtn.Margin = new Thickness(0, 0, 3, 0);
		var cfgBtn = MakeGhostBtn("⚙ API", "API");
		cfgBtn.Margin = new Thickness(0, 0, 3, 0);
		_tabModeBtn = MakeGhostBtn("⊞", Build.T("Tam sekme görünümüne geç", "Switch to full tab view"));
		_tabModeBtn.Margin = new Thickness(0, 0, 3, 0);
		_tabModeBtn.Click += (_, _) => _switchMode(_mode == AiDisplayMode.Tab ? AiDisplayMode.Split : AiDisplayMode.Tab);
		_popBtn = MakeGhostBtn("↗", L("popout"));
		_popBtn.Margin = new Thickness(0, 0, 3, 0);
		_popBtn.Click += (_, _) => _switchMode(_mode == AiDisplayMode.PopOut ? AiDisplayMode.Split : AiDisplayMode.PopOut);
		_closeBtn = MakeGhostBtn("✕", L("close"));
		_closeBtn.Click += (_, _) => _closePanel();
		rightBtns.Children.Add(clearBtn);
		rightBtns.Children.Add(cfgBtn);
		rightBtns.Children.Add(_tabModeBtn);
		rightBtns.Children.Add(_popBtn);
		rightBtns.Children.Add(_closeBtn);
		DockPanel.SetDock(rightBtns, Dock.Right);
		header.Children.Add(rightBtns);

		var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		var iconWrap = new Border { Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center, Child = CreateVectorIcon(15) };
		titleStack.Children.Add(iconWrap);
		titleStack.Children.Add(Build.Text("SquadEditor AI", 14, Build.Res("Text"), FontWeights.Bold));
		_modelBadge = Build.Text("", 11, Build.Res("Muted"));
		_modelBadge.Margin = new Thickness(6, 2, 0, 0);
		_modelBadge.VerticalAlignment = VerticalAlignment.Center;
		titleStack.Children.Add(_modelBadge);
		header.Children.Add(titleStack);
		Grid.SetRow(header, 0);
		root.Children.Add(header);

		// 1. 1-Box Auto-Detect API Key Card (12 providers)
		_provCombo = new ComboBox { Height = 28 };
		_provCombo.ItemsSource = Enum.GetValues<AiProviderKind>()
			.Select(k => new KeyValuePair<string, string>(AiConfig.ProviderKey(k), AiConfig.ProviderDisplayName(k)))
			.ToList();
		_provCombo.DisplayMemberPath = "Value";
		_provCombo.SelectedValuePath = "Key";
		_provCombo.SelectedValue = AiConfig.ProviderKey(AiConfig.ParseProvider(AppSettings.Current.AiProvider));

		_keyBox = new PasswordBox
		{
			Password = AppSettings.Current.AiApiKey,
			Height = 32,
			Background = Build.Res("Field"),
			Foreground = Build.Res("Text"),
			BorderBrush = Build.Res("Stroke"),
			Padding = new Thickness(8, 5, 8, 5),
			ToolTip = L("key_ph")
		};
		_modelBox = new TextBox { Text = AppSettings.Current.AiModel, Height = 28, ToolTip = AiConfig.DefaultModel(AiConfig.ParseProvider(AppSettings.Current.AiProvider)) };
		_urlBox = new TextBox { Text = AppSettings.Current.AiBaseUrl, Height = 28, ToolTip = AiConfig.DefaultBaseUrl(AiConfig.ParseProvider(AppSettings.Current.AiProvider)) };
		_provCombo.SelectionChanged += (_, _) =>
		{
			if (_provCombo.SelectedValue is string pk)
			{
				AiProviderKind kind = AiConfig.ParseProvider(pk);
				_modelBox.ToolTip = AiConfig.DefaultModel(kind);
				_urlBox.ToolTip = AiConfig.DefaultBaseUrl(kind);
			}
		};

		var detectedLbl = Build.Text("", 11.5, Build.Res("Green"));
		detectedLbl.Margin = new Thickness(0, 5, 0, 0);
		detectedLbl.Visibility = Visibility.Collapsed;
		void UpdateAutoDetect(string? rawKey)
		{
			AiProviderKind? cur = _provCombo.SelectedValue is string sp ? AiConfig.ParseProvider(sp) : null;
			if (AiConfig.DetectProviderFromKey(rawKey, cur) is AiProviderKind det)
			{
				string nextKey = AiConfig.ProviderKey(det);
				if ((_provCombo.SelectedValue as string) != nextKey)
				{
					_provCombo.SelectedValue = nextKey;
					_modelBox.Text = "";
					_urlBox.Text = "";
				}
				detectedLbl.Text = $"✓ {AiConfig.ProviderDisplayName(det)} ({AiConfig.DefaultModel(det)})";
				detectedLbl.Visibility = Visibility.Visible;
			}
			else
			{
				detectedLbl.Visibility = Visibility.Collapsed;
			}
		}
		_keyBox.PasswordChanged += (_, _) => UpdateAutoDetect(_keyBox.Password);
		UpdateAutoDetect(_keyBox.Password);

		var advPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
		advPanel.Children.Add(LabeledRow(L("provider"), _provCombo));
		advPanel.Children.Add(LabeledRow(L("model"), _modelBox));
		advPanel.Children.Add(LabeledRow("Base URL", _urlBox));

		var pasteBtn = MakeGhostBtn("📋 " + Build.T("Yapıştır", "Paste"), Build.T("Panodaki API anahtarını yapıştır (Ctrl+V)", "Paste API key from clipboard (Ctrl+V)"));
		pasteBtn.FontSize = 11.5;
		pasteBtn.Margin = new Thickness(6, 0, 0, 0);
		pasteBtn.Click += (_, _) =>
		{
			try
			{
				if (Clipboard.ContainsText())
				{
					string txt = (Clipboard.GetText() ?? "").Trim();
					if (txt.Length > 0)
					{
						_keyBox.Password = txt;
						UpdateAutoDetect(txt);
					}
				}
			}
			catch { }
		};
		var keyRow = new Grid();
		keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(_keyBox, 0);
		Grid.SetColumn(pasteBtn, 1);
		keyRow.Children.Add(_keyBox);
		keyRow.Children.Add(pasteBtn);

		var cfgStack = new StackPanel();
		var cfgHint = Build.Text(L("cfg_hint"), 11.5, Build.Res("Muted"));
		cfgHint.TextWrapping = TextWrapping.Wrap;
		cfgHint.Margin = new Thickness(0, 0, 0, 7);
		cfgStack.Children.Add(cfgHint);
		cfgStack.Children.Add(keyRow);
		cfgStack.Children.Add(detectedLbl);
		cfgStack.Children.Add(advPanel);

		var cfgBtnRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
		var leftLinks = new StackPanel { Orientation = Orientation.Horizontal };
		var freeKeyBtn = MakeGhostBtn("🔑 " + L("free_key"));
		freeKeyBtn.FontSize = 11.5;
		freeKeyBtn.Margin = new Thickness(0, 0, 6, 0);
		freeKeyBtn.Click += (_, _) =>
		{
			try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://aistudio.google.com/apikey") { UseShellExecute = true }); } catch { }
		};
		var advBtn = MakeGhostBtn(L("advanced") + " ▾");
		advBtn.FontSize = 11.5;
		advBtn.Click += (_, _) => advPanel.Visibility = advPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
		leftLinks.Children.Add(freeKeyBtn);
		leftLinks.Children.Add(advBtn);

		var saveCfgBtn = new Button
		{
			Content = L("save"),
			HorizontalAlignment = HorizontalAlignment.Right,
			Padding = new Thickness(14, 5, 14, 5),
			Style = Build.StyleOf("AccentButton")
		};
		saveCfgBtn.Click += (_, _) =>
		{
			SaveConfigFromInputs();
			_configCard!.Visibility = Visibility.Collapsed;
		};
		DockPanel.SetDock(saveCfgBtn, Dock.Right);
		cfgBtnRow.Children.Add(saveCfgBtn);
		cfgBtnRow.Children.Add(leftLinks);
		cfgStack.Children.Add(cfgBtnRow);

		AiConfig initialCfg = CurrentConfig();
		_configCard = new Border
		{
			Background = Build.Res("Panel"),
			BorderBrush = Build.Res("Stroke"),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(8),
			Padding = new Thickness(11, 9, 11, 9),
			Margin = new Thickness(0, 0, 0, 8),
			Child = cfgStack,
			Visibility = initialCfg.RequiresApiKey && string.IsNullOrWhiteSpace(initialCfg.ApiKey) ? Visibility.Visible : Visibility.Collapsed
		};
		cfgBtn.Click += (_, _) => _configCard.Visibility = _configCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
		Grid.SetRow(_configCard, 1);
		root.Children.Add(_configCard);

		// 2. Clean static starter chips (shown on fresh chat, auto-hides once conversation starts)
		_starterChips = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
		foreach (string prompt in new[] { L("chip1"), L("chip2") })
		{
			string p = prompt;
			var chip = MakeGhostBtn(p);
			chip.FontSize = 11;
			chip.Padding = new Thickness(8, 4, 8, 4);
			chip.Margin = new Thickness(0, 0, 5, 4);
			chip.Click += (_, _) =>
			{
				_input!.Text = p;
				_ = SubmitAsync();
			};
			_starterChips.Children.Add(chip);
		}
		Grid.SetRow(_starterChips, 2);
		root.Children.Add(_starterChips);

		// 3. Chat Scroll Area
		_scroll = new ScrollViewer
		{
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			Content = _messages
		};
		var chatBorder = new Border
		{
			Background = Build.Res("Panel"),
			BorderBrush = Build.Res("Stroke"),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(8),
			Padding = new Thickness(10),
			Child = _scroll
		};
		Grid.SetRow(chatBorder, 3);
		root.Children.Add(chatBorder);

		// 4. Status row
		_statusLabel = Build.Text("", 11.5, Build.Res("Muted"));
		_statusLabel.Margin = new Thickness(2, 5, 2, 3);
		_statusLabel.MinHeight = 15;
		Grid.SetRow(_statusLabel, 4);
		root.Children.Add(_statusLabel);

		// 5. Composer
		var composer = new Grid();
		composer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		composer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

		_input = new TextBox
		{
			AcceptsReturn = true,
			TextWrapping = TextWrapping.Wrap,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			MinHeight = 40,
			MaxHeight = 105,
			Padding = new Thickness(10, 8, 10, 8),
			Background = Build.Res("Field"),
			Foreground = Build.Res("Text"),
			BorderBrush = Build.Res("Stroke"),
			ToolTip = L("ask_ph")
		};
		_input.PreviewKeyDown += Input_PreviewKeyDown;
		Grid.SetColumn(_input, 0);
		composer.Children.Add(_input);

		_sendBtn = new Button
		{
			Content = L("send"),
			Margin = new Thickness(7, 0, 0, 0),
			Padding = new Thickness(14, 9, 14, 9),
			Style = Build.StyleOf("AccentButton")
		};
		_sendBtn.Click += (_, _) =>
		{
			if (_activeCts != null) { _activeCts.Cancel(); return; }
			_ = SubmitAsync();
		};
		Grid.SetColumn(_sendBtn, 1);
		composer.Children.Add(_sendBtn);
		Grid.SetRow(composer, 5);
		root.Children.Add(composer);

		clearBtn.Click += (_, _) =>
		{
			_activeCts?.Cancel();
			_runner.Clear();
			_messages.Children.Clear();
			_starterChips.Visibility = Visibility.Visible;
			AppendAssistantBubble(L("welcome"), Array.Empty<AiEntityRef>());
		};

		Content = root;
		RefreshBadge();
		AppendAssistantBubble(L("welcome"), Array.Empty<AiEntityRef>());
	}

	public void FocusInput() => _input.Focus();

	public void SetDisplayMode(AiDisplayMode mode)
	{
		_mode = mode;
		_tabModeBtn.Content = mode == AiDisplayMode.Tab ? "◫" : "⊞";
		_tabModeBtn.ToolTip = mode == AiDisplayMode.Tab ? L("dock") : Build.T("Tam sekme görünümüne geç", "Switch to full tab view");
		_popBtn.Content = mode == AiDisplayMode.PopOut ? "↙" : "↗";
		_popBtn.ToolTip = mode == AiDisplayMode.PopOut ? L("dock") : L("popout");
		_closeBtn.Visibility = mode == AiDisplayMode.Split ? Visibility.Visible : Visibility.Collapsed;
	}

	public void Dispose()
	{
		_activeCts?.Cancel();
		_client.Dispose();
	}

	private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
		{
			e.Handled = true;
			if (_activeCts == null) _ = SubmitAsync();
		}
	}

	private AiConfig CurrentConfig()
	{
		AiProviderKind kind = AiConfig.ParseProvider(AppSettings.Current.AiProvider);
		return new AiConfig(kind, AppSettings.Current.AiApiKey, AppSettings.Current.AiModel, AppSettings.Current.AiBaseUrl);
	}

	private void SaveConfigFromInputs()
	{
		string key = (_keyBox.Password ?? "").Trim();
		AiProviderKind? cur = _provCombo.SelectedValue is string sp ? AiConfig.ParseProvider(sp) : null;
		if (AiConfig.DetectProviderFromKey(key, cur) is AiProviderKind det)
		{
			string autoKey = AiConfig.ProviderKey(det);
			if ((_provCombo.SelectedValue as string) != autoKey)
			{
				_provCombo.SelectedValue = autoKey;
				_modelBox.Text = "";
				_urlBox.Text = "";
			}
		}
		if (_provCombo.SelectedValue is string pk)
			AppSettings.Current.AiProvider = pk;
		AppSettings.Current.AiApiKey = key;
		AppSettings.Current.AiModel = (_modelBox.Text ?? "").Trim();
		AppSettings.Current.AiBaseUrl = (_urlBox.Text ?? "").Trim();
		AppSettings.Current.Save();
		RefreshBadge();
	}

	private void RefreshBadge()
	{
		AiConfig cfg = CurrentConfig();
		_modelBadge.Text = $"· {AiConfig.ProviderKey(cfg.Provider)}";
	}

	private async Task SubmitAsync()
	{
		if (_configCard.Visibility == Visibility.Visible)
			SaveConfigFromInputs();

		string text = (_input.Text ?? "").Trim();
		if (text.Length == 0) return;

		AiConfig cfg = CurrentConfig();
		if (cfg.RequiresApiKey && string.IsNullOrWhiteSpace(cfg.ApiKey))
		{
			_configCard.Visibility = Visibility.Visible;
			_keyBox.Focus();
			_statusLabel.Foreground = Build.Res("Red");
			_statusLabel.Text = L("need_key");
			return;
		}

		_starterChips.Visibility = Visibility.Collapsed;
		_input.Text = "";
		AppendUserBubble(text);
		_host.BeginTurn();

		using var cts = new CancellationTokenSource();
		_activeCts = cts;
		_sendBtn.Content = L("stop");
		_statusLabel.Foreground = Build.Res("Muted");
		_statusLabel.Text = L("thinking");

		try
		{
			string reply = await _runner.SendUserMessageAsync(
				cfg,
				_host,
				Loc.Instance.Language,
				text,
				ConfirmWritesInlineAsync,
				toolNote => Dispatcher.BeginInvoke(() => _statusLabel.Text = toolNote),
				cts.Token);

			IReadOnlyList<AiEntityRef> entities = _host.GetRelevantEntities(reply);
			AppendAssistantBubble(reply, entities);
			_statusLabel.Text = "";
		}
		catch (OperationCanceledException)
		{
			_statusLabel.Text = L("cancelled");
		}
		catch (Exception ex)
		{
			_statusLabel.Foreground = Build.Res("Red");
			_statusLabel.Text = "";
			AppendAssistantBubble($"⚠️ {ex.Message}", Array.Empty<AiEntityRef>(), isError: true);
		}
		finally
		{
			_activeCts = null;
			_sendBtn.Content = L("send");
		}
	}

	private Task<bool> ConfirmWritesInlineAsync(IReadOnlyList<PendingWritePreview> previews, CancellationToken ct)
	{
		var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		Dispatcher.BeginInvoke(() =>
		{
			var stack = new StackPanel();
			var hdr = Build.Text($"⚡ {L("confirm_title")}", 12.5, Build.Res("Text"), FontWeights.Bold);
			hdr.Margin = new Thickness(0, 0, 0, 5);
			stack.Children.Add(hdr);

			foreach (PendingWritePreview p in previews)
			{
				var pt = Build.Text(p.Title, 12, Build.Res("Text"), FontWeights.SemiBold);
				pt.Margin = new Thickness(0, 2, 0, 2);
				stack.Children.Add(pt);
				foreach (string d in p.Details)
				{
					var dt = Build.Text("  • " + d, 11.5, Build.Res("Muted"));
					dt.TextWrapping = TextWrapping.Wrap;
					stack.Children.Add(dt);
				}
			}

			var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
			var applyBtn = new Button
			{
				Content = $"✓ {L("apply")} (Ctrl+Z)",
				Padding = new Thickness(11, 5, 11, 5),
				Margin = new Thickness(0, 0, 8, 0),
				Background = Build.Res("Green"),
				Foreground = Brushes.White,
				BorderThickness = new Thickness(0),
				FontWeight = FontWeights.SemiBold,
				FontSize = 12
			};
			var cancelBtn = MakeGhostBtn("✕ " + L("cancel"));
			var decisionTxt = Build.Text("", 11.5, Build.Res("Muted"));
			decisionTxt.VerticalAlignment = VerticalAlignment.Center;
			decisionTxt.Visibility = Visibility.Collapsed;

			void Resolve(bool ok)
			{
				applyBtn.Visibility = Visibility.Collapsed;
				cancelBtn.Visibility = Visibility.Collapsed;
				decisionTxt.Visibility = Visibility.Visible;
				decisionTxt.Foreground = ok ? Build.Res("Green") : Build.Res("Muted");
				decisionTxt.Text = ok ? $"✓ {L("applied")}" : $"✕ {L("cancelled")}";
				tcs.TrySetResult(ok);
			}

			applyBtn.Click += (_, _) => Resolve(true);
			cancelBtn.Click += (_, _) => Resolve(false);
			ct.Register(() => Dispatcher.BeginInvoke(() => { if (!tcs.Task.IsCompleted) Resolve(false); }));

			btnRow.Children.Add(applyBtn);
			btnRow.Children.Add(cancelBtn);
			btnRow.Children.Add(decisionTxt);
			stack.Children.Add(btnRow);

			var card = new Border
			{
				Background = Build.Res("AccentSoft"),
				BorderBrush = Build.Res("Accent"),
				BorderThickness = new Thickness(1),
				CornerRadius = new CornerRadius(8),
				Padding = new Thickness(11, 9, 11, 9),
				Margin = new Thickness(0, 0, 0, 10),
				Child = stack
			};
			_messages.Children.Add(card);
			_scroll.ScrollToEnd();
		});

		return tcs.Task;
	}

	private void AppendUserBubble(string text)
	{
		var tb = new TextBlock
		{
			Text = text,
			Foreground = Build.Res("Text"),
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12.5,
			LineHeight = 18.5
		};
		var bubble = new Border
		{
			Background = Build.Res("AccentSoft"),
			BorderBrush = Build.Res("Accent"),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(10, 10, 2, 10),
			Padding = new Thickness(11, 8, 11, 8),
			Margin = new Thickness(44, 0, 0, 9),
			HorizontalAlignment = HorizontalAlignment.Right,
			MaxWidth = 640,
			Child = tb
		};
		_messages.Children.Add(bubble);
		_scroll.ScrollToEnd();
	}

	private void AppendAssistantBubble(string text, IReadOnlyList<AiEntityRef> entities, bool isError = false)
	{
		var outer = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 14, 10) };
		var bubble = new Border
		{
			Background = Build.Res("Card"),
			BorderBrush = isError ? Build.Res("Red") : Build.Res("StrokeSoft"),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(10, 10, 10, 2),
			Padding = new Thickness(13, 10, 13, 10),
			HorizontalAlignment = HorizontalAlignment.Left,
			Child = RenderMarkdown(text, isError ? Build.Res("Red") : Build.Res("Text"))
		};
		var menu = new ContextMenu();
		var copyItem = new MenuItem { Header = "Copy" };
		copyItem.Click += (_, _) => { try { Clipboard.SetText(text); } catch { } };
		menu.Items.Add(copyItem);
		bubble.ContextMenu = menu;
		outer.Children.Add(bubble);

		if (entities.Count > 0)
		{
			var chips = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
			foreach (AiEntityRef ent in entities)
			{
				AiEntityRef captured = ent;
				string tag = string.IsNullOrEmpty(captured.Badge) ? $"↗ {captured.Name}" : $"↗ {captured.Name} ({captured.Badge})";
				var btn = new Button
				{
					Content = tag,
					FontSize = 11,
					FontWeight = FontWeights.SemiBold,
					Padding = new Thickness(8, 3, 8, 3),
					Margin = new Thickness(0, 0, 5, 4),
					Background = Build.Res("AccentSoft"),
					BorderBrush = Build.Res("Accent"),
					BorderThickness = new Thickness(1),
					Foreground = Build.Res("Text"),
					Cursor = Cursors.Hand
				};
				btn.Click += (_, _) => OpenEntity(captured);
				chips.Children.Add(btn);
			}
			outer.Children.Add(chips);
		}

		_messages.Children.Add(outer);
		_scroll.ScrollToEnd();
	}

	private void OpenEntity(AiEntityRef ent)
	{
		switch (ent.Kind)
		{
			case "player": _nav.OpenPlayer(ent.Address); break;
			case "staff": _nav.OpenStaff(ent.Address); break;
			case "club": _nav.OpenClub(ent.Address); break;
		}
	}

	// =========================================================================
	// Rich Markdown Block + Inline Formatter
	// =========================================================================
	private static readonly Regex InlineTokenRx = new(@"(\*\*[^*]+\*\*|`[^`]+`)", RegexOptions.Compiled);
	private static readonly Regex NumberedListRx = new(@"^(\d+[\.\)])\s+(.*)$", RegexOptions.Compiled);
	private static readonly Regex TableSepCellRx = new(@"^:?-{2,}:?$", RegexOptions.Compiled);

	private static UIElement RenderMarkdown(string markdown, Brush fg)
	{
		var stack = new StackPanel();
		string[] lines = (markdown ?? "").Replace("\r\n", "\n").Split('\n');

		for (int i = 0; i < lines.Length; i++)
		{
			string line = lines[i].TrimEnd();
			if (string.IsNullOrWhiteSpace(line)) continue;

			string trimmed = line.TrimStart();
			if (trimmed.StartsWith('|') && trimmed.Count(c => c == '|') >= 2)
			{
				var rawRows = new List<string[]>();
				while (i < lines.Length)
				{
					string tl = lines[i].Trim();
					if (!tl.StartsWith('|') || tl.Count(c => c == '|') < 2) break;
					string[] cells = tl.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
					bool isSep = cells.Length > 0 && cells.All(c => TableSepCellRx.IsMatch(c));
					if (!isSep && cells.Length > 0)
						rawRows.Add(cells);
					i++;
				}
				i--;
				if (rawRows.Count > 0)
				{
					stack.Children.Add(BuildMarkdownTable(rawRows, fg));
				}
				continue;
			}

			if (trimmed.StartsWith("### ") || trimmed.StartsWith("## ") || trimmed.StartsWith("# "))
			{
				string hText = trimmed.TrimStart('#').Trim();
				var hTb = new TextBlock
				{
					FontSize = 13.5,
					FontWeight = FontWeights.Bold,
					Foreground = fg,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0, 6, 0, 4)
				};
				AppendInlines(hTb.Inlines, hText, fg);
				stack.Children.Add(hTb);
			}
			else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || trimmed.StartsWith("• "))
			{
				string itemText = trimmed[2..].Trim();
				var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				row.Children.Add(new TextBlock { Text = "•", FontWeight = FontWeights.Bold, FontSize = 12.5, Foreground = Build.Res("Accent") });
				var bodyTb = new TextBlock { FontSize = 12.5, LineHeight = 19, Foreground = fg, TextWrapping = TextWrapping.Wrap };
				AppendInlines(bodyTb.Inlines, itemText, fg);
				Grid.SetColumn(bodyTb, 1);
				row.Children.Add(bodyTb);
				stack.Children.Add(row);
			}
			else if (NumberedListRx.Match(trimmed) is { Success: true } m)
			{
				var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				row.Children.Add(new TextBlock { Text = m.Groups[1].Value, FontWeight = FontWeights.SemiBold, FontSize = 12, Foreground = Build.Res("Accent") });
				var bodyTb = new TextBlock { FontSize = 12.5, LineHeight = 19, Foreground = fg, TextWrapping = TextWrapping.Wrap };
				AppendInlines(bodyTb.Inlines, m.Groups[2].Value, fg);
				Grid.SetColumn(bodyTb, 1);
				row.Children.Add(bodyTb);
				stack.Children.Add(row);
			}
			else
			{
				var pTb = new TextBlock { FontSize = 12.5, LineHeight = 19, Foreground = fg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) };
				AppendInlines(pTb.Inlines, trimmed, fg);
				stack.Children.Add(pTb);
			}
		}

		return stack;
	}

	private static UIElement BuildMarkdownTable(List<string[]> rows, Brush fg)
	{
		int cols = rows.Max(r => r.Length);
		var grid = new Grid();
		for (int c = 0; c < cols; c++)
		{
			grid.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(c == 0 ? 1.15 : 1.0, GridUnitType.Star),
				MinWidth = 72
			});
		}
		for (int r = 0; r < rows.Count; r++)
		{
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			bool isHeader = r == 0 && rows.Count > 1;
			string[] cells = rows[r];
			for (int c = 0; c < cols; c++)
			{
				string val = c < cells.Length ? cells[c] : "";
				var tb = new TextBlock
				{
					FontSize = isHeader ? 11.5 : 12,
					FontWeight = isHeader ? FontWeights.Bold : FontWeights.Normal,
					Foreground = fg,
					TextWrapping = TextWrapping.Wrap,
					VerticalAlignment = VerticalAlignment.Center
				};
				AppendInlines(tb.Inlines, val, fg);
				var cellBorder = new Border
				{
					Background = isHeader ? Build.Res("AccentSoft") : (r % 2 == 0 ? Build.Res("Panel") : Brushes.Transparent),
					BorderBrush = Build.Res("StrokeSoft"),
					BorderThickness = new Thickness(c > 0 ? 1 : 0, 0, 0, r < rows.Count - 1 ? 1 : 0),
					Padding = new Thickness(9, 6, 9, 6),
					Child = tb
				};
				Grid.SetRow(cellBorder, r);
				Grid.SetColumn(cellBorder, c);
				grid.Children.Add(cellBorder);
			}
		}
		return new Border
		{
			BorderBrush = Build.Res("Stroke"),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(6),
			Margin = new Thickness(0, 4, 0, 8),
			ClipToBounds = true,
			Child = grid
		};
	}

	private static void AppendInlines(InlineCollection inlines, string text, Brush fg)
	{
		int last = 0;
		foreach (Match m in InlineTokenRx.Matches(text))
		{
			if (m.Index > last)
				inlines.Add(new Run(text[last..m.Index]) { Foreground = fg });

			string tok = m.Value;
			if (tok.StartsWith("**") && tok.EndsWith("**") && tok.Length > 4)
			{
				inlines.Add(new Run(tok[2..^2]) { FontWeight = FontWeights.Bold, Foreground = fg });
			}
			else if (tok.StartsWith('`') && tok.EndsWith('`') && tok.Length > 2)
			{
				inlines.Add(new Run(tok[1..^1]) { FontFamily = new FontFamily("Consolas"), Foreground = Build.Res("Accent") });
			}
			last = m.Index + m.Length;
		}
		if (last < text.Length)
			inlines.Add(new Run(text[last..]) { Foreground = fg });
	}

	private static Button MakeGhostBtn(string label, string? tip = null)
	{
		var b = new Button
		{
			Content = label,
			Padding = new Thickness(7, 4, 7, 4),
			FontSize = 12,
			Style = Build.StyleOf("GhostButton")
		};
		if (!string.IsNullOrEmpty(tip)) b.ToolTip = tip;
		return b;
	}

	private static UIElement LabeledRow(string label, UIElement input)
	{
		var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(85) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var lbl = Build.Text(label, 12, Build.Res("Muted"));
		lbl.VerticalAlignment = VerticalAlignment.Center;
		g.Children.Add(lbl);
		Grid.SetColumn(input, 1);
		g.Children.Add(input);
		return g;
	}

	public static string TooltipText => L("tooltip");

	internal static string L(string key)
	{
		string lang = Loc.Instance.Language;
		if (Strings.TryGetValue(lang, out Dictionary<string, string>? dict) && dict.TryGetValue(key, out string? val))
			return val;
		return Strings["en"].GetValueOrDefault(key, key);
	}

	private static readonly Dictionary<string, Dictionary<string, string>> Strings = new(StringComparer.OrdinalIgnoreCase)
	{
		["tr"] = new()
		{
			["tooltip"] = "Yapay Zeka Asistanı — Yan Panel (Ctrl+I)",
			["welcome"] = "Merhaba! Canlı FM27 veritabanında **oyuncu/personel arayabilir**, iki oyuncuyu **kıyaslayabilir**, kadro analizi yaptırabilir veya onaylı **canlı düzenlemeler** uygulayabilirsin.",
			["cfg_hint"] = "API anahtarını yapıştırıp Kaydet'e bas — sağlayıcı (Gemini, ChatGPT, Claude, Groq, OpenRouter) otomatik tanınır!",
			["free_key"] = "Ücretsiz Anahtar Al", ["advanced"] = "Gelişmiş",
			["provider"] = "Sağlayıcı", ["model"] = "Model", ["key_ph"] = "API anahtarını buraya yapıştır (AIza… / AQ.… / sk-… / gsk_…)…",
			["save"] = "Kaydet", ["clear"] = "Sohbeti temizle", ["send"] = "Gönder", ["stop"] = "Durdur",
			["popout"] = "Ayrı pencereye ayır", ["dock"] = "Sağ panele sabitle", ["close"] = "Paneli kapat",
			["ask_ph"] = "Oyuncu ara, kıyasla veya düzenleme iste…",
			["need_key"] = "Önce API anahtarını girip Kaydet'e bas.",
			["thinking"] = "Düşünüyor…", ["cancelled"] = "İptal edildi",
			["confirm_title"] = "Canlı Düzenleme Onayı", ["apply"] = "Uygula", ["applied"] = "Uygulandı", ["cancel"] = "İptal",
			["chip1"] = "20 yaş altı en iyi 10 regeni listele",
			["chip2"] = "En iyi boşta 5★ antrenörleri bul"
		},
		["en"] = new()
		{
			["tooltip"] = "AI Assistant — Side Panel (Ctrl+I)",
			["welcome"] = "Hi! Scout live FM27 **players & 5★ staff**, **compare players** side-by-side, analyze squads, or apply **live edits** with safe preview & Undo.",
			["cfg_hint"] = "Just paste your API key & hit Save — provider (Gemini, ChatGPT, Claude, Groq, OpenRouter) is detected automatically!",
			["free_key"] = "Get Free API Key", ["advanced"] = "Advanced",
			["provider"] = "Provider", ["model"] = "Model", ["key_ph"] = "Paste API key here (AIza… / AQ.… / sk-… / gsk_…)…",
			["save"] = "Save", ["clear"] = "Clear chat", ["send"] = "Send", ["stop"] = "Stop",
			["popout"] = "Pop out to window", ["dock"] = "Dock to side panel", ["close"] = "Close panel",
			["ask_ph"] = "Scout, compare, or ask for a live edit…",
			["need_key"] = "Please enter your API key and click Save first.",
			["thinking"] = "Thinking…", ["cancelled"] = "Cancelled",
			["confirm_title"] = "Confirm Live Edit", ["apply"] = "Apply", ["applied"] = "Applied", ["cancel"] = "Cancel",
			["chip1"] = "List top 10 U20 regens by PA",
			["chip2"] = "Find best unemployed 5★ coaches"
		},
		["es"] = new()
		{
			["tooltip"] = "Asistente IA (Ctrl+I)", ["welcome"] = "¡Hola! Busca **regens y preparadores 5★**, **compara jugadores** o edita en vivo con vista previa.",
			["cfg_hint"] = "Pega tu clave API y pulsa Guardar — el proveedor se detecta automáticamente.", ["free_key"] = "Clave API Gratis", ["advanced"] = "Avanzado",
			["provider"] = "Proveedor", ["model"] = "Modelo", ["key_ph"] = "Pega tu clave API…", ["save"] = "Guardar", ["clear"] = "Limpiar", ["send"] = "Enviar", ["stop"] = "Detener",
			["popout"] = "Abrir en ventana", ["dock"] = "Fijar al panel", ["close"] = "Cerrar", ["ask_ph"] = "Busca, compara o edita en vivo…",
			["need_key"] = "Introduce tu clave API.", ["thinking"] = "Pensando…", ["cancelled"] = "Cancelado",
			["confirm_title"] = "Confirmar edición", ["apply"] = "Aplicar", ["applied"] = "Aplicado", ["cancel"] = "Cancelar",
			["chip1"] = "Top 10 regens sub-20 por PA", ["chip2"] = "Mejores preparadores 5★ libres"
		},
		["pt"] = new()
		{
			["tooltip"] = "Assistente IA (Ctrl+I)", ["welcome"] = "Olá! Busque **regens e staff 5★**, **compare jogadores** ou edite ao vivo com prévia.",
			["cfg_hint"] = "Cole sua chave API e clique em Salvar — o provedor é detectado automaticamente.", ["free_key"] = "Chave API Grátis", ["advanced"] = "Avançado",
			["provider"] = "Provedor", ["model"] = "Modelo", ["key_ph"] = "Cole sua chave API…", ["save"] = "Salvar", ["clear"] = "Limpar", ["send"] = "Enviar", ["stop"] = "Parar",
			["popout"] = "Abrir em janela", ["dock"] = "Fixar no painel", ["close"] = "Fechar", ["ask_ph"] = "Busque, compare ou edite ao vivo…",
			["need_key"] = "Insira sua chave API.", ["thinking"] = "Pensando…", ["cancelled"] = "Cancelado",
			["confirm_title"] = "Confirmar edição", ["apply"] = "Aplicar", ["applied"] = "Aplicado", ["cancel"] = "Cancelar",
			["chip1"] = "Top 10 regens sub-20 por PA", ["chip2"] = "Melhores preparadores 5★ livres"
		},
		["fr"] = new()
		{
			["tooltip"] = "Assistant IA (Ctrl+I)", ["welcome"] = "Bonjour ! Cherchez des **regens et préparateurs 5★**, **comparez des joueurs** ou éditez en direct.",
			["cfg_hint"] = "Collez votre clé API et cliquez sur Enregistrer — détection automatique.", ["free_key"] = "Clé API Gratuite", ["advanced"] = "Avancé",
			["provider"] = "Fournisseur", ["model"] = "Modèle", ["key_ph"] = "Collez votre clé API…", ["save"] = "Enregistrer", ["clear"] = "Effacer", ["send"] = "Envoyer", ["stop"] = "Arrêter",
			["popout"] = "Détacher en fenêtre", ["dock"] = "Ancrer au panneau", ["close"] = "Fermer", ["ask_ph"] = "Scoutez, comparez ou éditez…",
			["need_key"] = "Veuillez saisir votre clé API.", ["thinking"] = "Réflexion…", ["cancelled"] = "Annulé",
			["confirm_title"] = "Confirmer la modification", ["apply"] = "Appliquer", ["applied"] = "Appliqué", ["cancel"] = "Annuler",
			["chip1"] = "Top 10 regens U20 par PA", ["chip2"] = "Meilleurs préparateurs 5★ libres"
		},
		["de"] = new()
		{
			["tooltip"] = "KI-Assistent (Strg+I)", ["welcome"] = "Hallo! Suche **Regens & 5★-Trainer**, **vergleiche Spieler** oder bearbeite live mit Vorschau.",
			["cfg_hint"] = "API-Key einfügen & Speichern — Anbieter wird automatisch erkannt.", ["free_key"] = "Kostenloser API-Key", ["advanced"] = "Erweitert",
			["provider"] = "Anbieter", ["model"] = "Modell", ["key_ph"] = "API-Key einfügen…", ["save"] = "Speichern", ["clear"] = "Leeren", ["send"] = "Senden", ["stop"] = "Stopp",
			["popout"] = "In Fenster lösen", ["dock"] = "Rechts andocken", ["close"] = "Schließen", ["ask_ph"] = "Spieler suchen, vergleichen oder bearbeiten…",
			["need_key"] = "Bitte API-Key eingeben.", ["thinking"] = "Denkt nach…", ["cancelled"] = "Abgebrochen",
			["confirm_title"] = "Live-Änderung bestätigen", ["apply"] = "Anwenden", ["applied"] = "Angewendet", ["cancel"] = "Abbrechen",
			["chip1"] = "Top 10 U20-Regens nach PA", ["chip2"] = "Beste freie 5★-Trainer"
		},
		["it"] = new()
		{
			["tooltip"] = "Assistente IA (Ctrl+I)", ["welcome"] = "Ciao! Cerca **regen e staff 5★**, **confronta giocatori** o modifica live con anteprima.",
			["cfg_hint"] = "Incolla la chiave API e premi Salva — rilevamento automatico.", ["free_key"] = "Chiave API Gratis", ["advanced"] = "Avanzate",
			["provider"] = "Provider", ["model"] = "Modello", ["key_ph"] = "Incolla la chiave API…", ["save"] = "Salva", ["clear"] = "Pulisci", ["send"] = "Invia", ["stop"] = "Ferma",
			["popout"] = "Apri in finestra", ["dock"] = "Fissa al pannello", ["close"] = "Chiudi", ["ask_ph"] = "Cerca, confronta o modifica…",
			["need_key"] = "Inserisci la chiave API.", ["thinking"] = "Elaborazione…", ["cancelled"] = "Annullato",
			["confirm_title"] = "Conferma modifica", ["apply"] = "Applica", ["applied"] = "Applicato", ["cancel"] = "Annulla",
			["chip1"] = "Top 10 regen U20 per PA", ["chip2"] = "Migliori preparatori 5★ liberi"
		},
		["nl"] = new()
		{
			["tooltip"] = "AI-assistent (Ctrl+I)", ["welcome"] = "Hoi! Zoek **regens & 5★-staf**, **vergelijk spelers** of bewerk veilig live.",
			["cfg_hint"] = "Plak je API-sleutel en klik op Opslaan — automatische herkenning.", ["free_key"] = "Gratis API-sleutel", ["advanced"] = "Geavanceerd",
			["provider"] = "Provider", ["model"] = "Model", ["key_ph"] = "Plak je API-sleutel…", ["save"] = "Opslaan", ["clear"] = "Wissen", ["send"] = "Versturen", ["stop"] = "Stop",
			["popout"] = "Open in venster", ["dock"] = "Vastzetten in paneel", ["close"] = "Sluiten", ["ask_ph"] = "Zoek, vergelijk of bewerk…",
			["need_key"] = "Voer je API-sleutel in.", ["thinking"] = "Denken…", ["cancelled"] = "Geannuleerd",
			["confirm_title"] = "Bevestig bewerking", ["apply"] = "Toepassen", ["applied"] = "Toegepast", ["cancel"] = "Annuleren",
			["chip1"] = "Top 10 U20 regens op PA", ["chip2"] = "Beste vrije 5★-coaches"
		},
		["pl"] = new()
		{
			["tooltip"] = "Asystent AI (Ctrl+I)", ["welcome"] = "Cześć! Szukaj **regenów i trenerów 5★**, **porównuj piłkarzy** lub edytuj na żywo.",
			["cfg_hint"] = "Wklej klucz API i kliknij Zapisz — dostawca zostanie wykryty automatycznie.", ["free_key"] = "Darmowy klucz API", ["advanced"] = "Zaawansowane",
			["provider"] = "Dostawca", ["model"] = "Model", ["key_ph"] = "Wklej klucz API…", ["save"] = "Zapisz", ["clear"] = "Wyczyść", ["send"] = "Wyślij", ["stop"] = "Stop",
			["popout"] = "Otwórz w oknie", ["dock"] = "Przypnij do panelu", ["close"] = "Zamknij", ["ask_ph"] = "Szukaj, porównuj lub edytuj…",
			["need_key"] = "Wpisz klucz API.", ["thinking"] = "Myślenie…", ["cancelled"] = "Anulowano",
			["confirm_title"] = "Potwierdź edycję", ["apply"] = "Zastosuj", ["applied"] = "Zastosowano", ["cancel"] = "Anuluj",
			["chip1"] = "Top 10 regenów U20 wg PA", ["chip2"] = "Najlepsi wolni trenerzy 5★"
		},
		["ru"] = new()
		{
			["tooltip"] = "ИИ-ассистент (Ctrl+I)", ["welcome"] = "Привет! Ищите **регенов и тренеров 5★**, **сравнивайте игроков** или редактируйте игру в реальном времени.",
			["cfg_hint"] = "Вставьте API-ключ и нажмите Сохранить — провайдер определится автоматически.", ["free_key"] = "Бесплатный ключ", ["advanced"] = "Ещё",
			["provider"] = "Провайдер", ["model"] = "Модель", ["key_ph"] = "Вставьте API-ключ…", ["save"] = "Сохранить", ["clear"] = "Очистить", ["send"] = "Отправить", ["stop"] = "Стоп",
			["popout"] = "Открыть в окне", ["dock"] = "Закрепить справа", ["close"] = "Закрыть", ["ask_ph"] = "Поиск, сравнение или правка…",
			["need_key"] = "Введите API-ключ.", ["thinking"] = "Думает…", ["cancelled"] = "Отменено",
			["confirm_title"] = "Подтвердите изменение", ["apply"] = "Применить", ["applied"] = "Применено", ["cancel"] = "Отмена",
			["chip1"] = "Топ-10 регенов U20 по PA", ["chip2"] = "Лучшие свободные тренеры 5★"
		},
		["ja"] = new()
		{
			["tooltip"] = "AIアシスタント (Ctrl+I)", ["welcome"] = "こんにちは！**リジェンや5★コーチ検索**、**選手比較**、確認付き**ライブ編集**が行えます。",
			["cfg_hint"] = "APIキーを貼り付けて保存を押すだけでプロバイダーを自動認識します。", ["free_key"] = "無料APIキー取得", ["advanced"] = "詳細",
			["provider"] = "プロバイダー", ["model"] = "モデル", ["key_ph"] = "APIキーを貼り付け…", ["save"] = "保存", ["clear"] = "クリア", ["send"] = "送信", ["stop"] = "停止",
			["popout"] = "別ウィンドウで開く", ["dock"] = "右パネルに固定", ["close"] = "閉じる", ["ask_ph"] = "選手検索・比較・ライブ編集を依頼…",
			["need_key"] = "先にAPIキーを保存してください。", ["thinking"] = "考え中…", ["cancelled"] = "キャンセル",
			["confirm_title"] = "ライブ編集の確認", ["apply"] = "適用", ["applied"] = "適用済み", ["cancel"] = "キャンセル",
			["chip1"] = "PA上位のU20リジェン10人を表示", ["chip2"] = "フリーの優秀な5★コーチを検索"
		},
		["ko"] = new()
		{
			["tooltip"] = "AI 어시스턴트 (Ctrl+I)", ["welcome"] = "안녕하세요! **생성 선수·5★ 코치 검색**, **선수 비교**, 안전한 **실시간 편집**을 지원합니다.",
			["cfg_hint"] = "API 키를 붙여넣고 저장을 누르면 제공자가 자동 인식됩니다.", ["free_key"] = "무료 API 키 받기", ["advanced"] = "고급",
			["provider"] = "제공자", ["model"] = "모델", ["key_ph"] = "API 키 붙여넣기…", ["save"] = "저장", ["clear"] = "지우기", ["send"] = "보내기", ["stop"] = "중지",
			["popout"] = "새 창으로 분리", ["dock"] = "우측 패널에 고정", ["close"] = "닫기", ["ask_ph"] = "선수 검색, 비교 또는 편집 요청…",
			["need_key"] = "먼저 API 키를 저장하세요.", ["thinking"] = "생각 중…", ["cancelled"] = "취소됨",
			["confirm_title"] = "실시간 편집 확인", ["apply"] = "적용", ["applied"] = "적용 완료", ["cancel"] = "취소",
			["chip1"] = "PA 기준 U20 생성 선수 TOP 10", ["chip2"] = "무직 5★ 코치 찾기"
		}
	};
}

public sealed class AiAssistantWindow : Window
{
	public AiAssistantWindow(Window owner, AiAssistantPanel panel, Action onRedockOnClose)
	{
		Owner = owner;
		Title = "SquadEditor AI";
		Width = 480;
		Height = 680;
		MinWidth = 380;
		MinHeight = 460;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		Background = Build.Res("Bg");
		Foreground = Build.Res("Text");
		FontFamily = (FontFamily)Application.Current.Resources["UiFont"];
		Content = panel;

		Loaded += (_, _) => panel.FocusInput();
		Closing += (_, _) =>
		{
			Content = null;
			onRedockOnClose();
		};
	}

	public static string TooltipText => AiAssistantPanel.TooltipText;
}
