// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.App.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.IO;
using Windows.Storage;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Files.App.Views
{
	/// <summary>
	/// Hosts the real Free Download Manager window inside a Files Dev tab.
	/// </summary>
	public sealed partial class FreeDownloadManagerTabPage : Page
	{
		private const string OwnerProcessKey = "FdmTabOwnerProcessId";
		private const string OwnerWindowKey = "FdmTabOwnerWindowHandle";
		private HWND _hostHwnd = HWND.Null;
		private HWND _fdmHwnd = HWND.Null;
		private nint _originalStyle;
		private RECT _originalRect;
		private bool _isEmbedded;
		private bool _isStarting;
		private bool _cleanupDone;
		private bool _isLoaded;
		private int _lastX = -1;
		private int _lastY = -1;
		private int _lastWidth = -1;
		private int _lastHeight = -1;
		private DispatcherTimer? _monitorTimer;
		private DispatcherTimer? _boundsTimer;

		public FreeDownloadManagerTabPage()
		{
			InitializeComponent();

			Loaded += Page_Loaded;
			Unloaded += Page_Unloaded;
			HostPanel.SizeChanged += (_, _) => UpdateBounds();
			HostPanel.LayoutUpdated += (_, _) => UpdateBounds();
		}

		private void Page_Loaded(object sender, RoutedEventArgs e)
		{
			_isLoaded = true;
			_cleanupDone = false;
			MainWindow.Instance.Closed -= MainWindow_Closed;
			MainWindow.Instance.Closed += MainWindow_Closed;

			if (_hostHwnd != HWND.Null && PInvoke.IsWindow(_hostHwnd))
			{
				PInvoke.ShowWindow(_hostHwnd, SHOW_WINDOW_CMD.SW_SHOW);
				UpdateBounds(force: true);
				return;
			}

			_ = EmbedFdmAsync();
		}

		private void Page_Unloaded(object sender, RoutedEventArgs e)
		{
			_isLoaded = false;

			// A tab switch keeps this page in its TabBarItem; closing the tab removes it.
			DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
			{
				if (_isLoaded)
					return;

				var stillInTab = MainPageViewModel.AppInstances.Any(tab => ReferenceEquals(tab.ContentFrame?.Content, this));
				if (!stillInTab)
					Cleanup(restoreFdm: true);
				else if (_hostHwnd != HWND.Null)
					PInvoke.ShowWindow(_hostHwnd, SHOW_WINDOW_CMD.SW_HIDE);
			});
		}

		private void MainWindow_Closed(object sender, WindowEventArgs args)
			=> Cleanup(restoreFdm: true);

		/// <summary>
		/// Focuses the Files window that contains the single Free Download Manager tab, if another window owns it.
		/// </summary>
		/// <returns><c>true</c> if another window was focused; otherwise, <c>false</c>.</returns>
		public static bool TryFocusExistingTabWindow()
		{
			var values = ApplicationData.Current.LocalSettings.Values;
			if (!values.TryGetValue(OwnerProcessKey, out var processValue) || processValue is not string ownerText || !int.TryParse(ownerText, out var ownerPid))
				return false;

			if (ownerPid == Environment.ProcessId)
				return false;

			try
			{
				using var process = Process.GetProcessById(ownerPid);
				if (!string.Equals(process.ProcessName, "Files", StringComparison.OrdinalIgnoreCase))
				{
					ClearOwnerValue(values, ownerText);
					return false;
				}

				var handle = process.MainWindowHandle;
				if (values.TryGetValue(OwnerWindowKey, out var windowValue) &&
					windowValue is string windowText &&
					long.TryParse(windowText, out var storedHandle) &&
					storedHandle != 0 &&
					PInvoke.IsWindow(new HWND((nint)storedHandle)))
					handle = (nint)storedHandle;

				if (handle == 0)
				{
					ClearOwnerValue(values, ownerText);
					return false;
				}

				var hwnd = new HWND(handle);
				if (PInvoke.IsIconic(hwnd))
					PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
				else if (!PInvoke.IsWindowVisible(hwnd))
					PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_SHOW);

				Win32Helper.BringToForegroundEx(hwnd);
				return true;
			}
			catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
			{
				ClearOwnerValue(values, ownerText);
				return false;
			}
		}

		private static void SetOwnerProcess()
		{
			var values = ApplicationData.Current.LocalSettings.Values;
			values[OwnerProcessKey] = Environment.ProcessId.ToString();
			values[OwnerWindowKey] = MainWindow.Instance.WindowHandle.ToString();
		}

		private static void ClearOwnerProcess()
		{
			var values = ApplicationData.Current.LocalSettings.Values;
			if (values.TryGetValue(OwnerProcessKey, out var value) && value is string ownerText)
				ClearOwnerValue(values, ownerText);
		}

		private static void ClearOwnerValue(Windows.Foundation.Collections.IPropertySet values, string ownerText)
		{
			if (string.Equals(ownerText, Environment.ProcessId.ToString(), StringComparison.Ordinal))
			{
				values.Remove(OwnerProcessKey);
				values.Remove(OwnerWindowKey);
			}
		}

		/// <summary>
		/// Releases the embedded Free Download Manager window before this tab moves to a new window.
		/// </summary>
		public void ReleaseForNewWindow()
		{
			App.Logger?.LogInformation("FDM tab releasing embedded window for new window");
			_isLoaded = false;
			Cleanup(restoreFdm: true);
		}

		/// <summary>
		/// Embeds Free Download Manager again when moving the tab to a new window fails.
		/// </summary>
		public void RestoreAfterFailedMove()
		{
			_isLoaded = true;
			_cleanupDone = false;
			MainWindow.Instance.Closed -= MainWindow_Closed;
			MainWindow.Instance.Closed += MainWindow_Closed;
			_ = EmbedFdmAsync();
		}

		private async void RetryButton_Click(object sender, RoutedEventArgs e)
		{
			Cleanup(restoreFdm: false);
			_cleanupDone = false;
			await EmbedFdmAsync();
		}

		private async Task EmbedFdmAsync()
		{
			if (_isStarting || _isEmbedded)
				return;

			_isStarting = true;
			ShowPlaceholder(Strings.FdmTabStarting.GetLocalizedResource(), isLoading: true, showRetry: false);

			try
			{
				if (!FreeDownloadManagerHelper.IsInstalled)
				{
					ShowPlaceholder(Strings.FdmTabNotInstalled.GetLocalizedResource(), isLoading: false, showRetry: false);
					return;
				}

				var fdmHwnd = await GetOrStartFdmWindowAsync();
				if (fdmHwnd == HWND.Null || _cleanupDone)
				{
					if (!_cleanupDone)
						ShowPlaceholder(Strings.FdmTabStartFailed.GetLocalizedResource(), isLoading: false, showRetry: true);
					return;
				}

				if (!EnsureHostWindow())
				{
					ShowPlaceholder(Strings.FdmTabStartFailed.GetLocalizedResource(), isLoading: false, showRetry: true);
					return;
				}

				if (!EmbedWindow(fdmHwnd))
				{
					ShowPlaceholder(Strings.FdmTabStartFailed.GetLocalizedResource(), isLoading: false, showRetry: true);
					return;
				}

				_isEmbedded = true;
				SetOwnerProcess();
				PlaceholderPanel.Visibility = Visibility.Collapsed;
				PInvoke.ShowWindow(_hostHwnd, SHOW_WINDOW_CMD.SW_SHOW);
				UpdateBounds(force: true);
				StartTimers();
			}
			catch (Exception ex)
			{
				App.Logger?.LogWarning(ex, "Failed to embed Free Download Manager window");
				Cleanup(restoreFdm: _fdmHwnd != HWND.Null);
				ShowPlaceholder(Strings.FdmTabStartFailed.GetLocalizedResource(), isLoading: false, showRetry: true);
			}
			finally
			{
				_isStarting = false;
			}
		}

		private async Task<HWND> GetOrStartFdmWindowAsync()
		{
			var hwnd = FindFdmWindowHandle();
			if (hwnd != HWND.Null)
				return hwnd;

			if (FreeDownloadManagerSettingsService.IsRunning())
			{
				// Wait for the existing FDM window (for example, while a moved tab releases it) instead of starting a second process.
				return await WaitForFdmWindowAsync(25);
			}

			if (!FreeDownloadManagerHelper.TryOpenMainWindow())
				return HWND.Null;

			return await WaitForFdmWindowAsync(75);
		}

		private async Task<HWND> WaitForFdmWindowAsync(int attempts)
		{
			for (var i = 0; i < attempts && !_cleanupDone; i++)
			{
				await Task.Delay(200);
				var hwnd = FindFdmWindowHandle();
				if (hwnd != HWND.Null)
					return hwnd;
			}

			return HWND.Null;
		}

		private static HWND FindFdmWindowHandle()
		{
			var processes = Process.GetProcessesByName("fdm");
			try
			{
				foreach (var process in processes)
				{
					var handle = process.MainWindowHandle;
					if (handle != 0)
						return new HWND(handle);
				}
			}
			finally
			{
				foreach (var process in processes)
					process.Dispose();
			}

			return HWND.Null;
		}

		private unsafe bool EnsureHostWindow()
		{
			if (_hostHwnd != HWND.Null && PInvoke.IsWindow(_hostHwnd))
				return true;

			var mainHwnd = new HWND(MainWindow.Instance.WindowHandle);
			var style = WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_VISIBLE | WINDOW_STYLE.WS_CLIPCHILDREN | WINDOW_STYLE.WS_CLIPSIBLINGS;
			fixed (char* className = "STATIC")
			fixed (char* windowName = "")
			{
				_hostHwnd = PInvoke.CreateWindowEx((WINDOW_EX_STYLE)0, className, windowName, style, 0, 0, 100, 100, mainHwnd, HMENU.Null, HINSTANCE.Null);
			}
			_lastX = _lastY = _lastWidth = _lastHeight = -1;
			return _hostHwnd != HWND.Null;
		}

		private bool EmbedWindow(HWND fdm)
		{
			_originalStyle = PInvoke.GetWindowLongPtr(fdm, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
			PInvoke.GetWindowRect(fdm, out _originalRect);

			PInvoke.ShowWindow(fdm, SHOW_WINDOW_CMD.SW_RESTORE);
			PInvoke.SetParent(fdm, _hostHwnd);

			const long stripMask =
				(long)WINDOW_STYLE.WS_CAPTION |
				(long)WINDOW_STYLE.WS_THICKFRAME |
				(long)WINDOW_STYLE.WS_MINIMIZEBOX |
				(long)WINDOW_STYLE.WS_MAXIMIZEBOX |
				(long)WINDOW_STYLE.WS_SYSMENU |
				(long)WINDOW_STYLE.WS_POPUP |
				(long)WINDOW_STYLE.WS_BORDER |
				(long)WINDOW_STYLE.WS_DLGFRAME;

			var newStyle = (_originalStyle & ~(nint)stripMask) |
				(nint)((long)WINDOW_STYLE.WS_CHILD | (long)WINDOW_STYLE.WS_VISIBLE);
			PInvoke.SetWindowLongPtr(fdm, WINDOW_LONG_PTR_INDEX.GWL_STYLE, newStyle);

			_fdmHwnd = fdm;
			UpdateBounds(force: true);
			return PInvoke.IsWindow(fdm);
		}

		private void StartTimers()
		{
			_monitorTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
			_monitorTimer.Tick -= MonitorTimer_Tick;
			_monitorTimer.Tick += MonitorTimer_Tick;
			_monitorTimer.Start();

			_boundsTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
			_boundsTimer.Tick -= BoundsTimer_Tick;
			_boundsTimer.Tick += BoundsTimer_Tick;
			_boundsTimer.Start();
		}

		private void BoundsTimer_Tick(object? sender, object e)
		{
			if (_isLoaded && _isEmbedded)
				UpdateBounds();
		}

		private void MonitorTimer_Tick(object? sender, object e)
		{
			if (!_isEmbedded || _fdmHwnd == HWND.Null)
				return;

			if (PInvoke.IsWindow(_fdmHwnd))
				return;

			_monitorTimer?.Stop();
			Cleanup(restoreFdm: false);
			ShowPlaceholder(Strings.FdmTabClosed.GetLocalizedResource(), isLoading: false, showRetry: true);
		}

		private void UpdateBounds(bool force = false)
		{
			if (_hostHwnd == HWND.Null || HostPanel.ActualWidth < 1 || HostPanel.ActualHeight < 1)
				return;

			var root = XamlRoot;
			if (root is null)
				return;

			var scale = root.RasterizationScale;
			var origin = HostPanel.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
			var x = (int)Math.Round(origin.X * scale);
			var y = (int)Math.Round(origin.Y * scale);
			var width = Math.Max(1, (int)Math.Round(HostPanel.ActualWidth * scale));
			var height = Math.Max(1, (int)Math.Round(HostPanel.ActualHeight * scale));

			if (!force && x == _lastX && y == _lastY && width == _lastWidth && height == _lastHeight)
				return;

			_lastX = x;
			_lastY = y;
			_lastWidth = width;
			_lastHeight = height;

			// A WinUI 3 window renders through a DesktopChildSiteBridge sibling. Keep the host above that bridge.
			PInvoke.SetWindowPos(_hostHwnd, HWND.Null, x, y, width, height, SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
			if (_fdmHwnd != HWND.Null)
				PInvoke.SetWindowPos(_fdmHwnd, HWND.Null, 0, 0, width, height, SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
		}

		private void ShowPlaceholder(string message, bool isLoading, bool showRetry)
		{
			PlaceholderPanel.Visibility = Visibility.Visible;
			StatusTextBlock.Text = message;
			LoadingRing.IsActive = isLoading;
			LoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
			RetryButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
		}

		private void Cleanup(bool restoreFdm)
		{
			if (_cleanupDone)
				return;

			_cleanupDone = true;
			_isEmbedded = false;
			ClearOwnerProcess();
			_monitorTimer?.Stop();
			_boundsTimer?.Stop();
			MainWindow.Instance.Closed -= MainWindow_Closed;

			// Detach Free Download Manager before the host is destroyed, otherwise the child window is destroyed too.
			if (_fdmHwnd != HWND.Null && PInvoke.IsWindow(_fdmHwnd))
			{
				PInvoke.SetWindowLongPtr(_fdmHwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE, _originalStyle);
				PInvoke.SetParent(_fdmHwnd, HWND.Null);

				if (restoreFdm)
				{
					var width = _originalRect.right - _originalRect.left;
					var height = _originalRect.bottom - _originalRect.top;
					if (width > 0 && height > 0)
					{
						var x = _originalRect.left;
						var y = _originalRect.top;

						// FDM starts at the top-left corner when the tab opens it, so center it on restore.
						if (x <= 0 && y <= 0)
						{
							try
							{
								var workArea = DisplayArea.GetFromWindowId(MainWindow.Instance.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
								x = workArea.X + Math.Max(0, (workArea.Width - width) / 2);
								y = workArea.Y + Math.Max(0, (workArea.Height - height) / 2);
							}
							catch
							{
								x = 80;
								y = 80;
							}
						}

						PInvoke.SetWindowPos(_fdmHwnd, HWND.Null, x, y, width, height,
							SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
					}
					PInvoke.ShowWindow(_fdmHwnd, SHOW_WINDOW_CMD.SW_SHOW);
				}
			}

			if (_hostHwnd != HWND.Null)
			{
				PInvoke.ShowWindow(_hostHwnd, SHOW_WINDOW_CMD.SW_HIDE);
				PInvoke.DestroyWindow(_hostHwnd);
				_hostHwnd = HWND.Null;
			}

			_fdmHwnd = HWND.Null;
		}
	}
}
