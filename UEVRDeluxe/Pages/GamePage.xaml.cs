#region Usings
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UEVRDeluxe.Code;
using UEVRDeluxe.Common;
using UEVRDeluxe.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using Windows.System;
using System.Runtime.InteropServices;
#endregion

namespace UEVRDeluxe.Pages;

public class GameNavigationArgs {
	public GameInstallation Game { get; set; }
	public bool AutoLaunch { get; set; }
}

public sealed partial class GamePage : Page {
	readonly GamePageVM VM = new();
	VoiceCommandRecognizer speechRecognizer;

	bool autoLaunchRequested;
	bool autoLaunchTriggered;  // prevents multiple auto-launches

	ShortcutHandler shortcutHandler;

	#region * Init
	public GamePage() {
		this.InitializeComponent();
		this.Loaded += Page_Loaded;

		// Initialize the DispatcherTimer
		hotKeyCheckTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
		hotKeyCheckTimer.Tick += HotKeyCheckTimer_Tick;
	}

	protected override void OnNavigatedTo(NavigationEventArgs e) {
		base.OnNavigatedTo(e);

		if (e.Parameter is GameNavigationArgs navArgs) {
			VM.GameInstallation = navArgs.Game;
			autoLaunchRequested = navArgs.AutoLaunch;
		} else {
			VM.GameInstallation = e.Parameter as GameInstallation;
			autoLaunchRequested = false;
		}

		shortcutHandler = new ShortcutHandler(Environment.ProcessPath,
			$"/launch:{VM.GameInstallation.ID}", $"UEVR Easy - {VM.GameInstallation.Name}");
		VM.ShortcutExists = shortcutHandler.GetExists();
	}

	protected override void OnNavigatingFrom(NavigatingCancelEventArgs e) {
		base.OnNavigatingFrom(e);

		Logger.Log.LogTrace("GamePage Timer stopped");
		hotKeyCheckTimer?.Stop();

		speechRecognizer?.Stop();
		speechRecognizer = null;

		MediaDevice.DefaultAudioCaptureDeviceChanged -= MediaDevice_DefaultAudioCaptureDeviceChanged;
	}

	async void Page_Loaded(object sender, RoutedEventArgs e) {
		try {
			VM.IsLoading = true;

			Logger.Log.LogTrace($"Opening games page {VM?.GameInstallation?.Name}");

			VM.LocalProfile = LocalProfile.FromUnrealVRProfile(VM.GameInstallation.EXEName);

			VM.CurrentUEVRNightlyNumber = Injector.GetInstalledUEVRNightlyNumber();

			await PageHelpers.RefreshDescriptionAsync(webViewDescription, VM.LocalProfile?.DescriptionMD, ActualTheme == ElementTheme.Dark);

			VM.CurrentOpenXRRuntime = OpenXRManager.GetAllRuntimes()?.FirstOrDefault(r => r.IsDefault)?.Name ?? "( undefined )";

			VM.LinkProtocol = AppUserSettings.LinkProtocol;

			hotKeyCheckTimer.Start();

			MediaDevice.DefaultAudioCaptureDeviceChanged += MediaDevice_DefaultAudioCaptureDeviceChanged;
			string defaultAudioInputDeviceId = MediaDevice.GetDefaultAudioCaptureId(AudioDeviceRole.Default);
			DisplayAudioDevice(defaultAudioInputDeviceId);

			VM.IsLoading = false;
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Load profile error");
		}

		// WinUI selects links otherwise
		if (VM.LocalProfile == null)
			btnEdit.Focus(FocusState.Programmatic);
		else
			btnLaunch.Focus(FocusState.Programmatic);  // WInUI selects links otherwise

		if (autoLaunchRequested && !autoLaunchTriggered) {
			autoLaunchTriggered = true;

			if (VM.LocalProfile != null)
				DispatcherQueue.TryEnqueue(() => Launch_Click(btnLaunch, null));
			else
				Logger.Log.LogWarning("Auto-launch requested but no local profile found; skipping");
		}
	}
	#endregion

	#region Search
	async void Search_Click(object sender, RoutedEventArgs e) {
		try {
			VM.IsLoading = true;

			var profileMetas = new ObservableCollection<ProfileMeta>(await AzureManager.SearchProfilesAsync(VM.GameInstallation.EXEName, true));
			if (profileMetas.Count == 0) {
				VM.SearchEnabled = false;  // So he does not hit again, causing costs
				throw new Exception("No compatible profiles found in our database. "
					+ "Just press 'Create Profile' to build one yourself.");
			}

			Frame.Navigate(typeof(DownloadProfilePage), new DownloadProfilePageArgs {
				GameEXEPath = VM.GameInstallation.EXEPath, ProfileMetas = profileMetas
			}, new DrillInNavigationTransitionInfo());

			VM.IsLoading = false;
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Search online error");
		}
	}
	#endregion

