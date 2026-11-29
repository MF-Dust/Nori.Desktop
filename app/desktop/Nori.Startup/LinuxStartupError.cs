using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nori.Startup;

/// <summary>启动失败时尽量给图形会话可见提示；工具缺失或无显示服务器仍由调用方输出标准错误。</summary>
internal static class LinuxStartupError
{
	internal static bool TryShow(string title, string message)
	{
		if (!OperatingSystem.IsLinux()) return false;
		foreach (string tool in new[] { "zenity", "kdialog" })
		{
			try
			{
				using Process? process = Process.Start(CreateCommand(tool, title, message));
				if (process is not null && (!process.WaitForExit(250) || process.ExitCode == 0)) return true;
			}
			catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
			{
				// 未安装该桌面的对话框工具时继续尝试另一种，不隐藏原始启动错误。
			}
		}
		return false;
	}

	internal static ProcessStartInfo CreateCommand(string tool, string title, string message)
	{
		ProcessStartInfo start = new(tool) { UseShellExecute = false };
		start.ArgumentList.Add("--title");
		start.ArgumentList.Add(title);
		start.ArgumentList.Add("--error");
		if (tool == "zenity")
		{
			start.ArgumentList.Add("--no-markup");
			start.ArgumentList.Add("--text");
		}
		start.ArgumentList.Add(message);
		return start;
	}

	internal static string RuntimeRid()
	{
		string rid = RuntimeInformation.RuntimeIdentifier;
		if (rid.StartsWith("win-", StringComparison.Ordinal) || rid.StartsWith("linux-", StringComparison.Ordinal) || rid.StartsWith("osx-", StringComparison.Ordinal)) return rid;
		string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
		string architecture = RuntimeInformation.OSArchitecture switch
		{
			Architecture.X64 => "x64",
			Architecture.Arm64 => "arm64",
			_ => throw new InvalidOperationException("不支持的 CPU 架构"),
		};
		return $"{os}-{architecture}";
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "S2486", Justification = "启动错误展示失败不能覆盖原始错误。")]
	internal static void ShowPlatformError(string title, string message)
	{
		if (OperatingSystem.IsWindows())
		{
			MessageBox(nint.Zero, message, title, 0x10);
			return;
		}
		if (OperatingSystem.IsMacOS())
		{
			try
			{
				ProcessStartInfo alert = new("osascript") { UseShellExecute = false };
				alert.ArgumentList.Add("-e");
				alert.ArgumentList.Add("display alert (system attribute \"NORI_ALERT_TITLE\") message (system attribute \"NORI_ALERT_MESSAGE\")");
				alert.Environment["NORI_ALERT_TITLE"] = title;
				alert.Environment["NORI_ALERT_MESSAGE"] = message;
				// 可执行文件和脚本均为固定字面量，动态文本只通过环境变量传值。
				using Process? process = Process.Start(alert); // nosemgrep
				if (process is null) throw new InvalidOperationException("无法显示启动错误");
				process.WaitForExit(5000);
				return;
			}
			catch { /* 进程已退出或无法查询时，启动器仍需输出原始错误。 */ }
		}
		Console.Error.WriteLine($"{title}: {message}");
		TryShow(title, message);
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int MessageBox(nint hWnd, string text, string caption, uint type);
}
