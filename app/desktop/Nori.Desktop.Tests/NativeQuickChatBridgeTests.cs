using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Nori.Core.Agent;
using Nori.Desktop.Bridge;
using Nori.Desktop.Chat;
using Nori.Desktop.Runtime;
using Nori.Desktop.Windows;

namespace Nori.Desktop.Tests;

/// <summary>Quick Chat 的独立来源身份、命令边界与会话生命周期。</summary>
public partial class BridgeCommandsTests
{
	private sealed class QuickChatTestSource : IBridgeSource, IDisposable
	{
		private readonly CancellationTokenSource _lifetime = new();
		private int _disposed;

		public QuickChatTestSource(string label = WindowLabels.QuickChat)
		{
			Label = label;
			LifetimeToken = _lifetime.Token;
		}

		public string Label { get; }
		public Window? Self => null;
		public CancellationToken LifetimeToken { get; }
		public ConcurrentQueue<JsonElement> Events { get; } = new();
		public Action<JsonElement>? Received { get; set; }

		public void PostEvent(string name, object? payload)
		{
			JsonElement value = JsonSerializer.SerializeToElement(payload, BridgeJson.Options);
			Events.Enqueue(value);
			Received?.Invoke(value);
		}

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
			_lifetime.Cancel();
			_lifetime.Dispose();
		}
	}

	[Fact]
	public async Task QuickChatApprovalIsScopedToOriginalSource()
	{
		using QuickChatTestSource original = new();
		using QuickChatTestSource other = new();
		BridgeCommands commands = CreateCommands();
		Task<bool> decision = _runtime.RequestApprovalAsync(original, "quick-session", new ToolApprovalRequest
		{
			RequestId = "quick-approval",
			ToolName = "writeFile",
			PermissionLevel = "confirm",
		}, CancellationToken.None);

		Assert.False(Assert.IsType<bool>(await commands.InvokeAsync(other, "approval_respond", Args(new {requestId = "quick-approval", approved = true}))));
		Assert.True(Assert.IsType<bool>(await commands.InvokeAsync(original, "approval_respond", Args(new {requestId = "quick-approval", approved = true}))));
		Assert.True(await decision.WaitAsync(TimeSpan.FromSeconds(2)));
	}

	[Fact]
	public Task QuickChatCancelIsScopedToOriginalSourceAndReleasesOnDispose() => WithSettingsUiAsync(async () =>
	{
		NativeChatHttpHandler handler = new();
		using HttpClient http = new(handler);
		await using AppRuntime runtime = CreateNativeChatRuntime(http);
		using QuickChatTestSource original = new();
		using QuickChatTestSource other = new();
		string sessionId = runtime.StartChat(original, "quick cancel");
		await handler.StreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

		Assert.False(runtime.CancelChat(other, sessionId));
		Assert.True(runtime.CancelChat(original, sessionId));
		await WaitUntilAsync(() => !runtime.IsSessionActive(sessionId));
		using (AgentSessionLease lease = runtime.Engine.ReserveSession("quick-after-cancel")) { }

		string disposedSession = runtime.StartChat(original, "quick dispose");
		await handler.StreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
		original.Dispose();
		await WaitUntilAsync(() => !runtime.IsSessionActive(disposedSession));
		using AgentSessionLease released = runtime.Engine.ReserveSession("quick-after-dispose");
	});

	[Fact]
	public Task QuickChatMessagesAppearInFullHistory() => WithSettingsUiAsync(async () =>
	{
		NativeChatHttpHandler handler = new()
		{
			StreamBody = "event: done\ndata: {\"text\":\"quick reply\"}\n\n",
		};
		using HttpClient http = new(handler);
		await using AppRuntime runtime = CreateNativeChatRuntime(http);
		using QuickChatTestSource source = new();
		TaskCompletionSource<JsonElement> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
		source.Received = payload =>
		{
			if (payload.TryGetProperty("type", out JsonElement type) && type.GetString() == "complete")
				completed.TrySetResult(payload);
		};

		runtime.StartChat(source, "quick message");
		await handler.StreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
		handler.ReleaseStream.TrySetResult();
		await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));

		JsonElement page = JsonSerializer.SerializeToElement(
			await CreateCommands().InvokeAsync(source, "chat_history_page", Args(new {limit = 20})),
			BridgeJson.Options);
		string history = page.GetRawText();
		Assert.Contains("quick message", history, StringComparison.Ordinal);
		Assert.Contains("quick reply", history, StringComparison.Ordinal);
	});

	[Theory]
	[InlineData(1.0)]
	[InlineData(1.25)]
	[InlineData(1.5)]
	[InlineData(2.0)]
	public void QuickChatComposerAlignsFlushWithPetViewportBottomAcrossScales(double scale)
	{
		Avalonia.PixelRect work = new(0, 0, 3840, 2160);
		Avalonia.PixelPoint petPos = new(600, 400);
		Avalonia.Size petSize = new(280, 190);
		Nori.Desktop.QuickChat.QuickChatPlacement idle = Nori.Desktop.QuickChat.QuickChatLayout.Calculate(
			petPos, petSize, scale, work, 74);
		Nori.Desktop.QuickChat.QuickChatPlacement expanded = Nori.Desktop.QuickChat.QuickChatLayout.Calculate(
			petPos, petSize, scale, work, 240);

		int petBottom = petPos.Y + (int)Math.Round(petSize.Height * scale);
		int composerTop = idle.Position.Y + (int)Math.Round(Nori.Desktop.QuickChat.QuickChatLayout.ShadowMargin * scale);
		Assert.Equal(petBottom, composerTop);
		Assert.Equal(idle.Position.Y, expanded.Position.Y);
	}

	[Fact]
	public Task QuickChatKeepsComposerAnchoredAtTopAndGrowsBubblesDownward() => WithSettingsUiAsync(async () =>
	{
		QuickChatWindow window = new(_services);
		try
		{
			window.Show();
			window.UpdateLayout();

			double idleHeight = window.MeasureContentHeight(400);
			Assert.Equal(
				Nori.Desktop.QuickChat.QuickChatLayout.ComposerHeight + Nori.Desktop.QuickChat.QuickChatLayout.ShadowMargin * 2,
				idleHeight,
				4);

			Border composeBar = Avalonia.VisualTree.VisualExtensions
				.GetVisualDescendants(window)
				.OfType<Border>()
				.Single(control => control.Name == "QuickChatComposeBar");
			ScrollViewer bubbleScroll = Avalonia.VisualTree.VisualExtensions
				.GetVisualDescendants(window)
				.OfType<ScrollViewer>()
				.Single(control => control.Name == "QuickChatBubbleScroll");
			Assert.Equal(0, bubbleScroll.DesiredSize.Height, 4);
			Assert.Equal(0, composeBar.TranslatePoint(default, window.Body)!.Value.Y, 4);

			await window.Body.RefreshAsync();
			DateTimeOffset now = DateTimeOffset.UtcNow;
			Assert.True(window.Body.State.BeginSend("你好 Nori", now));
			window.Body.State.AcceptSession("quick-layout-session", now);
			window.Body.State.ApplyEvent(
				JsonSerializer.SerializeToElement(new { type = "complete", sessionId = "quick-layout-session", message = new { text = "我在这里。" } }),
				now);
			double expandedHeight = window.MeasureContentHeight(400);
			Assert.True(
				expandedHeight > idleHeight,
				$"idle={idleHeight}, expanded={expandedHeight}, bubbles={window.Body.State.Bubbles.Count}, scrollVis={bubbleScroll.IsVisible}, scrollDesired={bubbleScroll.DesiredSize}, bodyDesired={window.Body.DesiredSize}");
			window.Body.Arrange(new Rect(0, 0, 280, expandedHeight - Nori.Desktop.QuickChat.QuickChatLayout.ShadowMargin * 2));

			Assert.True(bubbleScroll.DesiredSize.Height > 0);
			double composeY = composeBar.TranslatePoint(default, window.Body)!.Value.Y;
			double scrollY = bubbleScroll.TranslatePoint(default, window.Body)!.Value.Y;
			Assert.Equal(0, composeY, 4);
			Assert.True(scrollY >= composeBar.Bounds.Height, $"composeY={composeY}, scrollY={scrollY}, composeH={composeBar.Bounds.Height}");
		}
		finally
		{
			await window.PrepareShutdownAsync();
			window.AllowClose = true;
			window.Close();
		}
	});
}
