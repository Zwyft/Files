// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using System.IO;

namespace Files.App.ViewModels.Settings
{
	public sealed partial class FreeDownloadManagerViewModel : ObservableObject, IDisposable
	{
		private const int MaxSpeedLimitKbps = 1_048_576;
		private const int MaxConnectionLimit = 100_000;
		private const int MaxRatioLimit = 1_000;
		private const int MaxKeepDays = 3_650;
		private const int MaxQueryInfoDownloads = 7;

		private static readonly int[] SlowDownloadIntervalOptions = [30, 60, 180, 300, 600];

		private readonly ICommonDialogService CommonDialogService = Ioc.Default.GetRequiredService<ICommonDialogService>();

		private FreeDownloadManagerSettings baseline = new();
		private FreeDownloadManagerSettings edit = new();

		private DispatcherQueueTimer? statusTimer;
		private bool isInstalled;
		private bool hasDatabase;
		private bool isFdmRunning;
		private bool isSaving;
		private bool isStatusOpen;
		private InfoBarSeverity statusSeverity = InfoBarSeverity.Informational;
		private string statusTitle = string.Empty;
		private string statusMessage = string.Empty;

		public IRelayCommand ReloadCommand { get; }

		public IAsyncRelayCommand SaveChangesCommand { get; }

		public IRelayCommand BrowseFolderCommand { get; }

		public FreeDownloadManagerViewModel()
		{
			ReloadCommand = new RelayCommand(() => LoadFromFdm(refreshInstallState: true));
			SaveChangesCommand = new AsyncRelayCommand(SaveChangesAsync);
			BrowseFolderCommand = new RelayCommand(BrowseFolder);
		}

		internal void StartListening()
		{
			LoadFromFdm(refreshInstallState: true);

			if (statusTimer is null)
			{
				var dispatcherQueue = DispatcherQueue.GetForCurrentThread();
				if (dispatcherQueue is not null)
				{
					statusTimer = dispatcherQueue.CreateTimer();
					statusTimer.Interval = TimeSpan.FromSeconds(2);
					statusTimer.Tick += StatusTimer_Tick;
				}
			}

			statusTimer?.Start();
		}

		internal void StopListening() => statusTimer?.Stop();

		public void Dispose()
		{
			if (statusTimer is not null)
			{
				statusTimer.Tick -= StatusTimer_Tick;
				statusTimer.Stop();
				statusTimer = null;
			}
		}

		private void StatusTimer_Tick(DispatcherQueueTimer sender, object args)
		{
			try
			{
				var installed = FreeDownloadManagerHelper.IsInstalled;
				var running = FreeDownloadManagerSettingsService.IsRunning();

				if (installed != isInstalled || running != isFdmRunning)
					LoadFromFdm(refreshInstallState: installed != isInstalled);
			}
			catch (Exception ex)
			{
				App.Logger?.LogDebug(ex, "Failed to refresh Free Download Manager status");
			}
		}

		private void LoadFromFdm(bool refreshInstallState)
		{
			var isNowInstalled = FreeDownloadManagerHelper.GetExecutablePath(refresh: refreshInstallState) is not null;
			IsFdmRunning = FreeDownloadManagerSettingsService.IsRunning();

			if (!isNowInstalled)
			{
				IsInstalled = false;
				HasDatabase = false;
				baseline = new();
				edit = baseline;
				OnPropertyChanged(string.Empty);
				SetStatus(InfoBarSeverity.Warning, Strings.FdmSettingsNotInstalledTitle.GetLocalizedResource(), Strings.FdmSettingsNotInstalledMessage.GetLocalizedResource());
				return;
			}

			IsInstalled = true;

			var result = FreeDownloadManagerSettingsService.Load();
			switch (result.Status)
			{
				case FreeDownloadManagerSettingsLoadStatus.Success when result.Settings is not null:
					baseline = result.Settings;
					edit = baseline;
					HasDatabase = true;
					OnPropertyChanged(string.Empty);
					if (IsFdmRunning)
						SetStatus(InfoBarSeverity.Warning, Strings.FdmSettingsRunningTitle.GetLocalizedResource(), Strings.FdmSettingsRunningMessage.GetLocalizedResource());
					else
						ClearStatus();
					break;

				case FreeDownloadManagerSettingsLoadStatus.DatabaseMissing:
					baseline = new();
					edit = baseline;
					HasDatabase = false;
					OnPropertyChanged(string.Empty);
					SetStatus(InfoBarSeverity.Warning, Strings.FdmSettingsDatabaseMissingTitle.GetLocalizedResource(), Strings.FdmSettingsDatabaseMissingMessage.GetLocalizedResource());
					break;

				default:
					baseline = new();
					edit = baseline;
					HasDatabase = false;
					OnPropertyChanged(string.Empty);
					SetStatus(InfoBarSeverity.Error, Strings.FdmSettingsLoadFailedTitle.GetLocalizedResource(), Strings.FdmSettingsLoadFailedMessage.GetLocalizedResource());
					break;
			}
		}

