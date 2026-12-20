// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.App.Utils.Shell;
using Microsoft.Extensions.Logging;

namespace Files.App.ViewModels.UserControls
{
	public sealed partial class StatusCenterViewModel : ObservableObject
	{
		private readonly Files.Storage.TaskbarManager _taskbar = Files.Storage.TaskbarManager.Default;
		private readonly System.Threading.Timer _fdmTimer;
		private readonly HashSet<long> _dismissedFdmTaskIds = [];
		private int _fdmRefreshInProgress;

		public ObservableCollection<StatusCenterItem> StatusCenterItems { get; } = [];

		public ObservableCollection<FreeDownloadManagerStatusItem> FdmDownloadItems { get; } = [];

		public bool HasFdmItems
			=> FdmDownloadItems.Count > 0;

		private int _AverageOperationProgressValue = 0;
		public int AverageOperationProgressValue
		{
			get => _AverageOperationProgressValue;
			private set => SetProperty(ref _AverageOperationProgressValue, value);
		}

		public int InProgressItemCount
		{
			get
			{
				int count = 0;

				foreach (var item in StatusCenterItems)
				{
					if (item.IsInProgress)
						count++;
				}

				foreach (var item in FdmDownloadItems)
				{
					if (item.IsInProgress)
						count++;
				}

				return count;
			}
		}

		public bool HasAnyItemInProgress
			=> InProgressItemCount > 0;

		public bool HasAnyItem
			=> StatusCenterItems.Count > 0 || FdmDownloadItems.Count > 0;


		private bool _ShowProgressRing = false;
		public bool ShowProgressRing
		{
			get => _ShowProgressRing;
			private set => SetProperty(ref _ShowProgressRing, value);

		}

		public int InfoBadgeState
		{
			get
			{
				var anyFailure = StatusCenterItems.Any(i =>
					i.FileSystemOperationReturnResult != ReturnResult.InProgress &&
					i.FileSystemOperationReturnResult != ReturnResult.Success)
					|| FdmDownloadItems.Any(i => i.IsFailed);

				return (anyFailure, HasAnyItemInProgress) switch
				{
					(false, false) => 0, // All successful
					(false, true) => 1,  // In progress
					(true, true) => 2,   // In progress with an error
					(true, false) => 3   // Completed with an error
				};
			}
		}

		public int InfoBadgeValue
			=> InProgressItemCount > 0 ? InProgressItemCount : -1;

		public event EventHandler<StatusCenterItem>? NewItemAdded;

		public StatusCenterViewModel()
		{
			StatusCenterItems.CollectionChanged += (s, e) =>
			{
				OnPropertyChanged(nameof(HasAnyItem));
				OnPropertyChanged(nameof(InfoBadgeState));
			};
			FdmDownloadItems.CollectionChanged += (s, e) =>
			{
				OnPropertyChanged(nameof(HasFdmItems));
				OnPropertyChanged(nameof(HasAnyItem));
				OnPropertyChanged(nameof(InfoBadgeState));
			};

			_fdmTimer = new System.Threading.Timer(_ => RefreshFdmStatus(), null, 800, 1500);
		}

		private void RefreshFdmStatus()
		{
			if (Interlocked.Exchange(ref _fdmRefreshInProgress, 1) is 1)
				return;

			try
			{
				var snapshot = FreeDownloadManagerStatusService.GetSnapshot();
				if (snapshot is null)
					return;

				var dispatcher = App.UiDispatcher;
				if (dispatcher is null)
					return;

				dispatcher.TryEnqueue(() => ApplyFdmSnapshot(snapshot));
			}
			catch (Exception ex)
			{
				App.Logger?.LogDebug(ex, "Failed to refresh Free Download Manager status");
			}
			finally
			{
				Interlocked.Exchange(ref _fdmRefreshInProgress, 0);
			}
		}

