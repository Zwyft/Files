// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Security;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Registry;

namespace Files.App.Utils.Shell
{
	/// <summary>
	/// Provides methods to find and start Free Download Manager.
	/// </summary>
	internal static partial class FreeDownloadManagerHelper
	{
		public const string DownloadPageUrl = "https://www.freedownloadmanager.org/download.htm";

		private const string ExecutableName = "fdm.exe";
		private const string ProductName = "Free Download Manager";
		private const string ProtocolName = "fdm";
		private const string ClassesRegistryPath = @"SOFTWARE\Classes";
		private const string ProtocolCommandRegistryPath = $@"{ClassesRegistryPath}\{ProtocolName}\shell\open\command";
		private const string UninstallRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

		// Free Download Manager 6.37 registers its Inno Setup uninstall key with an extra closing brace.
		private static readonly string[] UninstallProductKeys =
		[
			"{0C1D4CF2-5575-4786-834C-B0FC977E9714}_is1",
			"{0C1D4CF2-5575-4786-834C-B0FC977E9714}}_is1",
		];

		// Watchers refresh the cache when Free Download Manager is installed or removed; the TTL is a fallback.
		private const int CacheDurationMs = 60_000;
		private const int ChangeCoalesceDelayMs = 250;
		// MSIX registry write virtualization suppresses HKCU notifications, so the watcher also refreshes on a timeout.
		private const int FallbackRefreshIntervalMs = 3_000;

		private static readonly (RegistryHive Hive, RegistryView View)[] RegistryScopes =
		[
			(RegistryHive.CurrentUser, RegistryView.Registry64),
			(RegistryHive.LocalMachine, RegistryView.Registry64),
			(RegistryHive.LocalMachine, RegistryView.Registry32),
		];

		private static readonly (RegistryHive Hive, RegistryView View, string Path)[] RegistryWatchTargets =
		[
			(RegistryHive.CurrentUser, RegistryView.Registry64, ClassesRegistryPath),
			(RegistryHive.LocalMachine, RegistryView.Registry64, ClassesRegistryPath),
			(RegistryHive.LocalMachine, RegistryView.Registry32, ClassesRegistryPath),
			(RegistryHive.CurrentUser, RegistryView.Registry64, UninstallRegistryPath),
			(RegistryHive.LocalMachine, RegistryView.Registry64, UninstallRegistryPath),
			(RegistryHive.LocalMachine, RegistryView.Registry32, UninstallRegistryPath),
		];

		private static readonly object CacheLock = new();
		private static readonly object SubscriberLock = new();
		private static readonly object WatcherLock = new();
		private static readonly List<FileSystemWatcher> FileSystemWatchers = [];

		private static EventHandler? installedChanged;
		private static string? cachedExecutablePath;
		private static string? fileSystemWatcherSignature;
		private static long cacheTimestamp;
		private static bool hasCache;
		private static bool watcherStarted;

		/// <summary>
		/// Raised when Free Download Manager is installed or removed.
		/// </summary>
		public static event EventHandler? InstalledChanged
		{
			add
			{
				lock (SubscriberLock)
					installedChanged += value;

				EnsureWatcherStarted();
			}
			remove
			{
				lock (SubscriberLock)
					installedChanged -= value;
			}
		}

		/// <summary>
		/// Gets whether Free Download Manager is installed.
		/// </summary>
		public static bool IsInstalled
			=> GetExecutablePath() is not null;

		/// <summary>
		/// Gets the path to the Free Download Manager executable, or null if it is not installed.
		/// </summary>
		public static string? GetExecutablePath(bool refresh = false)
		{
			EnsureWatcherStarted();

			string? path;
			bool changed;
			lock (CacheLock)
				(path, changed) = UpdateCacheLocked(refresh);

			if (changed)
				RaiseInstalledChanged();

			return path;
		}

		/// <summary>
		/// Opens the Free Download Manager main window.
		/// </summary>
		/// <returns><c>true</c> if the process started; otherwise, <c>false</c>.</returns>
		public static bool TryOpenMainWindow()
			=> TryStart([]);

		/// <summary>
		/// Sends links or torrent files to Free Download Manager.
		/// </summary>
		/// <returns><c>true</c> if the process started; otherwise, <c>false</c>.</returns>
		public static bool TryOpen(IReadOnlyList<string> targets)
			=> targets.Any(static target => !string.IsNullOrWhiteSpace(target)) && TryStart(targets);