	#region Launch
	bool shouldStop;

	void OnInjectRequested() => Launch_Click(this, null);

	async void Launch_Click(object sender, RoutedEventArgs e) {
		try {
			if (VM.EnableVoiceCommands && Win32.IsUserAnAdmin())
				throw new Exception("Restart UEVR Easy without administrator privileges to use voice commands");

			#region Pre-Check the non-Praydog backends are downloaded
			if (VM.LocalProfile.Meta != null) {
				string installedVersion = VM.LocalProfile.Meta.UEVRBackendName switch {
					UEVRBackendConstants.BACKEND_NAME_JOEYHODGE => Injector.GetInstalledUEVRJoeyHodgeName(),
					UEVRBackendConstants.BACKEND_NAME_PUREDARK_NIGHTLY => Injector.GetInstalledUEVRPureDarkName(),
					UEVRBackendConstants.BACKEND_NAME_PUREDARK_JOEYHODGE => Injector.GetInstalledUEVRPureDarkName(),
					UEVRBackendConstants.BACKEND_NAME_DORTAMUR => Injector.GetInstalledUEVRDortamurName(),
					UEVRBackendConstants.BACKEND_NAME_LETMEINVR => Injector.GetInstalledUEVRLetMeInVRName(),
					_ => UEVRBackendConstants.BACKEND_FOLDER_PRAYDOG
				};

				if (installedVersion == null)
					throw new Exception($"Please install the UEVR backend \"{VM.LocalProfile.Meta.UEVRBackendName}\" needed by this profile first.\nUse the \"UEVR Backends\" button on the home page.");
			}
			#endregion

			shouldStop = false;
			VM.IsRunning = true; hotKeyCheckTimer?.Stop();
			await Task.Delay(60);  // Allow UI to update

			await VM.LocalProfile.ResetConfigAsync();

			#region Setup voice recognition
			if (VM.EnableVoiceCommands) {
				// might already be started by the first launch on late injection
				if (speechRecognizer == null) {
					VM.StatusMessage = "Starting voice recognition...";
					speechRecognizer = new();
					speechRecognizer.InjectRequested += OnInjectRequested;
					speechRecognizer.Start(VM.GameInstallation.EXEName);
				}
			} else {
				speechRecognizer?.Stop();
				speechRecognizer = null;
			}

			AppUserSettings.EnableVoiceCommands = VM.EnableVoiceCommands;
			AppUserSettings.LinkProtocol = VM.LinkProtocol;
			#endregion

			#region Launch process and wait
			var gameProcess = Injector.FindInjectableProcess(VM.GameInstallation.EXEName);

			if (gameProcess == null) {
				VM.StatusMessage = "Game not started yet. Launching...";

				var psi = new ProcessStartInfo { UseShellExecute = true };

				string launchCmd = VM.GameInstallation.ShellLaunchPath;
				// launchCmd is always provided; try to handle URIs and executable+args robustly
				if (Uri.TryCreate(launchCmd, UriKind.Absolute, out var launchUri) &&
					!string.Equals(launchUri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase)) {
					// Non-file URI schemes (steam://, ms-settings:, http(s)://, etc.)
					psi.FileName = launchCmd;
				} else {
					// Parse command line into arguments using Windows API for correctness
					var (exe, args) = SplitExeAndArgs(launchCmd);

					if (!string.IsNullOrEmpty(exe)) {
						psi.FileName = exe;
						foreach (string a in args ?? Array.Empty<string>()) psi.ArgumentList.Add(a);

						// PureDarkss DLLs needs -dx12 to ensure it runs in DX12 mode, otherwise it will crash on injection
						if ((VM.LocalProfile.Meta.UEVRBackendName == UEVRBackendConstants.BACKEND_NAME_PUREDARK_JOEYHODGE 
							|| VM.LocalProfile.Meta.UEVRBackendName == UEVRBackendConstants.BACKEND_NAME_PUREDARK_NIGHTLY)
							&& !psi.ArgumentList.Contains("-dx11", StringComparer.OrdinalIgnoreCase) && !psi.ArgumentList.Contains("-dx12", StringComparer.OrdinalIgnoreCase)) {
							psi.ArgumentList.Add("-dx12");  // has no effect if the game was not packaged with DX12 support
						}
					} else {
						// fallback
						psi.FileName = launchCmd;
					}
				}

				Logger.Log.LogInformation($"Launching game with command: {psi.FileName} and args: {string.Join(" ", psi.ArgumentList.ToArray() ?? Array.Empty<string>())}");
				Process.Start(psi);

				if (VM.LocalProfile?.Meta?.LateInjection == true) {
					VM.StatusMessage = "Inject manually while already in the 3D game, here or with Ctrl+Alt+U";
					VM.IsGameProcessRunning = true;

					await Task.Delay(5000);  // so it does not look like it failed immediately. Afterwards the time will take care
					return;
				}

				VM.StatusMessage = "Waiting for launched game to start...";

				int delayBeforeInjectionSec = AppUserSettings.GetDelayBeforeInjectionSec();

				DateTime? runningSinceUtc = null;
				do {
					gameProcess = Injector.FindInjectableProcess(VM.GameInstallation.EXEName);
					if (gameProcess != null) {
						if (runningSinceUtc == null) {
							VM.StatusMessage = $"Game started. Waiting {delayBeforeInjectionSec} seconds before injection.";
							runningSinceUtc = DateTime.UtcNow;
						}
					} else runningSinceUtc = null;  // In case it crashed on start or something

					await Task.Delay(300);

					if (shouldStop) return;  // if the user cancelled
				} while (runningSinceUtc == null || DateTime.UtcNow.Subtract(runningSinceUtc.Value).TotalSeconds < delayBeforeInjectionSec);
			} else VM.StatusMessage = "Game already running, injecting...";
			#endregion

			VM.StatusMessage = "Focussing game window...";
			Win32.SwitchToThisWindow(gameProcess.MainWindowHandle, true);
			gameProcess.WaitForInputIdle(100);

			string uevrBackendFolder = VM.LocalProfile.Meta.UEVRBackendName switch {
				UEVRBackendConstants.BACKEND_NAME_JOEYHODGE => UEVRBackendConstants.BACKEND_FOLDER_JOEYHODGE,
				UEVRBackendConstants.BACKEND_NAME_PUREDARK_NIGHTLY => UEVRBackendConstants.BACKEND_FOLDER_PUREDARK_NIGHTLY,
				UEVRBackendConstants.BACKEND_NAME_PUREDARK_JOEYHODGE => UEVRBackendConstants.BACKEND_FOLDER_PUREDARK_JOEYHODGE,
				UEVRBackendConstants.BACKEND_NAME_DORTAMUR => UEVRBackendConstants.BACKEND_FOLDER_DORTAMUR,
				UEVRBackendConstants.BACKEND_NAME_LETMEINVR => UEVRBackendConstants.BACKEND_FOLDER_LETMEINVR,
				_ => UEVRBackendConstants.BACKEND_FOLDER_PRAYDOG
			};

			#region Nullify plugins
			if (VM.LocalProfile.Meta.NullifyPlugins) {
				VM.StatusMessage = "Nullifying VR plugins...";

				string nullifierPath = Path.Combine(uevrBackendFolder, "UEVRPluginNullifier.dll");
				IntPtr nullifierBase = Injector.InjectDllFindBase(gameProcess.Id, nullifierPath);
				if (nullifierBase.ToInt64() < 0) throw new Exception("Failed to inject nullifier DLL");

				Injector.CallFunctionNoArgs(gameProcess.Id, nullifierPath, nullifierBase, "nullify");
			}
			#endregion

			VM.StatusMessage = "Injecting protocol DLL...";
			Injector.InjectDll(gameProcess.Id, Path.Combine(uevrBackendFolder, VM.LinkProtocol_XR ? "openxr_loader.dll" : "openvr_api.dll"));

			string uevrDllPath = Path.Combine(uevrBackendFolder, UEVRBackendConstants.BACKEND_DLL_NAME);

			VM.StatusMessage = $"Injecting backend DLL {uevrDllPath}...";

			Injector.InjectDll(gameProcess.Id, uevrDllPath);

			// Stop voice commands
			if (speechRecognizer != null) {
				speechRecognizer.InjectRequested -= OnInjectRequested;
			}

			VM.StatusMessage = "Game is running! You may see a black screen while intro movies play. The UEVR in-game window will open. Press 'Ins' on the keyboard or press both controller thumbsticks to close it.";

			while (!shouldStop) {
				await Task.Delay(800);

				var data = SharedMemory.GetData();

				if (data != null) {
					if (data.Value.signalFrontendConfigSetup) {
						// UEVR sends updated to the config. We don't use it, just acknowledge it
						SharedMemory.SendCommand(SharedMemory.Command.ConfigSetupAcknowledged);
					}
				} else {
					shouldStop = true;
				}
			}

			if (!gameProcess.HasExited) {
				// if the user cancelled
				VM.StatusMessage = "Stopping game...";

				gameProcess.WaitForInputIdle(100);

				SharedMemory.SendCommand(SharedMemory.Command.Quit);

				if (!gameProcess.WaitForExit(3000)) {
					VM.StatusMessage = "Game did not close properly. Killing it...";
					gameProcess.Kill();
				}
			}

			speechRecognizer?.Stop(); speechRecognizer = null;

			VM.StatusMessage = "Game stopped";
		} catch (Exception ex) {
			VM.StatusMessage += $" - {ex.Message}";

			await new ContentDialog {
				Title = "UEVR Easy Injector", Content = ex.Message, CloseButtonText = "OK", XamlRoot = this.XamlRoot
			}.ShowAsync();

			speechRecognizer?.Stop(); speechRecognizer = null;
		} finally {
			hotKeyCheckTimer?.Start();
			VM.IsRunning = false;
		}

		// So the next game may be started
		if (wasCalledViaHotKey.HasValue && wasCalledViaHotKey.Value) Frame.GoBack();
	}
	#endregion