		private void ApplyFdmSnapshot(List<FreeDownloadManagerTaskInfo> tasks)
		{
			var visible = new List<FreeDownloadManagerTaskInfo>();
			foreach (var task in tasks)
			{
				if (task.IsInProgress || task.IsPaused || task.IsQueued)
					_dismissedFdmTaskIds.Remove(task.Id);
				else if (_dismissedFdmTaskIds.Contains(task.Id))
					continue;

				visible.Add(task);
			}

			var changed = false;

			for (var i = FdmDownloadItems.Count - 1; i >= 0; i--)
			{
				var id = FdmDownloadItems[i].Id;
				if (!visible.Any(task => task.Id == id))
				{
					FdmDownloadItems.RemoveAt(i);
					changed = true;
				}
			}

			for (var targetIndex = 0; targetIndex < visible.Count; targetIndex++)
			{
				var info = visible[targetIndex];
				var item = FdmDownloadItems.FirstOrDefault(existing => existing.Id == info.Id);
				if (item is null)
				{
					item = new FreeDownloadManagerStatusItem(info.Id);
					FdmDownloadItems.Insert(Math.Min(targetIndex, FdmDownloadItems.Count), item);
					changed = true;
				}
				else
				{
					var currentIndex = FdmDownloadItems.IndexOf(item);
					if (currentIndex != targetIndex)
					{
						FdmDownloadItems.Move(currentIndex, targetIndex);
						changed = true;
					}
				}

				var title = string.IsNullOrWhiteSpace(info.Title)
					? (info.IsTorrent ? Strings.FdmStatusMagnetDownload.GetLocalizedResource() : Strings.FdmStatusUnknownFile.GetLocalizedResource())
					: info.Title!;

				string status;
				if (info.IsCompleted)
				{
					status = Strings.FdmStatusCompleted.GetLocalizedResource();
				}
				else if (info.IsFailed)
				{
					status = Strings.FdmStatusFailed.GetLocalizedResource();
				}
				else if (info.IsPaused)
				{
					status = Strings.FdmStatusPaused.GetLocalizedResource();
				}
				else if (info.IsQueued)
				{
					status = Strings.FdmStatusQueued.GetLocalizedResource();
				}
				else if (info.ProgressPercent is int percent)
				{
					status = info.TotalBytes > 0
						? Strings.FdmStatusDownloadingOf.GetLocalizedFormatResource(percent, info.TotalBytes.ToSizeString())
						: Strings.FdmStatusDownloading.GetLocalizedFormatResource(percent);
				}
				else
				{
					status = info.IsTorrent
						? Strings.FdmStatusRequestingInfo.GetLocalizedResource()
						: Strings.FdmStatusWaiting.GetLocalizedResource();
				}

				changed |= item.Update(
					title,
					status,
					info.ProgressPercent ?? 0,
					info.IsInProgress && info.ProgressPercent is null,
					info.IsInProgress,
					info.IsFailed,
					info.IsPaused,
					info.IsQueued);
			}

			if (changed)
			{
				OnPropertyChanged(nameof(HasFdmItems));
				NotifyChanges();
			}
		}

		public void OnStatusCenterFlyoutOpened()
		{
			ShowProgressRing = HasAnyItemInProgress || InfoBadgeState == 3;
		}

		public StatusCenterItem AddItem(
			string headerResource,
			string subHeaderResource,
			ReturnResult status,
			FileOperationType operation,
			IEnumerable<string>? source,
			IEnumerable<string>? destination,
			bool canProvideProgress = true,
			long itemsCount = 0,
			long totalSize = 0,
			CancellationTokenSource? cancellationTokenSource = null)
		{
			var banner = new StatusCenterItem(
				headerResource,
				subHeaderResource,
				status,
				operation,
				source,
				destination,
				canProvideProgress,
				itemsCount,
				totalSize,
				cancellationTokenSource);

			StatusCenterItems.Insert(0, banner);
			NewItemAdded?.Invoke(this, banner);

			NotifyChanges();

			return banner;
		}

		public bool RemoveItem(StatusCenterItem card)
		{
			if (!StatusCenterItems.Contains(card))
				return false;

			StatusCenterItems.Remove(card);

			NotifyChanges();

			return true;
		}

		public void RemoveAllCompletedItems()
		{
			for (var i = StatusCenterItems.Count - 1; i >= 0; i--)
			{
				if (!StatusCenterItems[i].IsInProgress)
					StatusCenterItems.RemoveAt(i);
			}

			for (var i = FdmDownloadItems.Count - 1; i >= 0; i--)
			{
				var item = FdmDownloadItems[i];
				if (item.IsInProgress || item.IsPaused || item.IsQueued)
					continue;

				_dismissedFdmTaskIds.Add(item.Id);
				FdmDownloadItems.RemoveAt(i);
			}

			NotifyChanges();
		}

		public void NotifyChanges()
		{
			ShowProgressRing = InProgressItemCount > 0 || InfoBadgeState == 3;

			OnPropertyChanged(nameof(InProgressItemCount));
			OnPropertyChanged(nameof(HasAnyItemInProgress));
			OnPropertyChanged(nameof(HasFdmItems));
			OnPropertyChanged(nameof(HasAnyItem));
			OnPropertyChanged(nameof(InfoBadgeState));
			OnPropertyChanged(nameof(InfoBadgeValue));

			UpdateAverageProgressValue();
			UpdateTaskbarProgress();
		}

		public void UpdateAverageProgressValue()
		{
			var progressValues = StatusCenterItems
				.Where(item => item.IsInProgress)
				.Select(item => (double)item.ProgressPercentage)
				.Concat(FdmDownloadItems
					.Where(item => item.IsInProgress)
					.Select(item => (double)item.ProgressValue))
				.ToList();

			AverageOperationProgressValue = progressValues.Count > 0
				? (int)progressValues.Average()
				: 0;
		}

		private void UpdateTaskbarProgress()
		{
			try
			{
				var hwnd = new Windows.Win32.Foundation.HWND(MainWindow.Instance.WindowHandle);

				if (HasAnyItemInProgress)
				{
					_taskbar.SetProgressState(hwnd, Windows.Win32.UI.Shell.TBPFLAG.TBPF_NORMAL);
					_taskbar.SetProgressValue(hwnd, (ulong)Math.Clamp(AverageOperationProgressValue, 0, 100), 100);
				}
				else
				{
					_taskbar.SetProgressState(hwnd, Windows.Win32.UI.Shell.TBPFLAG.TBPF_NOPROGRESS);
				}
			}
			catch
			{
				// Ignore taskbar update failures to avoid interrupting status updates.
			}
		}
	}
}