		/// <summary>
		/// Adds a magnet link without showing the Free Download Manager add dialog.
		/// </summary>
		public static bool TryOpenMagnet(string magnetUri)
			=> !string.IsNullOrWhiteSpace(magnetUri) && TryStart(["--silent", magnetUri.Trim()]);

		private static bool TryStart(IReadOnlyList<string> targets)
		{
			var executablePath = GetExecutablePath(refresh: true);
			if (executablePath is null)
				return false;

			try
			{
				var startInfo = new ProcessStartInfo
				{
					FileName = executablePath,
					WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty,
					UseShellExecute = false,
				};

				foreach (var target in targets)
				{
					if (!string.IsNullOrWhiteSpace(target))
						startInfo.ArgumentList.Add(target);
				}

				using var process = Process.Start(startInfo);

				return process is not null;
			}
			catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
			{
				App.Logger.LogWarning(ex, "Failed to start Free Download Manager");

				return false;
			}
		}

		private static (string? Path, bool InstalledChanged) UpdateCacheLocked(bool refresh)
		{
			var now = Environment.TickCount64;
			if (!refresh && hasCache && now - cacheTimestamp < CacheDurationMs)
				return (cachedExecutablePath, false);

			var path = FindExecutablePath();
			var isInstalled = path is not null;
			var changed = hasCache && (cachedExecutablePath is not null) != isInstalled;

			cachedExecutablePath = path;
			cacheTimestamp = now;
			hasCache = true;

			return (path, changed);
		}

		private static void RefreshFromWatcher()
		{
			bool changed;
			lock (CacheLock)
				changed = UpdateCacheLocked(refresh: true).InstalledChanged;

			if (changed)
				RaiseInstalledChanged();
		}

		private static void RaiseInstalledChanged()
		{
			EventHandler? handler;
			lock (SubscriberLock)
				handler = installedChanged;

			handler?.Invoke(null, EventArgs.Empty);
		}

		private static void EnsureWatcherStarted()
		{
			lock (WatcherLock)
			{
				if (watcherStarted)
					return;

				watcherStarted = true;
			}

			var thread = new Thread(WatchForInstallationChanges)
			{
				IsBackground = true,
				Name = "Free Download Manager watcher",
			};

			try
			{
				thread.Start();
			}
			catch (Exception ex)
			{
				lock (WatcherLock)
					watcherStarted = false;

				App.Logger?.LogWarning(ex, "Failed to start Free Download Manager watcher");
			}
		}

		private static void WatchForInstallationChanges()
		{
			var registryWatchers = new List<RegistryWatcher>();

			try
			{
				foreach (var (hive, view, path) in RegistryWatchTargets)
				{
					try
					{
						using var baseKey = RegistryKey.OpenBaseKey(hive, view);
						var key = baseKey.OpenSubKey(path);
						if (key is null)
							continue;

						var watcher = new RegistryWatcher(key);
						if (watcher.Arm())
							registryWatchers.Add(watcher);
						else
							watcher.Dispose();
					}
					catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
					{
						App.Logger?.LogDebug(ex, "Failed to watch Free Download Manager registry key {Path}", path);
					}
				}

				using var fileSystemChangeSignal = new AutoResetEvent(false);
				var waitHandles = new WaitHandle[registryWatchers.Count + 1];
				for (int i = 0; i < registryWatchers.Count; i++)
					waitHandles[i] = registryWatchers[i].Signal;
				waitHandles[registryWatchers.Count] = fileSystemChangeSignal;

				UpdateFileSystemWatchers(fileSystemChangeSignal);
				RefreshFromWatcher();

				while (true)
				{
					var signaledIndex = WaitHandle.WaitAny(waitHandles, FallbackRefreshIntervalMs);
					if (signaledIndex != WaitHandle.WaitTimeout)
					{
						if (signaledIndex < registryWatchers.Count)
							RearmRegistryWatcher(registryWatchers[signaledIndex], signaledIndex);

						Thread.Sleep(ChangeCoalesceDelayMs);

						while (true)
						{
							var pendingIndex = WaitHandle.WaitAny(waitHandles, 0);
							if (pendingIndex == WaitHandle.WaitTimeout)
								break;

							if (pendingIndex < registryWatchers.Count)
								RearmRegistryWatcher(registryWatchers[pendingIndex], pendingIndex);
						}

						UpdateFileSystemWatchers(fileSystemChangeSignal);
					}

					RefreshFromWatcher();
				}
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Free Download Manager watcher stopped");
			}
			finally
			{
				foreach (var watcher in registryWatchers)
				{
					try
					{
						watcher.Dispose();
					}
					catch (Exception ex)
					{
						App.Logger?.LogDebug(ex, "Failed to dispose Free Download Manager registry watcher");
					}
				}

				DisposeFileSystemWatchers();
			}
		}