	#region Stop
	void Stop_Click(object sender, RoutedEventArgs e) {
		VM.StatusMessage = "Stopping game...";
		shouldStop = true;
	}
	#endregion

	#region * HotKey/Timer
	readonly DispatcherTimer hotKeyCheckTimer;

	/// <summary>The first tick decides if a hotkey was passed through</summary>
	bool? wasCalledViaHotKey = null;

	void HotKeyCheckTimer_Tick(object sender, object e) {
		if (MainWindow.HotkeyEvent.IsSet) {
			MainWindow.HotkeyEvent.Reset();

			if (!VM.IsRunning && VM.LocalProfile != null) {
				if (!wasCalledViaHotKey.HasValue) wasCalledViaHotKey = true;
				OnInjectRequested();
			}
		} else if (!wasCalledViaHotKey.HasValue) {
			wasCalledViaHotKey = false;
		} else {
			var gameProcess = Injector.FindInjectableProcess(VM.GameInstallation.EXEName);
			VM.IsGameProcessRunning = gameProcess != null && !gameProcess.HasExited;
		}
	}
	#endregion

	#region * Voice commands
	async void NavigateVoiceCommandsPage(object sender, RoutedEventArgs e) {
		if (Win32.IsUserAnAdmin()) {
			await new ContentDialog {
				Title = "UEVR", Content = "Restart UEVR Easy without administrator privileges to use voice commands",
				CloseButtonText = "OK", XamlRoot = this.XamlRoot
			}.ShowAsync();
			return;
		}

		Frame.Navigate(typeof(EditVoiceCommandsPage), VM.GameInstallation.EXEName, new DrillInNavigationTransitionInfo());
	}
	async void OpenWinAudio_Click(object sender, RoutedEventArgs e) {
		await Launcher.LaunchUriAsync(new Uri("ms-settings:sound"));
	}

