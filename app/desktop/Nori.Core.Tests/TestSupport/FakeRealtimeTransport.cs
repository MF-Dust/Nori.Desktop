using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Nori.Core.Voice.Stt;

namespace Nori.Core.Tests.TestSupport;

/// <summary>可控的 Realtime WebSocket 测试传输，支持分片、关闭、阻塞与并发观测。</summary>
internal sealed class FakeRealtimeTransport : IRealtimeWebSocketTransport
{
	private sealed record IncomingItem(WebSocketMessageType MessageType, byte[] Bytes, bool EndOfMessage);

	private readonly Channel<IncomingItem> _incoming = Channel.CreateUnbounded<IncomingItem>();
	private readonly Lock _sendGate = new();
	private IncomingItem? _currentItem;
	private int _currentOffset;
	private int _inFlightSends;

	public WebSocketState State { get; private set; } = WebSocketState.None;
	public Uri? ConnectedUri { get; private set; }
	public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
	public TimeSpan? KeepAliveInterval { get; private set; }
	public List<string> SentTextMessages { get; } = [];
	public int MaxConcurrentSends { get; private set; }
	public bool CloseCalled { get; private set; }
	public bool Aborted { get; private set; }
	public bool Disposed { get; private set; }
	public Exception? ConnectException { get; set; }
	public Exception? SendException { get; set; }
	public TimeSpan SendDelay { get; set; } = TimeSpan.Zero;
	public bool BlockAllSends { get; set; }
	public bool BlockSendsAfterSessionUpdate { get; set; }
	public bool HangClose { get; set; }
	public TaskCompletionSource? FirstAudioSendStarted { get; set; }

	public void QueueIncomingText(string json) =>
		_incoming.Writer.TryWrite(new IncomingItem(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json), true));

	public void QueueIncomingFragment(byte[] bytes, bool endOfMessage) =>
		_incoming.Writer.TryWrite(new IncomingItem(WebSocketMessageType.Text, bytes, endOfMessage));

	public void QueueClose() =>
		_incoming.Writer.TryWrite(new IncomingItem(WebSocketMessageType.Close, [], true));

	public void SetRequestHeader(string name, string value) => Headers[name] = value;

	public void ConfigureKeepAlive(TimeSpan keepAliveInterval) => KeepAliveInterval = keepAliveInterval;

	public Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (ConnectException is not null) throw ConnectException;
		ConnectedUri = uri;
		State = WebSocketState.Open;
		return Task.CompletedTask;
	}

	public async ValueTask SendTextAsync(ReadOnlyMemory<byte> utf8Json, CancellationToken cancellationToken)
	{
		int active = Interlocked.Increment(ref _inFlightSends);
		lock (_sendGate)
		{
			if (active > MaxConcurrentSends) MaxConcurrentSends = active;
		}

		try
		{
			string text = Encoding.UTF8.GetString(utf8Json.Span);
			bool isAudioSend = !text.Contains("\"session.update\"", StringComparison.Ordinal);

			if (BlockAllSends || (BlockSendsAfterSessionUpdate && isAudioSend))
			{
				if (isAudioSend) FirstAudioSendStarted?.TrySetResult();
				await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
			}

			if (SendException is not null && isAudioSend)
			{
				throw SendException;
			}

			if (SendDelay > TimeSpan.Zero)
			{
				await Task.Delay(SendDelay, cancellationToken).ConfigureAwait(false);
			}

			lock (_sendGate)
			{
				SentTextMessages.Add(text);
			}
		}
		finally
		{
			Interlocked.Decrement(ref _inFlightSends);
		}
	}

	public async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
	{
		if (_currentItem is null)
		{
			_currentItem = await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
			_currentOffset = 0;
		}

		IncomingItem item = _currentItem;
		if (item.MessageType == WebSocketMessageType.Close)
		{
			_currentItem = null;
			State = WebSocketState.CloseReceived;
			return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
		}

		int remaining = item.Bytes.Length - _currentOffset;
		int toCopy = Math.Min(remaining, buffer.Length);
		item.Bytes.AsSpan(_currentOffset, toCopy).CopyTo(buffer.Span);
		_currentOffset += toCopy;

		bool finishedItem = _currentOffset >= item.Bytes.Length;
		bool endOfMessage = finishedItem && item.EndOfMessage;
		if (finishedItem)
		{
			_currentItem = null;
			_currentOffset = 0;
		}

		return new ValueWebSocketReceiveResult(toCopy, item.MessageType, endOfMessage);
	}

	public async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
	{
		if (HangClose)
		{
			await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
		}
		CloseCalled = true;
		State = WebSocketState.Closed;
	}

	public void Abort()
	{
		Aborted = true;
		State = WebSocketState.Aborted;
	}

	public ValueTask DisposeAsync()
	{
		Disposed = true;
		_incoming.Writer.TryComplete();
		return ValueTask.CompletedTask;
	}
}