		private static void RearmRegistryWatcher(RegistryWatcher watcher, int index)
		{
			if (!watcher.Arm())
				App.Logger?.LogWarning("Failed to re-arm Free Download Manager registry watcher {Index}", index);
		}

		private static void UpdateFileSystemWatchers(AutoResetEvent changeSignal)
		{
			var specs = GetFileSystemWatchSpecs();
			var signature = string.Join("|", specs.Select(spec => $"{spec.Directory}>{spec.Filter}"));
			if (signature == fileSystemWatcherSignature)
				return;

			DisposeFileSystemWatchers();
			fileSystemWatcherSignature = signature;

			foreach (var (directory, filter) in specs)
			{
				FileSystemWatcher? watcher = null;
				try
				{
					watcher = new FileSystemWatcher(directory, filter)
					{
						IncludeSubdirectories = false,
						NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
					};
					watcher.Created += (_, _) => SignalFileSystemChange(changeSignal);
					watcher.Deleted += (_, _) => SignalFileSystemChange(changeSignal);
					watcher.Renamed += (_, _) => SignalFileSystemChange(changeSignal);
					watcher.Error += (_, _) => SignalFileSystemChange(changeSignal);
					watcher.EnableRaisingEvents = true;
					FileSystemWatchers.Add(watcher);
				}
				catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SecurityException or PlatformNotSupportedException)
				{
					watcher?.Dispose();
					App.Logger?.LogDebug(ex, "Failed to watch Free Download Manager install path");
				}
			}
		}

		private static List<(string Directory, string Filter)> GetFileSystemWatchSpecs()
		{
			var specs = new List<(string Directory, string Filter)>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var executablePath in GetKnownPathCandidates())
			{
				try
				{
					var targetDirectory = Path.GetDirectoryName(executablePath);
					if (string.IsNullOrEmpty(targetDirectory))
						continue;

					var watchDirectory = targetDirectory;
					var filter = ExecutableName;

					if (!Directory.Exists(targetDirectory))
					{
						var current = targetDirectory;
						var missingSegment = string.Empty;
						while (!Directory.Exists(current))
						{
							var parent = Path.GetDirectoryName(current);
							if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
							{
								current = null;
								break;
							}

							missingSegment = Path.GetFileName(current);
							current = parent;
						}

						if (string.IsNullOrEmpty(current) || string.IsNullOrEmpty(missingSegment))
							continue;

						watchDirectory = current;
						filter = missingSegment;
					}

					if (seen.Add(Path.Combine(watchDirectory, filter)))
						specs.Add((watchDirectory, filter));
				}
				catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
				{
					// Invalid or inaccessible paths are skipped; cache expiry remains a fallback.
				}
			}