	void MediaDevice_DefaultAudioCaptureDeviceChanged(object sender, DefaultAudioCaptureDeviceChangedEventArgs args)
		=> DispatcherQueue.TryEnqueue(() => DisplayAudioDevice(args.Id));

	void DisplayAudioDevice(string deviceID) {
		if (!string.IsNullOrEmpty(deviceID)) {
			var deviceInformation = DeviceInformation.CreateFromIdAsync(deviceID).AsTask().Result;
			VM.DefaultInputDeviceName = deviceInformation?.Name ?? "Unknown Device";

			VM.EnableVoiceCommands = AppUserSettings.EnableVoiceCommands
				&& File.Exists(VoiceCommandProfile.GetFilePath(VM.GameInstallation.EXEName))
				&& !Win32.IsUserAnAdmin();
		} else {
			VM.DefaultInputDeviceName = "( no default audio input )";
			VM.EnableVoiceCommands = false;
		}
	}
	#endregion

	#region * Shortcut commands
	async void CreateShortcut_Click(object sender, RoutedEventArgs e) {
		try {
			shortcutHandler.CreateOrReplace();
			VM.ShortcutExists = shortcutHandler.GetExists();

			await new ContentDialog {
				Title = "Desktop shortcut created",
				CloseButtonText = "OK",
				XamlRoot = this.XamlRoot,
				Content = "A desktop shortcut to launch this game directly has been created."
			}.ShowAsync();
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Create shortcut error");
		}
	}

	async void DeleteShortcut_Click(object sender, RoutedEventArgs e) {
		try {
			shortcutHandler.Delete();
			VM.ShortcutExists = shortcutHandler.GetExists();
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Remove shortcut error");
		}
	}
	#endregion

