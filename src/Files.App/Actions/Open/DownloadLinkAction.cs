// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Actions
{
	[GeneratedRichCommand]
	internal sealed partial class DownloadLinkAction : ObservableObject, IAction
	{
		private readonly IDialogService dialogService = Ioc.Default.GetRequiredService<IDialogService>();

		public string Label
			=> Strings.DownloadLink.GetLocalizedResource();

		public string Description
			=> Strings.DownloadLinkDescription.GetLocalizedResource();

		public ActionCategory Category
			=> ActionCategory.Open;

		public RichGlyph Glyph
			=> new("\uE896");

		public bool IsExecutable
			=> FreeDownloadManagerHelper.IsInstalled;

		public DownloadLinkAction()
		{
			FreeDownloadManagerHelper.InstalledChanged += FreeDownloadManagerHelper_InstalledChanged;
		}

		public async Task ExecuteAsync(object? parameter = null)
		{
			if (!UIHelpers.CanShowDialog)
				return;

			var viewModel = new DownloadLinkDialogViewModel();
			var result = await dialogService.ShowDialogAsync(viewModel);
			if (result is not DialogResult.Primary || viewModel.Links.Count is 0)
				return;

			if (!FreeDownloadManagerHelper.TryOpen(viewModel.Links))
				await DynamicDialogFactory.ShowFor_FreeDownloadManagerErrorAsync();
		}

		private void FreeDownloadManagerHelper_InstalledChanged(object? sender, EventArgs e)
		{
			App.UiDispatcher?.TryEnqueue(() => OnPropertyChanged(nameof(IsExecutable)));
		}
	}
}
