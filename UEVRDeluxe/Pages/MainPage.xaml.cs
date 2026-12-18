#region Usings
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Threading.Tasks;
using UEVRDeluxe.Code;
using UEVRDeluxe.Common;
using UEVRDeluxe.ViewModels;
using Windows.ApplicationModel.UserDataTasks;
#endregion

namespace UEVRDeluxe.Pages;

public sealed partial class MainPage : Page, IDisposable {
	readonly MainPageVM VM = new();

	#region * Init
	public MainPage() {
		this.InitializeComponent();

		// Initialize the DispatcherTimer
		hotKeyCheckTimer = new();
		hotKeyCheckTimer.Interval = TimeSpan.FromMilliseconds(300); // Adjust the interval as needed
		hotKeyCheckTimer.Tick += HotKeyCheckTimer_Tick;
	}

	void GameIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e) {
		var image = (Image)sender;
		image.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/GenericGameLogo.jpg"));
	}

	protected override void OnNavigatingFrom(NavigatingCancelEventArgs e) {
		base.OnNavigatingFrom(e);

		Logger.Log.LogTrace("MainPage Timer stopped");
		hotKeyCheckTimer?.Stop();
	}

	async void Page_Loaded(object sender, RoutedEventArgs e) {
		try {
			VM.IsLoading = true; VM.PleaseWaitVisible = Visibility.Visible;
			await Task.Delay(60);  // Give the UI a chance to update

			await CheckVersionAsync();

			InitSort();

			allGames = await GameStoreManager.FindAllUEVRGamesAsync(false);
			VM.Games = new System.Collections.ObjectModel.ObservableCollection<GameInstallation>();
			VM.PleaseWaitVisible = Visibility.Collapsed;
			SortGames();

			// Auto-Launch game?
			string launchId = App.ConsumeLaunchGameId();
			if (!string.IsNullOrWhiteSpace(launchId)) {
				var gameToLaunch = allGames?.FirstOrDefault(g => g.ID == launchId);

				if (gameToLaunch != null) {
					Logger.Log.LogInformation($"Auto-launching game {gameToLaunch.Name} ({launchId}) from command line");

					VM.IsLoading = false;
					Frame.Navigate(typeof(GamePage), new GameNavigationArgs { Game = gameToLaunch, AutoLaunch = true });

					return;
				} else {
					Logger.Log.LogWarning($"Launch argument game not found: {launchId}");
				}
			}

			// Check if hardware scheduling is enabled and warn the user
			var warnings = new List<string>();

			if (SystemInfo.IsHardwareSchedulingEnabled())
				warnings.Add("Consider disabling 'Hardware Accelerated GPU Scheduling' in your Windows 'Graphics settings', only if you experience issues in games");

			if (OpenXRManager.IsOpenXRToolkitEnabled())
				warnings.Add("OpenXR Toolkit is active. Uninstall or disable it if you experience issues.");

			if (warnings.Any()) VM.Warning = string.Join("\n", warnings);

			hotKeyCheckTimer.Start();

			// Since we got multiple UEVR backends, this may take a few seconds.
			_ = Task.Run(async () => {
				try {
					bool allUEVRLatest = await Injector.CheckAllUEVRBackendLatestAsync();
					DispatcherQueue.TryEnqueue(() => {
						if (disposed) return;
						VM.UEVRBackendsLabel = MainPageVM.UEVR_BACKEND_LABEL
							+ " " + (allUEVRLatest ? "(all up to date)" : "- New versions available");
					});
				} catch (Exception ex) {
					Logger.Log.LogError(ex, "Failed to determine UEVR backend update status");
				}
			});
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Startup");
		} finally {
			VM.PleaseWaitVisible = Visibility.Collapsed;
		}

		VM.IsLoading = false;
		gvGames.Focus(FocusState.Programmatic);  // WinUI selects links otherwise
	}
	#endregion

	#region * Link Handler
	void NavigateAdminPage(object sender, RoutedEventArgs e)
		=> Frame.Navigate(typeof(AdminPage), null, new DrillInNavigationTransitionInfo());

	void NavigateAllProfilesPage(object sender, RoutedEventArgs e)
		=> Frame.Navigate(typeof(AllProfilesPage), null, new DrillInNavigationTransitionInfo());

	void NavigateSettingsPage(object sender, RoutedEventArgs e)
		=> Frame.Navigate(typeof(SettingsPage), null, new DrillInNavigationTransitionInfo());

	void GamesView_ItemClick(object sender, ItemClickEventArgs e)
		=> Frame.Navigate(typeof(GamePage), e.ClickedItem,
			new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });

	/// <summary>Play button on a tile: opens the game page and starts it like a desktop shortcut does
	/// (launch + inject, launch only for late injection, or inject if already running - as the profile says)</summary>
	void QuickLaunch_Click(object sender, RoutedEventArgs e) {
		var element = (FrameworkElement)sender;
		if ((element.Tag ?? element.DataContext) is not GameInstallation game) return;

		Logger.Log.LogInformation($"Quick launch {game.Name}");
		Frame.Navigate(typeof(GamePage), new GameNavigationArgs { Game = game, AutoLaunch = true },
			new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
	}

	void UEVRBackends_Click(object sender, RoutedEventArgs e)
	=> Frame.Navigate(typeof(UEVRBackendsPage), null,
		new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });

	#endregion

	#region CheckVersionAsync
	async Task CheckVersionAsync() {
		const double DAYS_BETWEEN_CHECKS = 1.0;
		const string KEY_LAST_UPDATE_CHECK = "LastUpdateCheckUTC";
		const string FORMAT_LAST_UPDATE_CHECK = "yyyyMMddHHmm";

		if (string.IsNullOrWhiteSpace(CompiledSecret.AUTOUPDATE_URL)) return;  // disabled e.g. for DEBUG

		try {
			// Get Settings from config
			DateTime? lastUpdateCheckUtc = null;

			string settingsVal = AppUserSettings.Read(KEY_LAST_UPDATE_CHECK);

			if (!string.IsNullOrEmpty(settingsVal)) {
				lastUpdateCheckUtc = DateTime.ParseExact(settingsVal, FORMAT_LAST_UPDATE_CHECK, CultureInfo.InvariantCulture);
			}

			var utcNow = DateTime.UtcNow;
			if (!lastUpdateCheckUtc.HasValue || utcNow.Subtract(lastUpdateCheckUtc.Value).TotalDays > DAYS_BETWEEN_CHECKS) {
				Logger.Log.LogInformation("Starting version check");

				// Short timeout, since the user will thing the app hangs otherwise
				using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) }) {
					var autoupdate = await client.GetFromJsonAsync<Autoupdate>(CompiledSecret.AUTOUPDATE_URL);
					if (autoupdate != null) {
						AppUserSettings.Write(KEY_LAST_UPDATE_CHECK, utcNow.ToString(FORMAT_LAST_UPDATE_CHECK));

						if (new Version(autoupdate.Version).CompareTo(Assembly.GetExecutingAssembly().GetName().Version) > 0) {
							var dialogResult = await new ContentDialog {
								Title = "Update available",
								PrimaryButtonText = "Yes",
								CloseButtonText = "No",
								XamlRoot = this.XamlRoot,
								Content = ($"An update of UEVR Easy Injector is available. Would you like to download the update now?\n{autoupdate.ReleaseNotes}").Trim()
							}.ShowAsync();

							if (dialogResult == ContentDialogResult.Primary)
								await Windows.System.Launcher.LaunchUriAsync(new Uri(autoupdate.WebURL));
						}
					}
				}
			}
		} catch (Exception ex) {
			// Gracefully ignore
			Logger.Log.LogCritical(ex, "Cannot check version");
		}
	}
	#endregion

	#region Rescan
	async void Rescan_Click(object sender, RoutedEventArgs e) {
		try {
			VM.IsLoading = true;
			VM.PleaseWaitVisible = Visibility.Visible;
			await Task.Delay(60);  // Give the UI a chance to update

			InitSort();
			VM.Games.Clear();
			allGames = await GameStoreManager.FindAllUEVRGamesAsync(true);
			VM.PleaseWaitVisible = Visibility.Collapsed;
			SortGames();

			await new ContentDialog {
				Title = "Rescan finished", CloseButtonText = "OK", XamlRoot = this.XamlRoot,
				Content = "Newly installed Steam game missing? Shut down Steam, restart it, and rescan. Alternatively, you can reboot your system, start Steam, and then start UEVR Easy."
			}.ShowAsync();
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Rescan");
		} finally {
			VM.PleaseWaitVisible = Visibility.Collapsed;
		}

		VM.IsLoading = false;
	}
	#endregion

	#region * Sorting
	static string sortBy = "recent";  // static so it survives back and forth

	void InitSort() {
		InitHideVR();
		if (sortBy == "recent") rbSortRecent.IsChecked = true;
		else rbSortName.IsChecked = true;
	}
	void SortRecentChecked(object sender, RoutedEventArgs e) { sortBy = "recent"; SortGames(); }
	void SortNameChecked(object sender, RoutedEventArgs e) { sortBy = "name"; SortGames(); }

	/// <summary>Filters (VR games) and sorts all games into the displayed list</summary>
	void SortGames() {
		if (VM.Games == null || allGames == null) return;

		Debug.WriteLine("Sort by " + sortBy);

		bool hideVR = AppUserSettings.HideVRGames;
		int vrCount = allGames.Count(g => g.IsVR);
		VM.HideVRLabel = vrCount > 0 ? $"Hide VR games ({vrCount})" : "Hide VR games";

		IEnumerable<GameInstallation> visible = hideVR ? allGames.Where(g => !g.IsVR) : allGames;

		List<GameInstallation> sortedList;
		if (sortBy == "recent")
			sortedList = visible.OrderByDescending(g => g.LastPlayed ?? new DateTime()).ThenBy(g => g.Name).ToList();
		else
			sortedList = visible.OrderBy(g => g.Name).ToList();

		// Do NOT recreate the ObservableCollection
		VM.Games.Clear();
		foreach (var game in sortedList) VM.Games.Add(game);
	}
	#endregion

	#region * VR filter
	/// <summary>All found games, including the hidden VR ones</summary>
	List<GameInstallation> allGames;
	bool initializingHideVR;

	void InitHideVR() {
		initializingHideVR = true;
		cbHideVR.IsChecked = AppUserSettings.HideVRGames;
		initializingHideVR = false;
	}

	void HideVRChanged(object sender, RoutedEventArgs e) {
		if (initializingHideVR) return;
		AppUserSettings.HideVRGames = cbHideVR.IsChecked == true;
		SortGames();
	}
	#endregion

	#region * HotKey for quicklaunch
	DispatcherTimer hotKeyCheckTimer;

	void HotKeyCheckTimer_Tick(object sender, object e) {
		if (MainWindow.HotkeyEvent.IsSet) {
			MainWindow.HotkeyEvent.Reset();
			Logger.Log.LogDebug("Hotkey pressed");

			// Try to the the EXE of the foreground window (presuably the game)
			IntPtr hWnd = Win32.GetForegroundWindow();
			if (hWnd == IntPtr.Zero) {
				Logger.Log.LogWarning("No foreground window");
				return;
			}

			Win32.GetWindowThreadProcessId(hWnd, out uint processId);
			IntPtr hProcess = Win32.OpenProcess(ProcessAccessFlags.QUERY_INFORMATION | ProcessAccessFlags.VM_READ, false, processId);
			if (hProcess == IntPtr.Zero) {
				Logger.Log.LogWarning("Cannot find process");
				return;
			}

			char[] buffer = new char[512];
			Win32.GetModuleBaseName(hProcess, IntPtr.Zero, buffer, buffer.Length);

			Win32.CloseHandle(hProcess);

			string exeName = new string(buffer).TrimEnd('\0');
			if (string.IsNullOrEmpty(exeName)) {
				Logger.Log.LogWarning("Cannot find EXE name");
				return;
			}

			exeName = Path.GetFileNameWithoutExtension(exeName);
			Logger.Log.LogDebug($"Foreground EXE: {exeName}");

			var foundGames = (allGames ?? []).Where(g => string.Equals(g.EXEName, exeName, StringComparison.OrdinalIgnoreCase));
			if (foundGames.Count() != 1) {
				Logger.Log.LogWarning($"{foundGames.Count()} games found, nothing to call");
				return;
			}

			hotKeyCheckTimer.Stop(); // so it doesn't pick the hotkey up
			MainWindow.HotkeyEvent.Set();  // so the next page will pick it up
			Frame.Navigate(typeof(GamePage), foundGames.First(), new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
		}
	}
	#endregion

	bool TryHandleAutoLaunch() {
		string launchId = App.ConsumeLaunchGameId();
		if (string.IsNullOrWhiteSpace(launchId) || allGames == null) return false;

		var gameToLaunch = allGames.FirstOrDefault(g => string.Equals(g.ID, launchId, StringComparison.OrdinalIgnoreCase));
		if (gameToLaunch == null) {
			Logger.Log.LogWarning($"Launch argument game not found: {launchId}");
			return false;
		}

		Logger.Log.LogInformation($"Auto-launching game {gameToLaunch.Name} ({launchId}) from command line");

		Frame.Navigate(typeof(GamePage), new GameNavigationArgs { Game = gameToLaunch, AutoLaunch = true });
		return true;
	}

	#region * Dispose
	bool disposed = false;
	void IDisposable.Dispose() => disposed = true;
	#endregion
}