			return specs;
		}

		private static void DisposeFileSystemWatchers()
		{
			foreach (var watcher in FileSystemWatchers)
			{
				try
				{
					watcher.EnableRaisingEvents = false;
					watcher.Dispose();
				}
				catch (Exception ex)
				{
					App.Logger?.LogDebug(ex, "Failed to dispose Free Download Manager file watcher");
				}
			}

			FileSystemWatchers.Clear();
		}

		private static void SignalFileSystemChange(AutoResetEvent changeSignal)
		{
			try
			{
				changeSignal.Set();
			}
			catch (ObjectDisposedException)
			{
			}
		}

		private static string? FindExecutablePath()
		{
			foreach (var candidate in GetKnownPathCandidates())
			{
				if (IsValidExecutable(candidate))
					return candidate;
			}

			foreach (var candidate in GetRegistryCandidates())
			{
				if (IsValidExecutable(candidate))
					return candidate;
			}

			return null;
		}

		private static IEnumerable<string> GetKnownPathCandidates()
		{
			yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ProductName, ExecutableName);
			yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), ProductName, ExecutableName);
			yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", ProductName, ExecutableName);
			yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", ExecutableName);
		}

		private static IEnumerable<string> GetRegistryCandidates()
		{
			foreach (var (hive, view) in RegistryScopes)
			{
				if (GetProtocolExecutable(hive, view) is { Length: > 0 } protocolExecutable)
					yield return protocolExecutable;
			}

			foreach (var (hive, view) in RegistryScopes)
			{
				foreach (var candidate in GetUninstallCandidates(hive, view))
					yield return candidate;
			}
		}

		private static string? GetProtocolExecutable(RegistryHive hive, RegistryView view)
		{
			try
			{
				using var baseKey = RegistryKey.OpenBaseKey(hive, view);
				using var commandKey = baseKey.OpenSubKey(ProtocolCommandRegistryPath);

				return commandKey?.GetValue(string.Empty) is string command
					? GetExecutableFromCommandLine(command)
					: null;
			}
			catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
			{
				return null;
			}
		}

		private static List<string> GetUninstallCandidates(RegistryHive hive, RegistryView view)
		{
			var candidates = new List<string>();

			try
			{
				using var baseKey = RegistryKey.OpenBaseKey(hive, view);
				foreach (var productKeyName in UninstallProductKeys)
				{
					try
					{
						using var productKey = baseKey.OpenSubKey($@"{UninstallRegistryPath}\{productKeyName}");
						AddUninstallEntryCandidates(productKey, candidates);
					}
					catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
					{
					}
				}
			}
			catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
			{
			}

			return candidates;
		}

		private static void AddUninstallEntryCandidates(RegistryKey? key, List<string> candidates)
		{
			if (key is null)
				return;

			if (key.GetValue("InstallLocation") is string installLocation)
				AddCandidate(candidates, TryCombine(installLocation, ExecutableName));

			if (key.GetValue("DisplayIcon") is string displayIcon)
			{
				var iconPath = displayIcon.Trim();
				var commaIndex = iconPath.LastIndexOf(',');
				if (commaIndex > 0)
					iconPath = iconPath[..commaIndex];

				AddCandidate(candidates, iconPath);
			}

			if (key.GetValue("UninstallString") is string uninstallCommand)
			{
				if (GetDirectoryFromCommandLine(uninstallCommand) is { } directory)
					AddCandidate(candidates, TryCombine(directory, ExecutableName));
			}
		}

		private static void AddCandidate(List<string> candidates, string? candidate)
		{
			var path = candidate?.Trim().Trim('"');
			if (!string.IsNullOrEmpty(path))
				candidates.Add(path);
		}

		private static string? TryCombine(string directory, string fileName)
		{
			try
			{
				var trimmedDirectory = directory.Trim().Trim('"');
				return Path.IsPathFullyQualified(trimmedDirectory)
					? Path.Combine(trimmedDirectory, fileName)
					: null;
			}
			catch (ArgumentException)
			{
				return null;
			}
		}

		private static string? GetExecutableFromCommandLine(string commandLine)
		{
			var trimmed = commandLine.Trim();
			if (trimmed.Length is 0)
				return null;

			if (trimmed[0] is '"')
			{
				var closingQuote = trimmed.IndexOf('"', 1);
				return closingQuote > 1 ? trimmed[1..closingQuote] : null;
			}

			var exeIndex = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
			return exeIndex > 0 ? trimmed[..(exeIndex + 4)] : null;
		}

		private static string? GetDirectoryFromCommandLine(string commandLine)
		{
			var executablePath = GetExecutableFromCommandLine(commandLine);
			if (string.IsNullOrEmpty(executablePath))
				return null;

			try
			{
				return Path.GetDirectoryName(executablePath);
			}
			catch (ArgumentException)
			{
				return null;
			}
		}

		private static bool IsValidExecutable(string? candidate)
		{
			if (string.IsNullOrWhiteSpace(candidate))
				return false;

			try
			{
				var path = candidate.Trim().Trim('"');
				return string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase)
					&& File.Exists(path);
			}
			catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
			{
				return false;
			}
		}

		private sealed partial class RegistryWatcher(RegistryKey key) : IDisposable
		{
			public AutoResetEvent Signal { get; } = new(false);

			public bool Arm()
			{
				try
				{
					return PInvoke.RegNotifyChangeKeyValue(
						new HKEY(key.Handle.DangerousGetHandle()),
						false,
						REG_NOTIFY_FILTER.REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_FILTER.REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_FILTER.REG_NOTIFY_THREAD_AGNOSTIC,
						new HANDLE(Signal.SafeWaitHandle.DangerousGetHandle()),
						true) == WIN32_ERROR.ERROR_SUCCESS;
				}
				catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException or ObjectDisposedException)
				{
					return false;
				}
			}

			public void Dispose()
			{
				try
				{
					Signal.Dispose();
				}
				finally
				{
					key.Dispose();
				}
			}
		}
	}
}
