// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Utils.Shell
{
	/// <summary>
	/// Holds the Free Download Manager settings that the Files settings page can read and change.
	/// </summary>
	internal sealed record FreeDownloadManagerSettings
	{
		public bool UseFixedDownloadFolder { get; init; }

		public string FixedDownloadFolder { get; init; } = string.Empty;

		public bool SuggestFoldersByFileType { get; init; }

		public bool SuggestFoldersBySourceUrl { get; init; }

		public bool AutomaticallyRetryFailedDownloads { get; init; } = true;

		public bool DoNotDownloadWebPages { get; init; } = true;

		public bool UseServerTimeForFileCreation { get; init; }

		public bool MarkDownloadedFiles { get; init; } = true;

		public bool AutoRemoveDeletedFiles { get; init; } = true;

		public bool AutoRemoveCompletedDownloads { get; init; }

		public int AutoRemoveCompletedAfterDays { get; init; }

		public bool CheckUpdatesAutomatically { get; init; } = true;

		public bool InstallUpdatesAutomatically { get; init; } = true;

		public FreeDownloadManagerTrafficMode ActiveTrafficMode { get; init; } = FreeDownloadManagerTrafficMode.High;

		public int MaxAdditionalQueryInfoDownloads { get; init; } = 3;

		public bool OptimizeSpeedWithAdditionalDownloads { get; init; } = true;

		public bool PauseSlowDownloads { get; init; } = true;

		public int SlowDownloadSpeedThresholdKbps { get; init; }

		public int SlowDownloadIntervalSeconds { get; init; } = 600;

		public FreeDownloadManagerTrafficLimits Low { get; init; } = new()
		{
			MaxDownloadSpeedKbps = 256,
			MaxUploadSpeedKbps = 256,
			MaxConnections = 15,
			MaxConnectionsPerServer = 5,
			MaxSimultaneousDownloads = 2,
			MaxUploadRatio = 1,
		};

		public FreeDownloadManagerTrafficLimits Medium { get; init; } = new()
		{
			MaxDownloadSpeedKbps = 2048,
			MaxUploadSpeedKbps = 2048,
			MaxConnections = 50,
			MaxConnectionsPerServer = 8,
			MaxSimultaneousDownloads = 3,
			MaxUploadRatio = 1,
		};

		public FreeDownloadManagerTrafficLimits High { get; init; } = new()
		{
			MaxDownloadSpeedKbps = 0,
			MaxUploadSpeedKbps = 0,
			MaxConnections = 200,
			MaxConnectionsPerServer = 15,
			MaxSimultaneousDownloads = 4,
			MaxUploadRatio = 2,
		};
	}

	/// <summary>
	/// Holds the traffic limit values for one Free Download Manager speed limit mode.
	/// </summary>
	internal sealed record FreeDownloadManagerTrafficLimits
	{
		public int MaxDownloadSpeedKbps { get; init; }

		public int MaxUploadSpeedKbps { get; init; }

		public int MaxConnections { get; init; }

		public int MaxConnectionsPerServer { get; init; }

		public int MaxSimultaneousDownloads { get; init; }

		public int MaxUploadRatio { get; init; }
	}

	/// <summary>
	/// The active Free Download Manager traffic usage mode.
	/// </summary>
	internal enum FreeDownloadManagerTrafficMode
	{
		Low = 0,
		Medium = 1,
		High = 2,
	}

	internal enum FreeDownloadManagerSettingsLoadStatus
	{
		Success,
		DatabaseMissing,
		Failed,
	}

	internal enum FreeDownloadManagerSettingsSaveStatus
	{
		Success,
		NotInstalled,
		Running,
		DatabaseMissing,
		Failed,
	}

	internal sealed record FreeDownloadManagerSettingsLoadResult(
		FreeDownloadManagerSettingsLoadStatus Status,
		FreeDownloadManagerSettings? Settings);
}