	#region CopySupportInfo
	async void CopySupportInfo_Click(object sender, RoutedEventArgs args) {
		var sbInfo = new StringBuilder();
		sbInfo.AppendLine($"Game: {VM.GameInstallation.Name} [{VM.GameInstallation.EXEName}]");
		sbInfo.Append($"Profile: ");

		if (VM.LocalProfile?.Meta == null) {
			sbInfo.AppendLine("( Free profile )");
		} else {
			sbInfo.AppendLine(
				($"{VM.LocalProfile.Meta.ModifiedDate:yyyy-MM-dd} by {VM.LocalProfile.Meta.AuthorName}: {VM.LocalProfile.Meta.Remarks}").TrimEnd([' ', ':']));
		}

		DateTime? lastModified = VM.LocalProfile.GetConfigFileLastModified();
		if (lastModified.HasValue) sbInfo.AppendLine($"Config.txt last modified: {lastModified.Value.ToString("yyyy-MM-dd")}");

		sbInfo.AppendLine($"UEVR Backend version: {Injector.GetInstalledUEVRNightlyNumber()}");
		sbInfo.AppendLine("HW Scheduling: " + (SystemInfo.IsHardwareSchedulingEnabled() ? "Enabled" : "Disabled"));

		var installedGPUs = SystemInfo.GetInstalledGPUs();
		sbInfo.AppendLine("GPUs: " + string.Join(", ", installedGPUs));

		sbInfo.AppendLine("OpenXR Toolkit: " + (OpenXRManager.IsOpenXRToolkitEnabled() ? "Enabled" : "Disabled"));

		sbInfo.AppendLine("Installed OpenXR Runtimes:");
		var runtimes = OpenXRManager.GetAllRuntimes();
		foreach (var runtime in runtimes.OrderByDescending(r => r.IsDefault))
			sbInfo.AppendLine($"- {runtime.Name}{(runtime.IsDefault ? " [DEFAULT]" : "")}");

		var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
		dp.SetText(sbInfo.ToString());
		Clipboard.SetContent(dp);

		await new ContentDialog {
			Title = "UEVR", Content = "Support info copied to clipboard. Paste it on Discord Flatscreen 2 VR Modding Community along with your question.", CloseButtonText = "OK", XamlRoot = this.XamlRoot
		}.ShowAsync();
	}
	#endregion

	#region * Profile commands
	void Edit_Click(object sender, RoutedEventArgs e)
		=> Frame.Navigate(typeof(EditProfilePage), VM.GameInstallation, new DrillInNavigationTransitionInfo());

	async void OpenUEVRProfileRoot_Click(object sender, RoutedEventArgs e) {
		try {
			string profileRoot = LocalProfile.GetDirectoryName(null);
			if (!Directory.Exists(profileRoot)) Directory.CreateDirectory(profileRoot);

			var startInfo = new ProcessStartInfo {
				FileName = "explorer.exe",
				Arguments = profileRoot,
				UseShellExecute = true,
			};
			Process.Start(startInfo);
		} catch (Exception ex) {
			await VM.HandleExceptionAsync(this.XamlRoot, ex, "Open folder error");
		}
	}
	#endregion

	void NavigateSettingsPage(object sender, RoutedEventArgs e)
		=> Frame.Navigate(typeof(SettingsPage), null, new DrillInNavigationTransitionInfo());

	void Back_Click(object sender, RoutedEventArgs e) { if (!VM.IsRunning) Frame.GoBack(); }

	#region * Command line path helpers
	/// <summary>Robust helper to split an executable path (possibly quoted) from arguments using CommandLineToArgvW</summary>
	static (string exe, string[] args) SplitExeAndArgs(string commandLine) {
		if (string.IsNullOrWhiteSpace(commandLine)) return (null, Array.Empty<string>());
		int argc;
		IntPtr argv = Win32.CommandLineToArgv(commandLine, out argc);
		if (argv == IntPtr.Zero || argc == 0) return (commandLine, Array.Empty<string>());

		try {
			var parts = new string[argc];
			for (int i = 0; i < argc; i++) {
				IntPtr p = Marshal.ReadIntPtr(argv, i * IntPtr.Size);
				parts[i] = Marshal.PtrToStringUni(p) ?? string.Empty;
			}

			string exe = parts[0];
			string[] args = Array.Empty<string>();
			if (argc > 1) {
				// Return raw argument parts without additional escaping
				args = parts.Skip(1).ToArray();
			}

			return (exe, args);
		} finally {
			Win32.LocalFree(argv);
		}
	}
	#endregion
}