		private async Task SaveChangesAsync()
		{
			if (!CanSave)
				return;

			var folderPath = edit.FixedDownloadFolder.Trim().Trim('"');
			var settingsToSave = edit with
			{
				FixedDownloadFolder = edit.UseFixedDownloadFolder ? folderPath : string.Empty,
			};

			IsSaving = true;
			FreeDownloadManagerSettingsSaveStatus result;
			try
			{
				result = await Task.Run(() => FreeDownloadManagerSettingsService.Save(settingsToSave));
			}
			finally
			{
				IsSaving = false;
			}

			switch (result)
			{
				case FreeDownloadManagerSettingsSaveStatus.Success:
					baseline = settingsToSave;
					edit = baseline;
					OnPropertyChanged(string.Empty);
					SetStatus(InfoBarSeverity.Success, Strings.FdmSettingsSavedTitle.GetLocalizedResource(), Strings.FdmSettingsSavedMessage.GetLocalizedResource());
					break;

				case FreeDownloadManagerSettingsSaveStatus.Running:
					IsFdmRunning = true;
					SetStatus(InfoBarSeverity.Warning, Strings.FdmSettingsRunningTitle.GetLocalizedResource(), Strings.FdmSettingsRunningMessage.GetLocalizedResource());
					break;

				case FreeDownloadManagerSettingsSaveStatus.NotInstalled:
					LoadFromFdm(refreshInstallState: true);
					break;

				case FreeDownloadManagerSettingsSaveStatus.DatabaseMissing:
					HasDatabase = false;
					SetStatus(InfoBarSeverity.Warning, Strings.FdmSettingsDatabaseMissingTitle.GetLocalizedResource(), Strings.FdmSettingsDatabaseMissingMessage.GetLocalizedResource());
					break;

				default:
					SetStatus(InfoBarSeverity.Error, Strings.FdmSettingsSaveFailedTitle.GetLocalizedResource(), Strings.FdmSettingsSaveFailedMessage.GetLocalizedResource());
					break;
			}

			OnPropertyChanged(nameof(CanSave));
		}

		private void BrowseFolder()
		{
			if (!CanEdit || !IsFixedFolder)
				return;

			if (CommonDialogService.Open_FileOpenDialog(MainWindow.Instance.WindowHandle, true, [], Environment.SpecialFolder.Desktop, out var folderPath))
				FixedDownloadFolder = folderPath;
		}

		public bool IsInstalled
		{
			get => isInstalled;
			private set
			{
				if (SetProperty(ref isInstalled, value))
					NotifyStateChanged();
			}
		}

		public bool HasDatabase
		{
			get => hasDatabase;
			private set
			{
				if (SetProperty(ref hasDatabase, value))
					NotifyStateChanged();
			}
		}

		public bool IsFdmRunning
		{
			get => isFdmRunning;
			private set
			{
				if (SetProperty(ref isFdmRunning, value))
					NotifyStateChanged();
			}
		}

		public bool IsSaving
		{
			get => isSaving;
			private set
			{
				if (SetProperty(ref isSaving, value))
					NotifyStateChanged();
			}
		}

		public bool HasSettings => IsInstalled && HasDatabase;

		public bool CanEdit => IsInstalled && HasDatabase && !IsFdmRunning && !IsSaving;

		public bool CanReload => !IsSaving;

		public bool CanSave => CanEdit && HasUnsavedChanges && IsFixedFolderValid;

		public bool IsStatusOpen
		{
			get => isStatusOpen;
			private set => SetProperty(ref isStatusOpen, value);
		}

		public InfoBarSeverity StatusSeverity
		{
			get => statusSeverity;
			private set => SetProperty(ref statusSeverity, value);
		}

		public string StatusTitle
		{
			get => statusTitle;
			private set => SetProperty(ref statusTitle, value);
		}

		public string StatusMessage
		{
			get => statusMessage;
			private set => SetProperty(ref statusMessage, value);
		}

		public string CurrentDownloadFolder
		{
			get
			{
				if (baseline.UseFixedDownloadFolder && !string.IsNullOrWhiteSpace(baseline.FixedDownloadFolder))
					return baseline.FixedDownloadFolder;

				return FreeDownloadManagerSettingsService.GetAutomaticDownloadFolder();
			}
		}

