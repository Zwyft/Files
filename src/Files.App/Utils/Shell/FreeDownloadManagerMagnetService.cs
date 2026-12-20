// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.App.Helpers;
using Files.App.ViewModels;
using Files.App.Views;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.IO;
using Windows.Storage;

namespace Files.App.Utils.Shell
{
	/// <summary>
	/// Handles magnet links that are opened through Files Dev.
	/// </summary>
	internal static class FreeDownloadManagerMagnetService
	{
		private const string PendingRestoreKey = "FdmMagnetPendingRestore";
		private const string OriginalFixedPathKey = "FdmMagnetOriginalFixedPath";
		private static readonly object RestoreLock = new();
		private static Timer? restoreTimer;
		private static readonly SemaphoreSlim DialogGate = new(1, 1);

		/// <summary>
		/// Finds a magnet URI in a command-line argument string.
		/// </summary>
		public static string? TryGetMagnetUriFromArguments(string? arguments)
		{
			if (string.IsNullOrWhiteSpace(arguments))
				return null;

			foreach (var part in CommandLineParser.SplitArguments(arguments, true))
			{
				var candidate = part.Trim().Trim('"');
				if (candidate.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
					return candidate;
			}

			return null;
		}

		/// <summary>
		/// Restores a temporary download folder after Free Download Manager exits.
		/// </summary>
		public static void EnsureRestoreWatcher()
		{
			lock (RestoreLock)
			{
				if (!HasPendingRestore())
				{
					restoreTimer?.Dispose();
					restoreTimer = null;
					return;
				}

				if (!FreeDownloadManagerSettingsService.IsRunning())
				{
					if (RestorePendingLocked())
					{
						restoreTimer?.Dispose();
						restoreTimer = null;
					}
					else
					{
						restoreTimer ??= new Timer(_ => CheckPendingRestore(), null, 2000, 2000);
					}
					return;
				}

				restoreTimer ??= new Timer(_ => CheckPendingRestore(), null, 2000, 2000);
			}
		}

		/// <summary>
		/// Handles a magnet link: uses the configured folder, or asks where to save it.
		/// </summary>
		public static async Task HandleMagnetAsync(string magnetUri)
		{
			if (string.IsNullOrWhiteSpace(magnetUri) || !magnetUri.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
				return;

			App.Logger?.LogInformation("FDM magnet request received");
			EnsureRestoreWatcher();

			if (!FreeDownloadManagerHelper.IsInstalled)
			{
				await ShowMessageAsync(Strings.FdmSettingsNotInstalledTitle.GetLocalizedResource(), Strings.FdmMagnetNotInstalledMessage.GetLocalizedResource());
				return;
			}

			var hasPendingRestore = HasPendingRestore();
			var loadResult = FreeDownloadManagerSettingsService.Load();
			var fixedFolder = !hasPendingRestore
				&& loadResult.Status is FreeDownloadManagerSettingsLoadStatus.Success
				&& loadResult.Settings is { UseFixedDownloadFolder: true, FixedDownloadFolder: { Length: > 0 } folder }
					? folder
					: null;

			App.Logger?.LogInformation("FDM magnet state: status={Status}, fixedFolder={Folder}, pendingRestore={Pending}, running={Running}", loadResult.Status, fixedFolder ?? string.Empty, hasPendingRestore, FreeDownloadManagerSettingsService.IsRunning());

			if (!string.IsNullOrWhiteSpace(fixedFolder) && Directory.Exists(fixedFolder))
			{
				if (!FreeDownloadManagerHelper.TryOpenMagnet(magnetUri))
					await ShowMessageAsync(Strings.FdmMagnetLaunchFailedTitle.GetLocalizedResource(), Strings.FdmMagnetLaunchFailedMessage.GetLocalizedResource());

				return;
			}

			var initialFolder = !string.IsNullOrWhiteSpace(fixedFolder) && Directory.Exists(fixedFolder)
				? fixedFolder
				: FreeDownloadManagerSettingsService.GetAutomaticDownloadFolder();

			await ShowSaveDialogAsync(magnetUri, initialFolder);
		}

		private static async Task ShowSaveDialogAsync(string magnetUri, string initialFolder)
		{
			// The embedded FDM window is a native child window above the XAML surface, so select a regular tab first.
			await EnsureSaveDialogVisibleAsync();

			var xamlRoot = GetXamlRoot();
			if (xamlRoot is null)
				return;

			var folderLabel = Strings.FdmMagnetFolderLabel.GetLocalizedResource();
			var folderBox = new TextBox
			{
				Text = initialFolder,
				PlaceholderText = Strings.FdmSettingsFixedFolderPlaceholder.GetLocalizedResource(),
				HorizontalAlignment = HorizontalAlignment.Stretch,
			};
			AutomationProperties.SetName(folderBox, folderLabel);

			var browseButton = new Button
			{
				Content = Strings.FdmSettingsBrowse.GetLocalizedResource(),
				Margin = new Thickness(8, 0, 0, 0),
			};

			var folderRow = new Grid();
			folderRow.ColumnDefinitions.Add(new ColumnDefinition());
			folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			Grid.SetColumn(browseButton, 1);
			folderRow.Children.Add(folderBox);
			folderRow.Children.Add(browseButton);

			var rememberBox = new CheckBox
			{
				Content = Strings.FdmMagnetRememberFolder.GetLocalizedResource(),
				IsChecked = false,
			};

			var validationText = new TextBlock
			{
				Text = Strings.FdmMagnetInvalidFolder.GetLocalizedResource(),
				TextWrapping = TextWrapping.Wrap,
				Visibility = Visibility.Collapsed,
			};
			AutomationProperties.SetLiveSetting(validationText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

			var runningText = new TextBlock
			{
				Text = Strings.FdmMagnetFdmRunning.GetLocalizedResource(),
				TextWrapping = TextWrapping.Wrap,
				Visibility = Visibility.Collapsed,
			};

			var panel = new StackPanel
			{
				Spacing = 8,
				Width = 420,
			};
			panel.Children.Add(new TextBlock
			{
				Text = Strings.FdmMagnetDialogDescription.GetLocalizedResource(),
				TextWrapping = TextWrapping.Wrap,
			});
			panel.Children.Add(new TextBlock
			{
				Text = folderLabel,
			});
			panel.Children.Add(folderRow);
			panel.Children.Add(rememberBox);
			panel.Children.Add(validationText);
			panel.Children.Add(runningText);

			var dialog = new ContentDialog
			{
				XamlRoot = xamlRoot,
				Title = Strings.FdmMagnetDialogTitle.GetLocalizedResource(),
				Content = panel,
				PrimaryButtonText = Strings.FdmMagnetUseFolder.GetLocalizedResource(),
				CloseButtonText = Strings.Cancel.GetLocalizedResource(),
				DefaultButton = ContentDialogButton.Primary,
			};

			void UpdateState()
			{
				var running = FreeDownloadManagerSettingsService.IsRunning();
				var chosen = NormalizeFolder(folderBox.Text, out var isValid);
				var sameAsRunning = false;

				if (running && isValid)
				{
					var effectiveFolder = GetStoredFdmFolder(out var hasInvalidFixedFolder);
					sameAsRunning = !hasInvalidFixedFolder && string.Equals(chosen, effectiveFolder, StringComparison.OrdinalIgnoreCase);
				}

				validationText.Visibility = isValid ? Visibility.Collapsed : Visibility.Visible;
				runningText.Visibility = running && !sameAsRunning ? Visibility.Visible : Visibility.Collapsed;
				dialog.IsPrimaryButtonEnabled = isValid;
			}

			browseButton.Click += (_, _) =>
			{
				var dialogService = Ioc.Default.GetRequiredService<ICommonDialogService>();
				if (dialogService.Open_FileOpenDialog(MainWindow.Instance.WindowHandle, true, [], Environment.SpecialFolder.Desktop, out var folderPath) && !string.IsNullOrWhiteSpace(folderPath))
					folderBox.Text = folderPath;
			};
			folderBox.TextChanged += (_, _) => UpdateState();

			UpdateState();

			var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
			timer.Tick += (_, _) => UpdateState();

			App.Logger?.LogInformation("FDM magnet dialog opening: initialFolder={Folder}, running={Running}", initialFolder, FreeDownloadManagerSettingsService.IsRunning());

			await DialogGate.WaitAsync();
			ContentDialogResult result;
			try
			{
				timer.Start();
				result = await dialog.ShowAsync();
			}
			finally
			{
				timer.Stop();
				DialogGate.Release();
			}

			if (result is not ContentDialogResult.Primary)
			{
				App.Logger?.LogInformation("FDM magnet dialog closed without saving");
				return;
			}

			var chosenFolder = NormalizeFolder(folderBox.Text, out var valid);
			App.Logger?.LogInformation("FDM magnet dialog accepted: folder={Folder}, valid={Valid}, remember={Remember}, running={Running}", chosenFolder, valid, rememberBox.IsChecked is true, FreeDownloadManagerSettingsService.IsRunning());
			if (!valid)
				return;

			var isRunning = FreeDownloadManagerSettingsService.IsRunning();
			var remember = rememberBox.IsChecked is true;
			var hadPendingRestore = TryGetPendingRestoreOriginal(out var pendingOriginalPath);
			var originalPath = hadPendingRestore ? pendingOriginalPath : FreeDownloadManagerSettingsService.ReadRawFixedDownloadPath();
			var normalizedOriginal = NormalizeFolder(originalPath, out _);
			var currentStoredFolder = GetStoredFdmFolder(out var hasInvalidFixedFolder);
			var needsFolderChange = hasInvalidFixedFolder || !string.Equals(chosenFolder, currentStoredFolder, StringComparison.OrdinalIgnoreCase);
			var stoppedFdm = false;
			string? temporaryOriginal = null;

			if (remember)
			{
				if (!string.Equals(normalizedOriginal, chosenFolder, StringComparison.OrdinalIgnoreCase) || needsFolderChange)
				{
					if (isRunning)
					{
						if (!TryStopRunningFdm())
						{
							await ShowMessageAsync(Strings.FdmMagnetFolderSaveFailedTitle.GetLocalizedResource(), Strings.FdmMagnetFolderSaveFailedMessage.GetLocalizedResource());
							return;
						}
						stoppedFdm = true;
					}

					if (!FreeDownloadManagerSettingsService.TrySetFixedDownloadFolderRaw(chosenFolder))
					{
						if (stoppedFdm)
							FreeDownloadManagerHelper.TryOpenMainWindow();
						await ShowMessageAsync(Strings.FdmMagnetFolderSaveFailedTitle.GetLocalizedResource(), Strings.FdmMagnetFolderSaveFailedMessage.GetLocalizedResource());
						return;
					}

					ClearPendingRestore();
				}
			}
			else if (needsFolderChange)
			{
				temporaryOriginal = originalPath;
				SavePendingRestore(temporaryOriginal);

				if (isRunning)
				{
					if (!TryStopRunningFdm())
					{
						if (!hadPendingRestore)
							ClearPendingRestore();
						await ShowMessageAsync(Strings.FdmMagnetFolderSaveFailedTitle.GetLocalizedResource(), Strings.FdmMagnetFolderSaveFailedMessage.GetLocalizedResource());
						return;
					}
					stoppedFdm = true;
				}

				if (!FreeDownloadManagerSettingsService.TrySetFixedDownloadFolderRaw(chosenFolder))
				{
					if (!hadPendingRestore)
						ClearPendingRestore();
					if (stoppedFdm)
						FreeDownloadManagerHelper.TryOpenMainWindow();
					await ShowMessageAsync(Strings.FdmMagnetFolderSaveFailedTitle.GetLocalizedResource(), Strings.FdmMagnetFolderSaveFailedMessage.GetLocalizedResource());
					return;
				}
			}

			if (!FreeDownloadManagerHelper.TryOpenMagnet(magnetUri))
			{
				if (temporaryOriginal is not null)
				{
					if (FreeDownloadManagerSettingsService.TrySetFixedDownloadFolderRaw(temporaryOriginal))
						ClearPendingRestore();
					else
						EnsureRestoreWatcher();
				}
				if (stoppedFdm)
					FreeDownloadManagerHelper.TryOpenMainWindow();

				await ShowMessageAsync(Strings.FdmMagnetLaunchFailedTitle.GetLocalizedResource(), Strings.FdmMagnetLaunchFailedMessage.GetLocalizedResource());
				return;
			}

			App.Logger?.LogInformation("FDM magnet passed to FDM: temporaryRestore={Temporary}, originalFolder={Original}, stoppedFdm={Stopped}", temporaryOriginal is not null, temporaryOriginal ?? string.Empty, stoppedFdm);

			if (temporaryOriginal is not null)
			{
				await Task.Delay(1200);
				EnsureRestoreWatcher();
			}
		}

		private static bool TryStopRunningFdm()
		{
			try
			{
				var processes = Process.GetProcessesByName("fdm");
				try
				{
					foreach (var process in processes)
					{
						try
						{
							process.Kill(entireProcessTree: true);
						}
						catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
						{
						}
					}
				}
				finally
				{
					foreach (var process in processes)
						process.Dispose();
				}

				for (var i = 0; i < 50; i++)
				{
					if (!FreeDownloadManagerSettingsService.IsRunning())
						return true;
					Thread.Sleep(100);
				}
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Failed to stop Free Download Manager");
			}

			return !FreeDownloadManagerSettingsService.IsRunning();
		}

		private static async Task EnsureSaveDialogVisibleAsync()
		{
			var tabs = MainPageViewModel.AppInstances;
			var selectedIndex = App.AppModel.TabStripSelectedIndex;
			if (selectedIndex >= 0 && selectedIndex < tabs.Count && tabs[selectedIndex].ContentFrame?.Content is not FreeDownloadManagerTabPage)
				return;

			for (var i = 0; i < tabs.Count; i++)
			{
				if (tabs[i].ContentFrame?.Content is FreeDownloadManagerTabPage)
					continue;

				App.AppModel.TabStripSelectedIndex = i;
				await Task.Delay(150);
				return;
			}

			await NavigationHelpers.AddNewTabByPathAsync(typeof(ShellPanesPage), "Home", true);
			await Task.Delay(200);
		}

		private static string GetStoredFdmFolder(out bool hasInvalidFixedFolder)
		{
			var storedFixedFolder = FreeDownloadManagerSettingsService.ReadRawFixedDownloadPath();
			if (string.IsNullOrWhiteSpace(storedFixedFolder))
			{
				hasInvalidFixedFolder = false;
				return NormalizeFolder(FreeDownloadManagerSettingsService.GetAutomaticDownloadFolder(), out _);
			}

			var normalized = NormalizeFolder(storedFixedFolder, out var isValid);
			hasInvalidFixedFolder = !isValid;
			return normalized;
		}

		private static string NormalizeFolder(string? value, out bool isValid)
		{
			isValid = false;
			if (string.IsNullOrWhiteSpace(value))
				return string.Empty;

			string path;
			try
			{
				path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
				path = Path.GetFullPath(path);
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or System.Security.SecurityException)
			{
				return string.Empty;
			}

			path = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (path.EndsWith(':'))
				path += Path.DirectorySeparatorChar;

			isValid = Directory.Exists(path);
			return path;
		}

		private static async Task ShowMessageAsync(string title, string message)
		{
			var xamlRoot = GetXamlRoot();
			if (xamlRoot is null)
				return;

			try
			{
				var dialog = new ContentDialog
				{
					XamlRoot = xamlRoot,
					Title = title,
					Content = new TextBlock
					{
						Text = message,
						TextWrapping = TextWrapping.Wrap,
						Width = 380,
					},
					CloseButtonText = Strings.Close.GetLocalizedResource(),
				};

				await dialog.ShowAsync();
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Failed to show Free Download Manager magnet dialog");
			}
		}

		private static XamlRoot? GetXamlRoot()
			=> (MainWindow.Instance.Content as UIElement)?.XamlRoot;

		private static bool HasPendingRestore()
			=> TryGetPendingRestoreOriginal(out _);

		private static bool TryGetPendingRestoreOriginal(out string originalPath)
		{
			originalPath = string.Empty;
			var settings = ApplicationData.Current.LocalSettings.Values;
			if (!settings.TryGetValue(PendingRestoreKey, out var value) || value is not true)
				return false;

			originalPath = settings.TryGetValue(OriginalFixedPathKey, out var original) ? original as string ?? string.Empty : string.Empty;
			return true;
		}

		private static void SavePendingRestore(string originalPath)
		{
			var settings = ApplicationData.Current.LocalSettings.Values;
			settings[OriginalFixedPathKey] = originalPath ?? string.Empty;
			settings[PendingRestoreKey] = true;
		}

		private static void ClearPendingRestore()
		{
			var settings = ApplicationData.Current.LocalSettings.Values;
			settings.Remove(PendingRestoreKey);
			settings.Remove(OriginalFixedPathKey);
		}

		private static void CheckPendingRestore()
		{
			lock (RestoreLock)
			{
				if (!HasPendingRestore())
				{
					restoreTimer?.Dispose();
					restoreTimer = null;
					return;
				}

				if (FreeDownloadManagerSettingsService.IsRunning())
					return;

				if (RestorePendingLocked())
				{
					restoreTimer?.Dispose();
					restoreTimer = null;
				}
			}
		}

		private static bool RestorePendingLocked()
		{
			if (!TryGetPendingRestoreOriginal(out var originalPath))
				return true;

			if (!FreeDownloadManagerSettingsService.TrySetFixedDownloadFolderRaw(originalPath))
			{
				App.Logger?.LogWarning("Failed to restore the original Free Download Manager fixed folder; will retry");
				return false;
			}

			App.Logger?.LogInformation("FDM magnet restoring original fixed folder: {Folder}", originalPath);
			ClearPendingRestore();
			return true;
		}
	}
}
