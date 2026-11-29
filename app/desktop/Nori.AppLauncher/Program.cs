using System.Diagnostics;
using Nori.Startup;

namespace Nori.AppLauncher;

/// <summary>Nori 稳定根入口：只选择并启动一个已提交的部署槽。</summary>
internal static class Program
{
	private const string WaitPidArgument = "--launcher-wait-pid";
	private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

	[STAThread]
	private static int Main(string[] args)
	{
		try
		{
			WaitPid(args, out int? waitPid, out long? waitStartTicks, out List<string> forwarded);
			if (waitPid is not null) WaitForProcess(waitPid.Value, waitStartTicks);
			string packageRoot = ResolvePackageRoot();
			DeploymentSelection selection = DeploymentSelector.Select(packageRoot, LinuxStartupError.RuntimeRid());
			EnsureExecutable(selection.Entrypoint);
			ProcessStartInfo startInfo = new(selection.Entrypoint)
			{
				WorkingDirectory = packageRoot,
				UseShellExecute = false,
			};
			foreach (string argument in forwarded) startInfo.ArgumentList.Add(argument);
			startInfo.Environment["NORI_PACKAGE_ROOT"] = packageRoot;
			startInfo.Environment["NORI_DEPLOYMENT_ROOT"] = selection.DeploymentRoot;
			startInfo.Environment["NORI_LAUNCHER_PATH"] = Environment.ProcessPath ?? selection.Entrypoint;
			startInfo.Environment["NORI_EXECUTABLE_PATH"] = selection.Entrypoint;
			string splashPipe = $"nori-startup-{Guid.NewGuid():N}";
			startInfo.Environment["NORI_SPLASH_PIPE"] = splashPipe;
			// Entrypoint 已由 DeploymentSelector 限定在签名部署槽内并验证为普通文件。
			using Process child = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 Nori 宿主"); // nosemgrep
			using SplashProcess? splash = SplashProcess.TryStart(selection.Entrypoint, splashPipe, child);
			child.WaitForExit();
			return child.ExitCode;
		}
		catch (Exception exception)
		{
			LinuxStartupError.ShowPlatformError("Nori 启动失败", exception.Message);
			return 1;
		}
	}

	private static string ResolvePackageRoot()
	{
		string launcher = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定启动器路径");
		string directory = Path.GetDirectoryName(Path.GetFullPath(launcher)) ?? throw new InvalidOperationException("无法确定包根目录");
		// macOS 的 launcher 位于 Nori.app/Contents/MacOS，槽目录在 bundle 外层。
		if (OperatingSystem.IsMacOS() && Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(directory)) ?? "").Equals("Nori.app", StringComparison.Ordinal))
		{
			DirectoryInfo contents = Directory.GetParent(directory) ?? throw new InvalidOperationException("无法确定 macOS bundle 路径");
			DirectoryInfo bundle = contents.Parent ?? throw new InvalidOperationException("无法确定 macOS bundle 路径");
			return (bundle.Parent ?? throw new InvalidOperationException("无法确定 macOS 分发目录")).FullName;
		}
		return directory;
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "S127", Justification = "命令行解析消费选项值时必须推进同一个索引。")]
	private static void WaitPid(string[] args, out int? waitPid, out long? waitStartTicks, out List<string> forwarded)
	{
		waitPid = null;
		waitStartTicks = null;
		forwarded = [];
		for (int index = 0; index < args.Length;)
		{
			string argument = args[index++];
			if (argument.Equals(WaitPidArgument, StringComparison.Ordinal))
			{
				if (waitPid is not null || index >= args.Length || !int.TryParse(args[index++], out int pid) || pid <= 0)
					throw new ArgumentException("--launcher-wait-pid 必须带一个正整数 PID 且只能指定一次");
				waitPid = pid;
				continue;
			}
			if (argument.Equals("--launcher-wait-start-ticks", StringComparison.Ordinal))
			{
				if (waitStartTicks is not null || index >= args.Length || !long.TryParse(args[index++], out long ticks) || ticks <= 0)
					throw new ArgumentException("--launcher-wait-start-ticks 必须带一个正整数且只能指定一次");
				waitStartTicks = ticks;
				continue;
			}
			forwarded.Add(argument);
		}
		if (waitStartTicks is not null && waitPid is null) throw new ArgumentException("--launcher-wait-start-ticks 必须配合 --launcher-wait-pid");
		if (waitPid is not null && waitStartTicks is null) throw new ArgumentException("--launcher-wait-pid 必须同时带 --launcher-wait-start-ticks");
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "S2486", Justification = "等待进程的查询或退出异常不能遮蔽启动失败。")]
	private static void WaitForProcess(int pid, long? expectedStartTicks)
	{
		try
		{
			using Process process = Process.GetProcessById(pid);
			if (expectedStartTicks is not null && process.StartTime.ToUniversalTime().Ticks != expectedStartTicks.Value)
				throw new InvalidOperationException("等待的旧进程身份已变化，拒绝启动新实例");
			if (!process.WaitForExit((int)WaitTimeout.TotalMilliseconds))
				throw new TimeoutException("等待旧 Nori 进程退出超时，拒绝启动新实例");
		}
		catch (ArgumentException)
		{
			// 旧宿主已经退出。
		}

	}

	private static void EnsureExecutable(string path)
	{
		if (OperatingSystem.IsWindows()) return;
		UnixFileMode mode = File.GetUnixFileMode(path);
		UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
		if ((mode & execute) != execute) File.SetUnixFileMode(path, mode | execute);
	}
}
