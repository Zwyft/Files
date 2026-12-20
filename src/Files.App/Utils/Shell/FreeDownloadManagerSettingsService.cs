// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.IO;

namespace Files.App.Utils.Shell
{
	/// <summary>
	/// Reads and writes Free Download Manager preferences in its SQLite settings database.
	/// Free Download Manager caches its preferences in memory, so writes are only accepted while FDM is closed.
	/// </summary>
	internal static class FreeDownloadManagerSettingsService
	{
		private const string DataFolderName = "Softdeluxe";
		private const string ProductFolderName = "Free Download Manager";
		private const string DatabaseFileName = "db.sqlite";
		private const string SettingsTableName = "Settings";
		private const string ProcessName = "fdm";

		// Free Download Manager stores download speed limits under this key even though the enum name is MaxDownloadSpeed.
		private const string DownloadSpeedKeySuffix = "TumSettingsFirstValue";
		private const string UploadSpeedKeySuffix = "MaxUploadSpeed";
		private const string MaxConnectionsKeySuffix = "MaxConnections";
		private const string MaxConnectionsPerServerKeySuffix = "MaxConnectionsPerServer";
		private const string MaxDownloadsKeySuffix = "MaxDownloads";
		private const string MaxUploadRatioKeySuffix = "MaxURatio";

		private const string FixedDownloadPathKey = "FixedDownloadPath";
		private const string SuggestByFileTypeKey = "DownloadPathDependsOnFileType";
		private const string SuggestBySourceUrlKey = "DownloadPathDependsOnSourceUrl";
		private const string AutoRetryKey = "AutoRetryFailedDownloads";
		private const string DoNotDownloadWebPagesKey = "DetectUnwantedDownloadErrors";
		private const string UseServerTimeKey = "TakeLastModifiedDateFromServer";
		private const string MarkDownloadedFilesKey = "SetMarkOfTheWeb";
		private const string RemoveDeletedFilesKey = "AutoRemoveDownloadsWithMissingFiles";
		private const string RemoveCompletedDownloadsKey = "AutoRemoveFinishedDownloads";
		private const string RemoveCompletedAfterDaysKey = "AutoRemoveFinishedDownloads_KeepDays";
		private const string CheckUpdatesKey = "CheckUpdatesAutomatically";
		private const string InstallUpdatesKey = "InstallUpdatesAutomatically";
		private const string TrafficModeKey = "CurrentTrafficUsageMode";
		private const string MaxAdditionalQueryInfoDownloadsKey = "MaxAdditionalQueryInfoDownloads";
		private const string MaxAdditionalSmallDownloadsKey = "MaxAdditionalSmallDownloads";
		private const string MaxAdditionalDownloadsIfTooSlowKey = "MaxAdditionalDownloadsIfTotalSpeedIsTooSlow";
		private const string PauseSlowDownloadsKey = "DetectUnacceptablySlowDownloads";
		private const string SlowDownloadSpeedKey = "UnacceptablySlowSpeed";
		private const string SlowDownloadIntervalKey = "UnacceptablySlowSpeedInterval";

		private const int BytesPerKilobyte = 1024;

		private static readonly Guid DownloadsKnownFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

		static FreeDownloadManagerSettingsService()
		{
			SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
		}

		/// <summary>
		/// Gets the path to the Free Download Manager settings database.
		/// </summary>
		public static string DatabasePath
			=> Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataFolderName, ProductFolderName, DatabaseFileName);

		/// <summary>
		/// Gets the folder that Free Download Manager uses when the download folder is selected automatically.
		/// </summary>
		public static string GetAutomaticDownloadFolder()
		{
			try
			{
				var knownFolder = Files.App.Helpers.Win32Helper.GetFolderFromKnownFolderGUID(DownloadsKnownFolderId);
				if (!string.IsNullOrWhiteSpace(knownFolder))
					return Path.GetFullPath(knownFolder);
			}
			catch (Exception ex)
			{
				App.Logger?.LogDebug(ex, "Failed to read the Windows Downloads known folder");
			}

			var downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
			return Path.GetFullPath(downloadsPath);
		}

		/// <summary>
		/// Gets whether the Free Download Manager process is running.
		/// </summary>
		public static bool IsRunning()
		{
			var processes = Process.GetProcessesByName(ProcessName);
			try
			{
				return processes.Length > 0;
			}
			finally
			{
				foreach (var process in processes)
					process.Dispose();
			}
		}

