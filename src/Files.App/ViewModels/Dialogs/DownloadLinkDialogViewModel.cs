// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.ViewModels.Dialogs
{
	public sealed partial class DownloadLinkDialogViewModel : ObservableObject
	{
		private string _linksText = string.Empty;

		public string LinksText
		{
			get => _linksText;
			set
			{
				if (!SetProperty(ref _linksText, value))
					return;

				var (links, hasInvalidLine) = ParseLinks(value);
				Links = links;
				HasInvalidLinks = hasInvalidLine;

				OnPropertyChanged(nameof(HasInvalidLinks));
				OnPropertyChanged(nameof(CanDownload));
			}
		}

		public IReadOnlyList<string> Links { get; private set; } = [];

		public bool HasInvalidLinks { get; private set; }

		public bool CanDownload
			=> Links.Count > 0 && !HasInvalidLinks;

		private static bool IsValidLink(string link)
		{
			if (link.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
				return true;

			if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
				return false;

			if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
				|| uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
				|| uri.Scheme.Equals(Uri.UriSchemeFtp, StringComparison.OrdinalIgnoreCase))
				return !string.IsNullOrEmpty(uri.Host);

			return false;
		}

		private static (List<string> Links, bool HasInvalidLine) ParseLinks(string? text)
		{
			var links = new List<string>();
			if (string.IsNullOrWhiteSpace(text))
				return (links, false);

			var hasInvalidLine = false;
			foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				if (IsValidLink(line))
				{
					if (!links.Contains(line, StringComparer.Ordinal))
						links.Add(line);
				}
				else
				{
					hasInvalidLine = true;
				}
			}

			return (links, hasInvalidLine);
		}
	}
}