		public int SelectedFolderModeIndex
		{
			get => edit.UseFixedDownloadFolder ? 1 : 0;
			set
			{
				var useFixed = value == 1;
				if (useFixed == edit.UseFixedDownloadFolder)
					return;

				if (useFixed && string.IsNullOrWhiteSpace(edit.FixedDownloadFolder))
					edit = edit with { UseFixedDownloadFolder = true, FixedDownloadFolder = FreeDownloadManagerSettingsService.GetAutomaticDownloadFolder() };
				else
					edit = edit with { UseFixedDownloadFolder = useFixed };

				OnPropertyChanged();
				OnPropertyChanged(nameof(FixedDownloadFolder));
				NotifyFolderChanged();
				NotifyEditChanged();
			}
		}

		public bool IsFixedFolder => edit.UseFixedDownloadFolder;

		public bool IsAutomaticFolder => !edit.UseFixedDownloadFolder;

		public string FixedDownloadFolder
		{
			get => edit.FixedDownloadFolder;
			set
			{
				value ??= string.Empty;
				if (value == edit.FixedDownloadFolder)
					return;

				edit = edit with { FixedDownloadFolder = value };
				OnPropertyChanged();
				NotifyFolderChanged();
				NotifyEditChanged();
			}
		}

		public string FixedFolderError => GetFixedFolderError();

		public bool HasFixedFolderError => FixedFolderError.Length > 0;

		public bool IsFixedFolderValid => !HasFixedFolderError;