		/// <summary>
		/// Reads the current Free Download Manager settings. This also works while Free Download Manager is running.
		/// </summary>
		public static FreeDownloadManagerSettingsLoadResult Load()
		{
			var databasePath = DatabasePath;
			if (!File.Exists(databasePath))
				return new(FreeDownloadManagerSettingsLoadStatus.DatabaseMissing, null);

			try
			{
				using var connection = OpenConnection(databasePath, readOnly: true);
				using var command = connection.CreateCommand();
				command.CommandText = $"SELECT Name, Value FROM {SettingsTableName}";

				var values = new Dictionary<string, string>(StringComparer.Ordinal);
				using var reader = command.ExecuteReader();
				while (reader.Read())
				{
					if (reader.IsDBNull(0))
						continue;

					values[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
				}

				return new(FreeDownloadManagerSettingsLoadStatus.Success, ReadSettings(values));
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Failed to read Free Download Manager settings");
				return new(FreeDownloadManagerSettingsLoadStatus.Failed, null);
			}
		}

		/// <summary>
		/// Writes the given settings to the Free Download Manager database.
		/// </summary>
		public static FreeDownloadManagerSettingsSaveStatus Save(FreeDownloadManagerSettings settings)
		{
			if (!FreeDownloadManagerHelper.IsInstalled)
				return FreeDownloadManagerSettingsSaveStatus.NotInstalled;

			if (IsRunning())
				return FreeDownloadManagerSettingsSaveStatus.Running;

			var databasePath = DatabasePath;
			if (!File.Exists(databasePath))
				return FreeDownloadManagerSettingsSaveStatus.DatabaseMissing;

			try
			{
				using var connection = OpenConnection(databasePath, readOnly: false);
				using var transaction = connection.BeginTransaction();
				using var command = connection.CreateCommand();
				command.Transaction = transaction;
				command.CommandText = $"INSERT OR REPLACE INTO {SettingsTableName} (Name, Value) VALUES ($name, $value)";

				var nameParameter = command.Parameters.Add("$name", SqliteType.Text);
				var valueParameter = command.Parameters.Add("$value", SqliteType.Text);

				void Set(string name, string value)
				{
					nameParameter.Value = name;
					valueParameter.Value = value;
					command.ExecuteNonQuery();
				}

				void SetBool(string name, bool value) => Set(name, value ? "1" : "0");

				void SetInt(string name, int value) => Set(name, value.ToString(CultureInfo.InvariantCulture));

				void SetTrafficPreset(string prefix, FreeDownloadManagerTrafficLimits limits, bool includeSpeeds)
				{
					string Key(string suffix) => $"{prefix}_{suffix}";

					if (includeSpeeds)
					{
						Set(Key(DownloadSpeedKeySuffix), (limits.MaxDownloadSpeedKbps * (long)BytesPerKilobyte).ToString(CultureInfo.InvariantCulture));
						Set(Key(UploadSpeedKeySuffix), (limits.MaxUploadSpeedKbps * (long)BytesPerKilobyte).ToString(CultureInfo.InvariantCulture));
					}

					SetInt(Key(MaxConnectionsKeySuffix), limits.MaxConnections);
					SetInt(Key(MaxConnectionsPerServerKeySuffix), limits.MaxConnectionsPerServer);
					SetInt(Key(MaxDownloadsKeySuffix), limits.MaxSimultaneousDownloads);
					SetInt(Key(MaxUploadRatioKeySuffix), limits.MaxUploadRatio);
				}

				void SetActiveTrafficLimits(FreeDownloadManagerTrafficLimits limits)
				{
					// Free Download Manager keeps copies of the active mode limits in the base keys.
					Set(DownloadSpeedKeySuffix, (limits.MaxDownloadSpeedKbps * (long)BytesPerKilobyte).ToString(CultureInfo.InvariantCulture));
					Set(UploadSpeedKeySuffix, (limits.MaxUploadSpeedKbps * (long)BytesPerKilobyte).ToString(CultureInfo.InvariantCulture));
					SetInt(MaxConnectionsKeySuffix, limits.MaxConnections);
					SetInt(MaxConnectionsPerServerKeySuffix, limits.MaxConnectionsPerServer);
					SetInt(MaxDownloadsKeySuffix, limits.MaxSimultaneousDownloads);
					SetInt(MaxUploadRatioKeySuffix, limits.MaxUploadRatio);
				}

				var fixedDownloadPath = settings.UseFixedDownloadFolder
					? settings.FixedDownloadFolder.Trim().Trim('"').Replace('\\', '/')
					: string.Empty;

				Set(FixedDownloadPathKey, fixedDownloadPath);
				SetBool(SuggestByFileTypeKey, settings.SuggestFoldersByFileType);
				SetBool(SuggestBySourceUrlKey, settings.SuggestFoldersBySourceUrl);
				SetBool(AutoRetryKey, settings.AutomaticallyRetryFailedDownloads);
				SetBool(DoNotDownloadWebPagesKey, settings.DoNotDownloadWebPages);
				SetBool(UseServerTimeKey, settings.UseServerTimeForFileCreation);
				SetBool(MarkDownloadedFilesKey, settings.MarkDownloadedFiles);
				SetBool(RemoveDeletedFilesKey, settings.AutoRemoveDeletedFiles);
				SetBool(RemoveCompletedDownloadsKey, settings.AutoRemoveCompletedDownloads);
				SetInt(RemoveCompletedAfterDaysKey, settings.AutoRemoveCompletedAfterDays);
				SetBool(CheckUpdatesKey, settings.CheckUpdatesAutomatically);
				SetBool(InstallUpdatesKey, settings.InstallUpdatesAutomatically);
				Set(TrafficModeKey, settings.ActiveTrafficMode.ToString());
				SetInt(MaxAdditionalQueryInfoDownloadsKey, settings.MaxAdditionalQueryInfoDownloads);
				SetBool(MaxAdditionalSmallDownloadsKey, settings.OptimizeSpeedWithAdditionalDownloads);
				SetBool(MaxAdditionalDownloadsIfTooSlowKey, settings.OptimizeSpeedWithAdditionalDownloads);
				SetBool(PauseSlowDownloadsKey, settings.PauseSlowDownloads);
				Set(SlowDownloadSpeedKey, (settings.SlowDownloadSpeedThresholdKbps * (long)BytesPerKilobyte).ToString(CultureInfo.InvariantCulture));
				SetInt(SlowDownloadIntervalKey, settings.SlowDownloadIntervalSeconds);

				SetTrafficPreset("Low", settings.Low, includeSpeeds: true);
				SetTrafficPreset("Medium", settings.Medium, includeSpeeds: true);
				SetTrafficPreset("High", settings.High, includeSpeeds: false);
				SetActiveTrafficLimits(settings.ActiveTrafficMode switch
				{
					FreeDownloadManagerTrafficMode.Low => settings.Low,
					FreeDownloadManagerTrafficMode.Medium => settings.Medium,
					_ => settings.High,
				});

				transaction.Commit();

				return FreeDownloadManagerSettingsSaveStatus.Success;
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Failed to save Free Download Manager settings");
				return FreeDownloadManagerSettingsSaveStatus.Failed;
			}
		}

		private static SqliteConnection OpenConnection(string databasePath, bool readOnly)
		{
			var connectionString = new SqliteConnectionStringBuilder
			{
				DataSource = databasePath,
				Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
				Pooling = false,
				DefaultTimeout = 5,
			}.ToString();

			var connection = new SqliteConnection(connectionString);
			connection.Open();
			return connection;
		}

		/// <summary>
		/// Reads the raw fixed download folder value from the database. An empty value means automatic folder selection.
		/// </summary>
		public static string ReadRawFixedDownloadPath()
		{
			var databasePath = DatabasePath;
			if (!File.Exists(databasePath))
				return string.Empty;

			try
			{
				using var connection = OpenConnection(databasePath, readOnly: true);
				using var command = connection.CreateCommand();
				command.CommandText = $"SELECT Value FROM {SettingsTableName} WHERE Name = $name LIMIT 1";
				command.Parameters.AddWithValue("$name", FixedDownloadPathKey);
				var value = command.ExecuteScalar();
				return value as string ?? string.Empty;
			}
			catch (Exception ex)
			{
				App.Logger?.LogDebug(ex, "Failed to read the Free Download Manager fixed download folder");
				return string.Empty;
			}
		}

		/// <summary>
		/// Writes only the fixed download folder value. An empty value restores automatic folder selection.
		/// </summary>
		public static bool TrySetFixedDownloadFolderRaw(string? folder)
		{
			var databasePath = DatabasePath;
			if (!File.Exists(databasePath))
				return false;

			try
			{
				var normalized = string.IsNullOrWhiteSpace(folder) ? string.Empty : folder.Trim().Replace('\\', '/');
				using var connection = OpenConnection(databasePath, readOnly: false);
				using var command = connection.CreateCommand();
				command.CommandText = $"INSERT OR REPLACE INTO {SettingsTableName} (Name, Value) VALUES ($name, $value)";
				command.Parameters.AddWithValue("$name", FixedDownloadPathKey);
				command.Parameters.AddWithValue("$value", normalized);
				return command.ExecuteNonQuery() > 0;
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Failed to set the Free Download Manager fixed download folder");
				return false;
			}
		}

		private static FreeDownloadManagerSettings ReadSettings(Dictionary<string, string> values)
		{
			var defaults = new FreeDownloadManagerSettings();
			var fixedDownloadPath = GetString(values, FixedDownloadPathKey).Trim();
			var activeTrafficMode = ReadTrafficMode(values);

			return new FreeDownloadManagerSettings
			{
				UseFixedDownloadFolder = fixedDownloadPath.Length > 0,
				FixedDownloadFolder = fixedDownloadPath.Replace('/', '\\'),
				SuggestFoldersByFileType = GetBool(values, SuggestByFileTypeKey, defaultValue: false),
				SuggestFoldersBySourceUrl = GetBool(values, SuggestBySourceUrlKey, defaultValue: false),
				AutomaticallyRetryFailedDownloads = GetBool(values, AutoRetryKey, defaultValue: true),
				DoNotDownloadWebPages = GetBool(values, DoNotDownloadWebPagesKey, defaultValue: true),
				UseServerTimeForFileCreation = GetBool(values, UseServerTimeKey, defaultValue: false),
				MarkDownloadedFiles = GetBool(values, MarkDownloadedFilesKey, defaultValue: true),
				AutoRemoveDeletedFiles = GetBool(values, RemoveDeletedFilesKey, defaultValue: true),
				AutoRemoveCompletedDownloads = GetBool(values, RemoveCompletedDownloadsKey, defaultValue: false),
				AutoRemoveCompletedAfterDays = Math.Max(0, GetInt(values, RemoveCompletedAfterDaysKey, defaultValue: 0)),
				CheckUpdatesAutomatically = GetBool(values, CheckUpdatesKey, defaultValue: true),
				InstallUpdatesAutomatically = GetBool(values, InstallUpdatesKey, defaultValue: true),
				ActiveTrafficMode = activeTrafficMode,
				MaxAdditionalQueryInfoDownloads = Math.Clamp(GetInt(values, MaxAdditionalQueryInfoDownloadsKey, defaults.MaxAdditionalQueryInfoDownloads), 0, 7),
				OptimizeSpeedWithAdditionalDownloads = GetBool(values, MaxAdditionalSmallDownloadsKey, defaultValue: true) && GetBool(values, MaxAdditionalDownloadsIfTooSlowKey, defaultValue: true),
				PauseSlowDownloads = GetBool(values, PauseSlowDownloadsKey, defaultValue: true),
				SlowDownloadSpeedThresholdKbps = ReadKbpsValue(values, SlowDownloadSpeedKey, defaults.SlowDownloadSpeedThresholdKbps),
				SlowDownloadIntervalSeconds = Math.Clamp(GetInt(values, SlowDownloadIntervalKey, defaults.SlowDownloadIntervalSeconds), 1, 86400),
				Low = ReadTrafficPreset(values, "Low", defaults.Low),
				Medium = ReadTrafficPreset(values, "Medium", defaults.Medium),
				High = ReadHighTrafficLimits(values, defaults.High, activeTrafficMode),
			};
		}

		private static FreeDownloadManagerTrafficMode ReadTrafficMode(Dictionary<string, string> values)
		{
			var value = GetString(values, TrafficModeKey).Trim();
			return Enum.TryParse<FreeDownloadManagerTrafficMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
				? mode
				: FreeDownloadManagerTrafficMode.High;
		}

		private static int ReadKbpsValue(Dictionary<string, string> values, string key, int defaultValue)
		{
			if (!values.TryGetValue(key, out var raw)
				|| !long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytesPerSecond)
				|| bytesPerSecond < 0)
			{
				return defaultValue;
			}

			return (int)Math.Round(bytesPerSecond / (double)BytesPerKilobyte, MidpointRounding.AwayFromZero);
		}

