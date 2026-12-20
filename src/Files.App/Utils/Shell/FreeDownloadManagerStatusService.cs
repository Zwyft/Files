// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;

namespace Files.App.Utils.Shell
{
	internal sealed class FreeDownloadManagerTaskInfo
	{
		public long Id { get; init; }
		public string? Title { get; init; }
		public bool IsTorrent { get; init; }
		public bool IsInProgress { get; init; }
		public bool IsPaused { get; init; }
		public bool IsQueued { get; init; }
		public bool IsCompleted { get; init; }
		public bool IsFailed { get; init; }
		public int? ProgressPercent { get; init; }
		public long TotalBytes { get; init; }
	}

	/// <summary>
	/// Reads download and torrent status from the Free Download Manager database.
	/// </summary>
	internal static partial class FreeDownloadManagerStatusService
	{
		private const uint FsctlQueryAllocatedRanges = 0x000940CF;
		private const long PausedFlagMask = 0x4;
		private const int ErrorMoreData = 234;
		private const int ErrorHandleEof = 38;
		private const long RecentWindowSeconds = 24 * 60 * 60;

		[StructLayout(LayoutKind.Sequential)]
		private struct AllocatedRangeBuffer
		{
			public long Offset;
			public long Length;
		}

		/// <summary>
		/// Gets active downloads plus the most recent completed or failed downloads.
		/// Returns null when the database cannot be read at this time.
		/// </summary>
		public static List<FreeDownloadManagerTaskInfo>? GetSnapshot()
		{
			var databasePath = FreeDownloadManagerSettingsService.DatabasePath;
			if (!File.Exists(databasePath))
				return [];

			try
			{
				var connectionString = new SqliteConnectionStringBuilder
				{
					DataSource = databasePath,
					Mode = SqliteOpenMode.ReadOnly,
					Pooling = false,
					DefaultTimeout = 2,
				}.ToString();

				using var connection = new SqliteConnection(connectionString);
				connection.Open();

				using var command = connection.CreateCommand();
				command.CommandText = "SELECT id, url, destinationPath, files, lastResult, finishedTime, preferredFileTitle, title, creationTime, flags, lastResultTime FROM downloads ORDER BY id DESC LIMIT 40";

				var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
				var isFdmRunning = FreeDownloadManagerSettingsService.IsRunning();
				var active = new List<FreeDownloadManagerTaskInfo>();
				var finished = new List<FreeDownloadManagerTaskInfo>();

				using var reader = command.ExecuteReader();
				while (reader.Read())
				{
					var id = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
					var url = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
					var destinationPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
					var filesBlob = reader.IsDBNull(3) ? null : (byte[])reader.GetValue(3);
					var lastResultTime = reader.IsDBNull(10) ? 0 : reader.GetInt64(10);
					var lastResultBlob = reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4);
					var finishedTime = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
					var preferredTitle = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
					var title = reader.IsDBNull(7) ? string.Empty : reader.GetString(7);
					var creationTime = reader.IsDBNull(8) ? 0 : reader.GetInt64(8);
					var flags = reader.IsDBNull(9) ? 0 : reader.GetInt64(9);

					if (id <= 0)
						continue;

					var isMagnet = url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);
					var parsedPaths = ParseFilePaths(filesBlob);
					var isTorrent = isMagnet || parsedPaths.Count > 1 || url.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);

					if (finishedTime > 0)
					{
						if (finishedTime < now - RecentWindowSeconds)
							continue;

						finished.Add(new FreeDownloadManagerTaskInfo
						{
							Id = id,
							Title = ResolveTitle(parsedPaths, preferredTitle, title, url, isMagnet),
							IsTorrent = isTorrent,
							IsInProgress = false,
							IsCompleted = true,
							IsFailed = false,
							ProgressPercent = 100,
						});
						continue;
					}

