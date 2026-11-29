using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Nori.Desktop.Bridge;

namespace Nori.Desktop.Windows;

/// <summary>
/// 窗口定义。
/// 启动时预建的原生窗口配置。设置、记忆、模型和对话窗口按需创建。
/// </summary>
public sealed record WindowDefinition
{
	/// <summary>窗口标签</summary>
	public required string Label { get; init; }

	/// <summary>窗口标题</summary>
	public required string Title { get; init; }

	/// <summary>宽度 (DIP，逻辑像素)</summary>
	public required double Width { get; init; }

	/// <summary>高度 (DIP)</summary>
	public required double Height { get; init; }

	/// <summary>最小宽度</summary>
	public double? MinWidth { get; init; }

	/// <summary>最小高度</summary>
	public double? MinHeight { get; init; }

	/// <summary>是否可缩放</summary>
	public bool CanResize { get; init; }

	/// <summary>是否置顶</summary>
	public bool Topmost { get; init; }

	/// <summary>是否显示在任务栏</summary>
	public bool ShowInTaskbar { get; init; } = true;

	/// <summary>
	/// 启动时预建的四个窗口定义；原生设置、记忆、模型和对话窗口由窗口调度按需创建。
	///
	/// 全部无边框 + 透明 + 启动隐藏, 由窗口调度决定谁先显示
	/// </summary>
	public static IReadOnlyList<WindowDefinition> All { get; } =
	[
		new()
		{
			Label = WindowLabels.FirstRun,
			Title = "Nori Desktop Pet",
			Width = NativeWindowSizing.FirstRunSize.Width,
			Height = NativeWindowSizing.FirstRunSize.Height,
			MinWidth = NativeWindowSizing.MinimumSize.Width,
			MinHeight = NativeWindowSizing.MinimumSize.Height,
			CanResize = false,
		},
		new()
		{
			Label = WindowLabels.Init,
			Title = "Nori Desktop Pet",
			Width = 480,
			Height = 320,
			CanResize = false,
		},
		new()
		{
			Label = WindowLabels.Main,
			Title = "Nori Desktop Pet",
			Width = NativeWindowSizing.DefaultSize.Width,
			Height = NativeWindowSizing.DefaultSize.Height,
			MinWidth = NativeWindowSizing.MinimumSize.Width,
			MinHeight = NativeWindowSizing.MinimumSize.Height,
			CanResize = true,
		},
		new()
		{
			Label = WindowLabels.Pet,
			Title = "Nori",
			Width = 400,
			Height = 520,
			CanResize = false,
			Topmost = true,
			ShowInTaskbar = false,
		},
	];
}

/// <summary>
/// 窗口标签常量
/// </summary>
public static class WindowLabels
{
	/// <summary>按需创建的原生设置窗口。</summary>
	public const string Settings = "settings";

	/// <summary>按需创建的原生记忆窗口。</summary>
	public const string Memory = "memory";

	/// <summary>按需创建的原生模型窗口。</summary>
	public const string Models = "models";

	/// <summary>按需创建的原生对话窗口。</summary>
	public const string Chat = "chat";

	/// <summary>独立于完整聊天的可信原生快捷聊天表面。</summary>
	public const string QuickChat = "quick-chat";

	/// <summary>首次运行向导</summary>
	public const string FirstRun = "first-run";

	/// <summary>初始化 (资源下载) 中转窗口</summary>
	public const string Init = "init";

	/// <summary>主界面</summary>
	public const string Main = "main";

	/// <summary>伴侣视窗</summary>
	public const string Pet = "pet";
}

/// <summary>原生窗口的桥接上下文。</summary>
internal sealed class WindowContext(Window owner, string label) : IBridgeSource
{
	public string Label { get; } = label;
	public Window? Self { get; } = owner;

	public void PostEvent(string name, object? payload) { }
}