		private static FreeDownloadManagerTrafficLimits ReadTrafficPreset(Dictionary<string, string> values, string prefix, FreeDownloadManagerTrafficLimits defaults)
		{
			string Key(string suffix) => $"{prefix}_{suffix}";

			int ReadIntValue(string suffix, int defaultValue)
				=> Math.Max(0, GetInt(values, Key(suffix), defaultValue));

			return new FreeDownloadManagerTrafficLimits
			{
				MaxDownloadSpeedKbps = ReadKbpsValue(values, Key(DownloadSpeedKeySuffix), defaults.MaxDownloadSpeedKbps),
				MaxUploadSpeedKbps = ReadKbpsValue(values, Key(UploadSpeedKeySuffix), defaults.MaxUploadSpeedKbps),
				MaxConnections = ReadIntValue(MaxConnectionsKeySuffix, defaults.MaxConnections),
				MaxConnectionsPerServer = ReadIntValue(MaxConnectionsPerServerKeySuffix, defaults.MaxConnectionsPerServer),
				MaxSimultaneousDownloads = ReadIntValue(MaxDownloadsKeySuffix, defaults.MaxSimultaneousDownloads),
				MaxUploadRatio = ReadIntValue(MaxUploadRatioKeySuffix, defaults.MaxUploadRatio),
			};
		}