					var isPaused = lastResultBlob is { Length: > 0 } && (flags & PausedFlagMask) == 0;
					if (isPaused)
					{
						// Paused rows stay in the database after FDM exits. Do not show them while FDM is closed.
						if (!isFdmRunning)
							continue;

						ComputeActiveProgress(destinationPath, parsedPaths, out var pausedTotalBytes, out var pausedAllocatedBytes);
						int? pausedPercent = pausedTotalBytes > 0 ? (int)Math.Clamp(pausedAllocatedBytes * 100 / pausedTotalBytes, 0, 100) : null;

						active.Add(new FreeDownloadManagerTaskInfo
						{
							Id = id,
							Title = ResolveTitle(parsedPaths, preferredTitle, title, url, isMagnet),
							IsTorrent = isTorrent,
							IsInProgress = false,
							IsPaused = true,
							IsCompleted = false,
							IsFailed = false,
							ProgressPercent = pausedPercent,
							TotalBytes = pausedTotalBytes,
						});
						continue;
					}

					var isFailed = lastResultBlob is { Length: > 0 };
					if (isFailed)
					{
						var failedTime = lastResultTime > 0 ? lastResultTime : creationTime;
						if (failedTime > 0 && failedTime < now - RecentWindowSeconds)
							continue;

						finished.Add(new FreeDownloadManagerTaskInfo
						{
							Id = id,
							Title = ResolveTitle(parsedPaths, preferredTitle, title, url, isMagnet),
							IsTorrent = isTorrent,
							IsInProgress = false,
							IsCompleted = false,
							IsFailed = true,
						});
						continue;
					}

					// Active rows stay in the database after FDM exits. Do not show them while FDM is closed.
					if (!isFdmRunning)
						continue;

					ComputeActiveProgress(destinationPath, parsedPaths, out var totalBytes, out var allocatedBytes);
					int? percent = totalBytes > 0 ? (int)Math.Clamp(allocatedBytes * 100 / totalBytes, 0, 100) : null;
					var isQueued = !isTorrent && parsedPaths.Count > 0 && totalBytes == 0;

					active.Add(new FreeDownloadManagerTaskInfo
					{
						Id = id,
						Title = ResolveTitle(parsedPaths, preferredTitle, title, url, isMagnet),
						IsTorrent = isTorrent,
						IsInProgress = !isQueued,
						IsQueued = isQueued,
						IsCompleted = false,
						IsFailed = false,
						ProgressPercent = percent,
						TotalBytes = totalBytes,
					});
				}

				active.Sort(static (a, b) => b.Id.CompareTo(a.Id));
				finished.Sort(static (a, b) => b.Id.CompareTo(a.Id));

