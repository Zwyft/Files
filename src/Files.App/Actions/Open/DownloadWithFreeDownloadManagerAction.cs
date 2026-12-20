// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.Shared.Helpers;
using Windows.Storage;

namespace Files.App.Actions
{
	[GeneratedRichCommand]
	internal sealed partial class DownloadWithFreeDownloadManagerAction : ObservableObject, IAction
	{
		private readonly IContentPageContext context;

		public string Label
			=> Strings.DownloadWithFreeDownloadManager.GetLocalizedResource();

		public string Description
			=> Strings.DownloadWithFreeDownloadManagerDescription.GetLocalizedResource();

		public ActionCategory Category
			=> ActionCategory.Open;

		public RichGlyph Glyph
			=> new("\uE896");

		public bool IsExecutable
			=> GetTorrentPaths().Length > 0;

		public DownloadWithFreeDownloadManagerAction()
		{
			context = Ioc.Default.GetRequiredService<IContentPageContext>();

			context.PropertyChanged += Context_PropertyChanged;
			FreeDownloadManagerHelper.InstalledChanged += FreeDownloadManagerHelper_InstalledChanged;
		}

		public async Task ExecuteAsync(object? parameter = null)
		{
			var paths = GetTorrentPaths();
			if (paths.Length is 0)
				return;

			if (!FreeDownloadManagerHelper.TryOpen(paths))
				await DynamicDialogFactory.ShowFor_FreeDownloadManagerErrorAsync();
		}

		private string[] GetTorrentPaths()
		{
			if (!FreeDownloadManagerHelper.IsInstalled)
				return [];

			if (context.PageType is ContentPageTypes.None
				or ContentPageTypes.Home
				or ContentPageTypes.RecycleBin
				or ContentPageTypes.ZipFolder
				or ContentPageTypes.Ftp
				or ContentPageTypes.MtpDevice
				or ContentPageTypes.CloudDrive
				or ContentPageTypes.ReleaseNotes
				or ContentPageTypes.Settings)
				return [];

			var selectedItems = context.SelectedItems;
			if (selectedItems.Count is 0)
				return [];

			var paths = new List<string>(selectedItems.Count);
			foreach (var item in selectedItems)
			{
				if (item.PrimaryItemAttribute is not StorageItemTypes.File
					|| !FileExtensionHelpers.IsTorrentFile(item.FileExtension)
					|| string.IsNullOrWhiteSpace(item.ItemPath))
					return [];

				paths.Add(item.ItemPath);
			}

			return [.. paths];
		}

		private void Context_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName is nameof(IContentPageContext.PageType) or nameof(IContentPageContext.SelectedItems))
				OnPropertyChanged(nameof(IsExecutable));
		}

		private void FreeDownloadManagerHelper_InstalledChanged(object? sender, EventArgs e)
		{
			App.UiDispatcher?.TryEnqueue(() => OnPropertyChanged(nameof(IsExecutable)));
		}
	}
}