		private static FreeDownloadManagerTrafficLimits ReadHighTrafficLimits(
			Dictionary<string, string> values,
			FreeDownloadManagerTrafficLimits defaults,
			FreeDownloadManagerTrafficMode activeTrafficMode)
			=> new()
			{
				MaxDownloadSpeedKbps = 0,
				MaxUploadSpeedKbps = 0,
				MaxConnections = ReadHighInt(values, MaxConnectionsKeySuffix, defaults.MaxConnections, activeTrafficMode),
				MaxConnectionsPerServer = ReadHighInt(values, MaxConnectionsPerServerKeySuffix, defaults.MaxConnectionsPerServer, activeTrafficMode),
				MaxSimultaneousDownloads = ReadHighInt(values, MaxDownloadsKeySuffix, defaults.MaxSimultaneousDownloads, activeTrafficMode),
				MaxUploadRatio = ReadHighInt(values, MaxUploadRatioKeySuffix, defaults.MaxUploadRatio, activeTrafficMode),
			};

		private static int ReadHighInt(Dictionary<string, string> values, string suffix, int defaultValue, FreeDownloadManagerTrafficMode activeTrafficMode)
		{
			var prefixedKey = $"High_{suffix}";
			if (values.ContainsKey(prefixedKey))
				return Math.Max(0, GetInt(values, prefixedKey, defaultValue));

			if (activeTrafficMode == FreeDownloadManagerTrafficMode.High && values.ContainsKey(suffix))
				return Math.Max(0, GetInt(values, suffix, defaultValue));

			return defaultValue;
		}

		private static string GetString(Dictionary<string, string> values, string key)
			=> values.TryGetValue(key, out var value) ? value ?? string.Empty : string.Empty;

		private static bool GetBool(Dictionary<string, string> values, string key, bool defaultValue)
		{
			if (!values.TryGetValue(key, out var value))
				return defaultValue;

			var normalized = value?.Trim() ?? string.Empty;
			if (normalized is "1" || normalized.Equals("true", StringComparison.OrdinalIgnoreCase))
				return true;

			if (normalized is "0" || normalized.Equals("false", StringComparison.OrdinalIgnoreCase))
				return false;

			return defaultValue;
		}

		private static int GetInt(Dictionary<string, string> values, string key, int defaultValue)
			=> values.TryGetValue(key, out var value)
				&& int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
					? result
					: defaultValue;
	}
}
