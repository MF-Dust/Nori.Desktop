using System;
using Avalonia;
using Nori.Core;
using Nori.Core.Data;
using Nori.Core.Platform;
using Nori.Desktop.Diagnostics;
using Nori.Desktop.Startup;
using Nori.Startup;

namespace Nori.Desktop;

/// <summary>
/// 进程入口
/// </summary>
internal static class Program
{
	private static int _activationPending;
	private static readonly Lock ActivationFailureGate = new();
	private static (string Message, Exception Exception)? _pendingActivationFailure;

	internal static StartupOptions? Options { get; private set; }
	internal static AppStoragePaths? StoragePaths { get; private set; }
	internal static Nori.Core.Logging.FileLogger? Logger { get; private set; }

	internal static bool ConsumePendingActivation() => Interlocked.Exchange(ref _activationPending, 0) == 1;

	internal static void QueueActivation() => Interlocked.Exchange(ref _activationPending, 1);

	internal static string RuntimeRid() => LinuxStartupError.RuntimeRid();

	/// <summary>原生图形驱动缓存随包隔离，避免复用用户目录中其他应用留下的 Mesa 缓存。</summary>
	internal static void ConfigureGraphicsCache(AppStoragePaths paths) =>
		PlatformServices.Current.ConfigureGraphicsCache(paths.ResourcesCacheDirectory);

	private static void ShowStartupError(string title, string message)
	{
		StartupSplash.Complete();
		LinuxStartupError.ShowPlatformError(title, Nori.Core.Security.SensitiveDataRedactor.Redact(message));
	}

	private static void ActivateFirstInstance()
	{
		if (Application.Current is App app) app.ActivateMainWindow();
		else QueueActivation();
	}

	/// <summary>唤起通道失败不阻断启动；日志尚未建立时先暂存，建立后补记。</summary>
	private static void ReportActivationFailure(string message, Exception exception)
	{
		lock (ActivationFailureGate)
		{
			if (Logger is { } logger) WriteActivationFailure(logger, message, exception);
			else _pendingActivationFailure = (message, exception);
		}
	}

	private static void AttachActivationFailureLog(Nori.Core.Logging.FileLogger logger)
	{
		lock (ActivationFailureGate)
		{
			Logger = logger;
			if (_pendingActivationFailure is not { } pending) return;
			_pendingActivationFailure = null;
			WriteActivationFailure(logger, pending.Message, pending.Exception);
		}
	}

	private static void WriteActivationFailure(Nori.Core.Logging.FileLogger logger, string message, Exception exception) =>
		logger.Write(Nori.Core.Logging.LogSource.Backend, "warn", message, "Lifecycle", "app.activation_unavailable", exception);

	private static string? SafeEarlyLogDirectory()
	{
		if (StoragePaths is not { } paths || !File.Exists(paths.MarkerPath)) return null;
		try
		{
			if ((File.GetAttributes(paths.MarkerPath) & FileAttributes.ReparsePoint) != 0) return null;
			AppStoragePaths.EnsureNoReparsePoints(paths.LogsDirectory, paths.PackageRoot);
			return paths.LogsDirectory;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			return null;
		}
	}

	[STAThread]
	public static void Main(string[] args)
	{
		using IDisposable splash = StartupSplash.Start();
		StartupSplash.Report(5, "正在确认启动环境");
		if (!StartupOptions.TryParse(args, out StartupOptions? startup, out string parseError))
		{
			ShowStartupError("启动参数错误", parseError);
			Environment.ExitCode = 2;
			return;
		}

		Options = startup;
		bool safeMode = startup?.SafeMode == true;
		try
		{
			StoragePaths = AppStoragePathResolver.Resolve();
		}
		catch (Exception exception)
		{
			string summary = Nori.Core.Security.SensitiveDataRedactor.ExceptionSummary(exception);
			CrashReporter.LogEarlyStartupFailure("存储包根不可用", exception, SafeEarlyLogDirectory());
			ShowStartupError("存储包根不可用", summary);
			Environment.ExitCode = 2;
			return;
		}

		// 在 Avalonia 启动前就挂上域级兜底, 尽早覆盖启动期异常 (参考 ClassIsland Program.cs)
		CrashReporter.RegisterDomainHandler();
		using SingleInstanceGuard? singleInstance = SingleInstanceGuard.TryAcquire(ActivateFirstInstance, signalExisting: !safeMode, onFailure: ReportActivationFailure);
		if (singleInstance is null)
		{
			if (safeMode)
			{
				Console.Error.WriteLine("安全模式无法启动: Nori 已有一个实例正在运行");
				Environment.ExitCode = 3;
			}
			return;
		}
		try
		{
			AppStoragePaths paths = StoragePaths ?? throw new InvalidOperationException("存储路径尚未初始化");
			StartupSplash.Report(15, "正在准备本地存储");
			StorageBootstrapper.Bootstrap(paths, ProductVersion.Current, RuntimeRid());
			ConfigureGraphicsCache(paths);
			Nori.Core.Logging.FileLogger logger = new(paths.LogsDirectory);
			AttachActivationFailureLog(logger);
			CrashReporter.AttachLogger(logger);
			BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
		}
		catch (Exception exception)
		{
			string summary = Nori.Core.Security.SensitiveDataRedactor.ExceptionSummary(exception);
			// marker 尚未提交时不能在 data 下创建日志目录，否则下一次启动会把它视为无 marker 脏数据。
			CrashReporter.LogEarlyStartupFailure("存储初始化失败", exception, SafeEarlyLogDirectory());
			ShowStartupError("存储初始化失败", summary);
			Environment.ExitCode = 1;
		}
		finally
		{
			Logger?.Write(Nori.Core.Logging.LogSource.Backend, "info", "应用退出", "Lifecycle", "app.shutdown");
			Logger?.Dispose();
			Avalonia.Logging.Logger.Sink = null;
			CrashReporter.DetachLogger();
			Logger = null;
		}
	}

	/// <summary>
	/// Avalonia 配置 (设计器也会用到, 不要删)
	/// </summary>
	public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
		.UsePlatformDetect()
		.UseNoriLinuxBackend()
		.LogToTrace()
		.AfterSetup(_ =>
		{
			if (Logger is { } logger) Avalonia.Logging.Logger.Sink = new AvaloniaLogSink(logger);
		});
}
