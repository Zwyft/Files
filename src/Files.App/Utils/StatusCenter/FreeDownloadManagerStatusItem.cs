// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Utils.StatusCenter
{
	/// <summary>
	/// Represents a Free Download Manager download or torrent row in the status center.
	/// </summary>
	public sealed partial class FreeDownloadManagerStatusItem : ObservableObject
	{
		public long Id { get; }

		private string _Title = string.Empty;
		public string Title
		{
			get => _Title;
			private set => SetProperty(ref _Title, value);
		}

		private string _StatusText = string.Empty;
		public string StatusText
		{
			get => _StatusText;
			private set => SetProperty(ref _StatusText, value);
		}

		private int _ProgressValue;
		public int ProgressValue
		{
			get => _ProgressValue;
			private set => SetProperty(ref _ProgressValue, value);
		}

		private bool _IsIndeterminate;
		public bool IsIndeterminate
		{
			get => _IsIndeterminate;
			private set => SetProperty(ref _IsIndeterminate, value);
		}

		private bool _IsInProgress;
		public bool IsInProgress
		{
			get => _IsInProgress;
			private set
			{
				if (SetProperty(ref _IsInProgress, value))
					OnPropertyChanged(nameof(ShowProgressBar));
			}
		}

		private bool _IsFailed;
		public bool IsFailed
		{
			get => _IsFailed;
			private set => SetProperty(ref _IsFailed, value);
		}

		private bool _IsPaused;
		public bool IsPaused
		{
			get => _IsPaused;
			private set
			{
				if (SetProperty(ref _IsPaused, value))
					OnPropertyChanged(nameof(ShowProgressBar));
			}
		}

		private bool _IsQueued;
		public bool IsQueued
		{
			get => _IsQueued;
			private set => SetProperty(ref _IsQueued, value);
		}

		public bool ShowProgressBar
			=> IsInProgress || IsPaused;

		public FreeDownloadManagerStatusItem(long id)
		{
			Id = id;
		}

		public bool Update(string title, string statusText, int progressValue, bool isIndeterminate, bool isInProgress, bool isFailed, bool isPaused, bool isQueued)
		{
			var changed = false;

			if (Title != title)
			{
				Title = title;
				changed = true;
			}

			if (StatusText != statusText)
			{
				StatusText = statusText;
				changed = true;
			}

			if (ProgressValue != progressValue)
			{
				ProgressValue = progressValue;
				changed = true;
			}

			if (IsIndeterminate != isIndeterminate)
			{
				IsIndeterminate = isIndeterminate;
				changed = true;
			}

			if (IsInProgress != isInProgress)
			{
				IsInProgress = isInProgress;
				changed = true;
			}

			if (IsFailed != isFailed)
			{
				IsFailed = isFailed;
				changed = true;
			}

			if (IsPaused != isPaused)
			{
				IsPaused = isPaused;
				changed = true;
			}

			if (IsQueued != isQueued)
			{
				IsQueued = isQueued;
				changed = true;
			}

			return changed;
		}
	}
}
