using Avalonia.Media;
using Avalonia.Media.Immutable;
using Nori.Desktop.Appearance;

namespace Nori.Desktop.QuickChat;

/// <summary>局部聊天材质复用统一令牌，透明度保留原有浮层形态。</summary>
internal static class QuickChatPalette
{
	internal static readonly IBrush Dark = new ImmutableSolidColorBrush(Tint("chat-ai-text", 255));
	internal static readonly IBrush Mint = new ImmutableSolidColorBrush(Tint("chat-ai-bg", 255));
	internal static readonly IBrush MintLight = new ImmutableSolidColorBrush(Tint("chat-ai-bg-end", 255));
	internal static readonly IBrush PlayerText = new ImmutableSolidColorBrush(Tint("chat-user-text", 255));
	internal static readonly IBrush Error = new ImmutableSolidColorBrush(Tint("chat-user-bg", 240));
	internal static readonly IBrush ComposerBorder = new ImmutableSolidColorBrush(Tint("chat-ai-bg", 32));
	internal static readonly IBrush ComposerFocusedBorder = new ImmutableSolidColorBrush(Tint("chat-ai-bg", 128));
	internal static readonly IBrush Placeholder = new ImmutableSolidColorBrush(Tint("chat-ai-bg", 128));
	internal static readonly IBrush FocusedPlaceholder = new ImmutableSolidColorBrush(Tint("chat-focus-placeholder", 255));
	internal static readonly IBrush DisabledArrow = new ImmutableSolidColorBrush(Tint("chat-composer", 96));
	internal static readonly IBrush BubbleBorder = new ImmutableSolidColorBrush(Tint("chat-white", 112));
	internal static readonly IBrush PlayerBorder = new ImmutableSolidColorBrush(Tint("chat-user-border", 48));

	internal static Color Tint(string key, byte alpha = 255)
	{
		Color color = NoriThemeTokens.Color(key);
		return Color.FromArgb(alpha, color.R, color.G, color.B);
	}
}