		public bool SuggestFoldersByFileType
		{
			get => edit.SuggestFoldersByFileType;
			set
			{
				if (value == edit.SuggestFoldersByFileType)
					return;

				edit = edit with { SuggestFoldersByFileType = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool SuggestFoldersBySourceUrl
		{
			get => edit.SuggestFoldersBySourceUrl;
			set
			{
				if (value == edit.SuggestFoldersBySourceUrl)
					return;

				edit = edit with { SuggestFoldersBySourceUrl = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool AutoRemoveDeletedFiles
		{
			get => edit.AutoRemoveDeletedFiles;
			set
			{
				if (value == edit.AutoRemoveDeletedFiles)
					return;

				edit = edit with { AutoRemoveDeletedFiles = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool AutoRemoveCompletedDownloads
		{
			get => edit.AutoRemoveCompletedDownloads;
			set
			{
				if (value == edit.AutoRemoveCompletedDownloads)
					return;

				edit = edit with { AutoRemoveCompletedDownloads = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double RemoveCompletedAfterDays
		{
			get => edit.AutoRemoveCompletedAfterDays;
			set
			{
				var days = NormalizeNumber(value, edit.AutoRemoveCompletedAfterDays, 0, MaxKeepDays);
				if (days == edit.AutoRemoveCompletedAfterDays)
					return;

				edit = edit with { AutoRemoveCompletedAfterDays = days };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool AutomaticallyRetryFailedDownloads
		{
			get => edit.AutomaticallyRetryFailedDownloads;
			set
			{
				if (value == edit.AutomaticallyRetryFailedDownloads)
					return;

				edit = edit with { AutomaticallyRetryFailedDownloads = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool DoNotDownloadWebPages
		{
			get => edit.DoNotDownloadWebPages;
			set
			{
				if (value == edit.DoNotDownloadWebPages)
					return;

				edit = edit with { DoNotDownloadWebPages = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool UseServerTimeForFileCreation
		{
			get => edit.UseServerTimeForFileCreation;
			set
			{
				if (value == edit.UseServerTimeForFileCreation)
					return;

				edit = edit with { UseServerTimeForFileCreation = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool MarkDownloadedFiles
		{
			get => edit.MarkDownloadedFiles;
			set
			{
				if (value == edit.MarkDownloadedFiles)
					return;

				edit = edit with { MarkDownloadedFiles = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool CheckUpdatesAutomatically
		{
			get => edit.CheckUpdatesAutomatically;
			set
			{
				if (value == edit.CheckUpdatesAutomatically)
					return;

				edit = edit with { CheckUpdatesAutomatically = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool InstallUpdatesAutomatically
		{
			get => edit.InstallUpdatesAutomatically;
			set
			{
				if (value == edit.InstallUpdatesAutomatically)
					return;

				edit = edit with { InstallUpdatesAutomatically = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public int SelectedTrafficModeIndex
		{
			get => (int)edit.ActiveTrafficMode;
			set
			{
				if (value is < (int)FreeDownloadManagerTrafficMode.Low or > (int)FreeDownloadManagerTrafficMode.High
					|| value == (int)edit.ActiveTrafficMode)
				{
					return;
				}

				edit = edit with { ActiveTrafficMode = (FreeDownloadManagerTrafficMode)value };
				OnPropertyChanged();
				OnPropertyChanged(nameof(IsSpeedLimitEditable));
				NotifyTrafficFieldsChanged();
				NotifyEditChanged();
			}
		}

		public bool IsSpeedLimitEditable => edit.ActiveTrafficMode != FreeDownloadManagerTrafficMode.High;

		public double DownloadSpeedLimitKbps
		{
			get => SelectedTrafficLimits.MaxDownloadSpeedKbps;
			set
			{
				var speed = NormalizeNumber(value, SelectedTrafficLimits.MaxDownloadSpeedKbps, 0, MaxSpeedLimitKbps);
				if (speed == SelectedTrafficLimits.MaxDownloadSpeedKbps)
					return;

				UpdateSelectedTrafficLimits(SelectedTrafficLimits with { MaxDownloadSpeedKbps = speed });
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double UploadSpeedLimitKbps
		{
			get => SelectedTrafficLimits.MaxUploadSpeedKbps;
			set
			{
				var speed = NormalizeNumber(value, SelectedTrafficLimits.MaxUploadSpeedKbps, 0, MaxSpeedLimitKbps);
				if (speed == SelectedTrafficLimits.MaxUploadSpeedKbps)
					return;

				UpdateSelectedTrafficLimits(SelectedTrafficLimits with { MaxUploadSpeedKbps = speed });
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double MaxConnections
		{
			get => SelectedTrafficLimits.MaxConnections;
			set
			{
				var limit = NormalizeNumber(value, SelectedTrafficLimits.MaxConnections, 1, MaxConnectionLimit);
				if (limit == SelectedTrafficLimits.MaxConnections)
					return;

				UpdateSelectedTrafficLimits(SelectedTrafficLimits with { MaxConnections = limit });
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double MaxConnectionsPerServer
		{
			get => SelectedTrafficLimits.MaxConnectionsPerServer;
			set
			{
				var limit = NormalizeNumber(value, SelectedTrafficLimits.MaxConnectionsPerServer, 1, MaxConnectionLimit);
				if (limit == SelectedTrafficLimits.MaxConnectionsPerServer)
					return;

				UpdateSelectedTrafficLimits(SelectedTrafficLimits with { MaxConnectionsPerServer = limit });
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double MaxSimultaneousDownloads
		{
			get => SelectedTrafficLimits.MaxSimultaneousDownloads;
			set
			{
				var limit = NormalizeNumber(value, SelectedTrafficLimits.MaxSimultaneousDownloads, 1, MaxConnectionLimit);
				if (limit == SelectedTrafficLimits.MaxSimultaneousDownloads)
					return;

				UpdateSelectedTrafficLimits(SelectedTrafficLimits with { MaxSimultaneousDownloads = limit });
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double MaxUploadRatio
		{
			get => SelectedTrafficLimits.MaxUploadRatio;
			set
			{
				var ratio = NormalizeNumber(value, SelectedTrafficLimits.MaxUploadRatio, 0, MaxRatioLimit);
				if (ratio == SelectedTrafficLimits.MaxUploadRatio)
					return;

				UpdateSelectedTrafficLimits(SelectedTrafficLimits with { MaxUploadRatio = ratio });
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double MaxAdditionalQueryInfoDownloads
		{
			get => edit.MaxAdditionalQueryInfoDownloads;
			set
			{
				var limit = NormalizeNumber(value, edit.MaxAdditionalQueryInfoDownloads, 0, MaxQueryInfoDownloads);
				if (limit == edit.MaxAdditionalQueryInfoDownloads)
					return;

				edit = edit with { MaxAdditionalQueryInfoDownloads = limit };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool OptimizeSpeedWithAdditionalDownloads
		{
			get => edit.OptimizeSpeedWithAdditionalDownloads;
			set
			{
				if (value == edit.OptimizeSpeedWithAdditionalDownloads)
					return;

				edit = edit with { OptimizeSpeedWithAdditionalDownloads = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public bool PauseSlowDownloads
		{
			get => edit.PauseSlowDownloads;
			set
			{
				if (value == edit.PauseSlowDownloads)
					return;

				edit = edit with { PauseSlowDownloads = value };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public double SlowDownloadSpeedThresholdKbps
		{
			get => edit.SlowDownloadSpeedThresholdKbps;
			set
			{
				var speed = NormalizeNumber(value, edit.SlowDownloadSpeedThresholdKbps, 0, MaxSpeedLimitKbps);
				if (speed == edit.SlowDownloadSpeedThresholdKbps)
					return;

				edit = edit with { SlowDownloadSpeedThresholdKbps = speed };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		public int SelectedSlowDownloadIntervalIndex
		{
			get => Array.IndexOf(SlowDownloadIntervalOptions, edit.SlowDownloadIntervalSeconds);
			set
			{
				if (value < 0 || value >= SlowDownloadIntervalOptions.Length)
					return;

				var seconds = SlowDownloadIntervalOptions[value];
				if (seconds == edit.SlowDownloadIntervalSeconds)
					return;

				edit = edit with { SlowDownloadIntervalSeconds = seconds };
				OnPropertyChanged();
				NotifyEditChanged();
			}
		}

		private FreeDownloadManagerTrafficLimits SelectedTrafficLimits
			=> edit.ActiveTrafficMode switch
			{
				FreeDownloadManagerTrafficMode.Low => edit.Low,
				FreeDownloadManagerTrafficMode.Medium => edit.Medium,
				_ => edit.High,
			};

		private void UpdateSelectedTrafficLimits(FreeDownloadManagerTrafficLimits limits)
		{
			edit = edit.ActiveTrafficMode switch
			{
				FreeDownloadManagerTrafficMode.Low => edit with { Low = limits },
				FreeDownloadManagerTrafficMode.Medium => edit with { Medium = limits },
				_ => edit with { High = limits },
			};
		}

		private bool HasUnsavedChanges => NormalizeForComparison(edit) != NormalizeForComparison(baseline);

		private static FreeDownloadManagerSettings NormalizeForComparison(FreeDownloadManagerSettings settings)
			=> settings.UseFixedDownloadFolder
				? settings with { FixedDownloadFolder = settings.FixedDownloadFolder.Trim().Trim('"').TrimEnd('\\', '/') }
				: settings with { FixedDownloadFolder = string.Empty };

		private string GetFixedFolderError()
		{
			if (!edit.UseFixedDownloadFolder)
				return string.Empty;

			var path = edit.FixedDownloadFolder.Trim().Trim('"');
			if (path.Length == 0)
				return Strings.FdmSettingsFolderRequired.GetLocalizedResource();

			if (!Path.IsPathFullyQualified(path))
				return Strings.FdmSettingsFolderNotFullPath.GetLocalizedResource();

			string fullPath;
			try
			{
				fullPath = Path.GetFullPath(path);
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
			{
				return Strings.FdmSettingsFolderNotFullPath.GetLocalizedResource();
			}

			return Directory.Exists(fullPath)
				? string.Empty
				: Strings.FdmSettingsFolderNotFound.GetLocalizedResource();
		}

		private static int NormalizeNumber(double value, int currentValue, int minimum, int maximum)
		{
			if (double.IsNaN(value))
				return currentValue;

			return (int)Math.Clamp(Math.Round(value), minimum, maximum);
		}

		private void NotifyFolderChanged()
		{
			OnPropertyChanged(nameof(IsFixedFolder));
			OnPropertyChanged(nameof(IsAutomaticFolder));
			OnPropertyChanged(nameof(FixedFolderError));
			OnPropertyChanged(nameof(HasFixedFolderError));
			OnPropertyChanged(nameof(IsFixedFolderValid));
			OnPropertyChanged(nameof(SelectedFolderModeIndex));
		}

		private void NotifyTrafficFieldsChanged()
		{
			OnPropertyChanged(nameof(DownloadSpeedLimitKbps));
			OnPropertyChanged(nameof(UploadSpeedLimitKbps));
			OnPropertyChanged(nameof(MaxConnections));
			OnPropertyChanged(nameof(MaxConnectionsPerServer));
			OnPropertyChanged(nameof(MaxSimultaneousDownloads));
			OnPropertyChanged(nameof(MaxUploadRatio));
		}

		private void NotifyEditChanged()
		{
			OnPropertyChanged(nameof(CanSave));
			if (isStatusOpen && statusSeverity == InfoBarSeverity.Success)
				ClearStatus();
		}

		private void NotifyStateChanged()
		{
			OnPropertyChanged(nameof(HasSettings));
			OnPropertyChanged(nameof(CanEdit));
			OnPropertyChanged(nameof(CanReload));
			OnPropertyChanged(nameof(CanSave));
		}

		private void SetStatus(InfoBarSeverity severity, string title, string message)
		{
			StatusSeverity = severity;
			StatusTitle = title;
			StatusMessage = message;
			IsStatusOpen = true;
		}

		private void ClearStatus()
		{
			IsStatusOpen = false;
			StatusTitle = string.Empty;
			StatusMessage = string.Empty;
		}
	}
}