				var result = new List<FreeDownloadManagerTaskInfo>(active);
				result.AddRange(finished.Take(3));
				return result;
			}
			catch (Exception ex)
			{
				App.Logger?.LogDebug(ex, "Failed to read Free Download Manager download status");
				return null;
			}
		}

		private static void ComputeActiveProgress(string destinationPath, List<string> parsedPaths, out long totalBytes, out long allocatedBytes)
		{
			totalBytes = 0;
			allocatedBytes = 0;

			if (string.IsNullOrWhiteSpace(destinationPath))
				return;

			var root = destinationPath.Replace('/', '\\');
			var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			try
			{
				if (!Directory.Exists(root))
					return;

				foreach (var relativePath in parsedPaths)
				{
					var fullPath = Path.Combine(root, relativePath);
					var partialPath = fullPath + ".fdmdownload";
					if (File.Exists(partialPath))
						files.Add(partialPath);
					else if (File.Exists(fullPath))
						files.Add(fullPath);
				}

				foreach (var filePath in files)
				{
					try
					{
						var info = new FileInfo(filePath);
						if (!info.Exists || info.Length <= 0)
							continue;

						totalBytes += info.Length;
						allocatedBytes += GetAllocatedBytes(filePath, info.Length);
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
					{
					}
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
			{
			}
		}

		private static unsafe long GetAllocatedBytes(string filePath, long fileLength)
		{
			try
			{
				using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				long start = 0;
				long total = 0;
				var buffer = new AllocatedRangeBuffer[64];
				var bufferSize = Marshal.SizeOf<AllocatedRangeBuffer>() * buffer.Length;

				while (start < fileLength)
				{
					var input = new AllocatedRangeBuffer { Offset = start, Length = fileLength - start };
					var inputBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref input, 1));
					var outputBytes = MemoryMarshal.AsBytes(buffer.AsSpan());
					var ok = PInvoke.DeviceIoControl(handle, FsctlQueryAllocatedRanges, inputBytes, outputBytes, out var bytesReturned, null);
					var error = ok ? 0 : Marshal.GetLastWin32Error();
					if (!ok && error is not (ErrorMoreData or ErrorHandleEof))
						break;

					var count = (int)bytesReturned / Marshal.SizeOf<AllocatedRangeBuffer>();
					if (count <= 0)
						break;

					long lastEnd = start;
					for (var i = 0; i < count; i++)
					{
						var length = Math.Max(0, Math.Min(buffer[i].Length, fileLength - buffer[i].Offset));
						if (length > 0 && buffer[i].Offset >= start)
						{
							total += length;
							lastEnd = Math.Max(lastEnd, buffer[i].Offset + length);
						}
					}

					if (error is ErrorHandleEof || lastEnd <= start)
						break;

					start = lastEnd;
					if (ok && count < buffer.Length)
						break;
				}

				return Math.Clamp(total, 0, fileLength);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
			{
				return 0;
			}
		}

		private static string? ResolveTitle(List<string> parsedPaths, string preferredTitle, string title, string url, bool isMagnet)
		{
			if (parsedPaths.Count > 0)
			{
				var first = parsedPaths[0].Trim('\\', '/');
				var name = Path.GetFileName(first);
				if (!string.IsNullOrWhiteSpace(name))
					return name;
			}

			if (isMagnet)
			{
				var queryIndex = url.IndexOf('?');
				if (queryIndex >= 0)
				{
					foreach (var part in url[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
					{
						if (!part.StartsWith("dn=", StringComparison.OrdinalIgnoreCase))
							continue;

						var name = Uri.UnescapeDataString(part[3..].Replace('+', ' ')).Trim();
						if (name.Length > 0)
							return name;
					}
				}
			}

			if (!string.IsNullOrWhiteSpace(preferredTitle))
				return preferredTitle.Trim();

			if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("http", StringComparison.OrdinalIgnoreCase))
				return title.Trim();

			if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
			{
				var segment = uri.Segments.LastOrDefault()?.Trim('/');
				if (!string.IsNullOrWhiteSpace(segment))
				{
					try
					{
						return Uri.UnescapeDataString(segment);
					}
					catch (UriFormatException)
					{
					}
				}
			}

			return null;
		}

		private static List<string> ParseFilePaths(byte[]? blob)
		{
			var result = new List<string>();
			if (blob is null || blob.Length < 8)
				return result;

			// FDM serializes the files field as big-endian length-prefixed UTF-16 strings.
			var expectPath = false;
			var pos = 0;
			while (pos + 6 <= blob.Length)
			{
				var length = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(pos, 4));
				if (length >= 2 && length <= 4096 && (length & 1) == 0 && pos + 4 + length <= blob.Length)
				{
					var text = Encoding.BigEndianUnicode.GetString(blob, pos + 4, (int)length);
					if (IsPlausibleString(text))
					{
						pos += 4 + (int)length;

						if (expectPath)
						{
							expectPath = false;
							var normalized = text.Replace('/', '\\').TrimStart('\\');
							if (normalized.Length > 0)
								result.Add(normalized);
						}
						else if (text is "path")
						{
							expectPath = true;
						}

						continue;
					}
				}

				pos++;
			}

			return result;
		}

		private static bool IsPlausibleString(string text)
		{
			if (text.Length is 0 || text.Length > 1024)
				return false;

			foreach (var c in text)
			{
				if (char.IsControl(c) || c == '\uFFFD')
					return false;
			}

			return true;
		}
	}
}
