// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Actions
{
	[GeneratedRichCommand]
	internal sealed partial class OpenFreeDownloadManagerAction : ObservableObject, IAction
	{
		public string Label
			=> Strings.OpenFreeDownloadManager.GetLocalizedResource();

		public string Description
			=> Strings.OpenFreeDownloadManagerDescription.GetLocalizedResource();

		public ActionCategory Category
			=> ActionCategory.Open;

		public RichGlyph Glyph
			=> new("\uE8A7");

		public bool IsExecutable
			=> FreeDownloadManagerHelper.IsInstalled;

		public OpenFreeDownloadManagerAction()
		{
			FreeDownloadManagerHelper.InstalledChanged += FreeDownloadManagerHelper_InstalledChanged;
		}

		public async Task ExecuteAsync(object? parameter = null)
		{
			if (!FreeDownloadManagerHelper.TryOpenMainWindow())
				await DynamicDialogFactory.ShowFor_FreeDownloadManagerErrorAsync();
		}

		private void FreeDownloadManagerHelper_InstalledChanged(object? sender, EventArgs e)
		{
			App.UiDispatcher?.TryEnqueue(() => OnPropertyChanged(nameof(IsExecutable)));
		}
	}
}
