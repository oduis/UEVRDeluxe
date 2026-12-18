#region Usings
using System;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using UEVRDeluxe.Code;
#endregion

namespace UEVRDeluxe.ViewModels;

public class GamePageVM : VMBase {
	GameInstallation gameInstallation;
	public GameInstallation GameInstallation {
		get => gameInstallation;
		set => Set(ref gameInstallation, value, [nameof(IsVRGame), nameof(IsVRGameLabel), nameof(IsVRGameToolTip)]);
	}

	/// <summary>Manually mark as native VR game (hidden from the main list if the filter is on)</summary>
	public bool IsVRGame {
		get => gameInstallation?.IsVR ?? false;
		set {
			if (gameInstallation == null || gameInstallation.IsVR == value) return;
			try {
				VRGameDetector.SetManual(gameInstallation, value);
			} catch (Exception ex) {
				Logger.Log.LogError(ex, "Failed to save VR state");
			}
			OnPropertyChanged(nameof(IsVRGame));
			OnPropertyChanged(nameof(IsVRGameLabel));
			OnPropertyChanged(nameof(IsVRGameToolTip));
		}
	}

	public string IsVRGameLabel {
		get {
			if (gameInstallation == null) return "VR game";
			if (gameInstallation.IsVROverride.HasValue) return "VR game (set manually)";
			return gameInstallation.IsVRAutoDetected ? "VR game (auto-detected)" : "VR game";
		}
	}

	public string IsVRGameToolTip {
		get {
			string auto = gameInstallation?.AutoVRDetectionReason;
			string detection = auto != null ? $"Auto-detection: {auto}." : "Auto-detection: not a VR game.";
			return "Mark this game as native VR game. VR games are hidden from the game list when \"Hide VR games\" is checked.\n" + detection;
		}
	}

	LocalProfile localProfile;
	public LocalProfile LocalProfile {
		get => localProfile;
		set => Set(ref localProfile, value, [nameof(VisibleIfProfile), nameof(VisibleIfNoProfile),
			nameof(UEVRVersionWarning), nameof(UEVRVersionWarningVisible), nameof(InjectButtonLabel),
			nameof(ProfileMetaVisible), nameof(ProfileDescriptionVisible), nameof(Warning), nameof(VisibleLateInjectWarning),
			nameof(StrippedProfileVisible), nameof(NoProfileVisible), nameof(VisibleIfNotRunningAndProfile),
			nameof(DonateLinkUri), nameof(DonateLinkVisible), nameof(CreateShortcutVisible), nameof(DeleteShortcutVisible),
			nameof(RequiredUEVRVersionTextVisible), nameof(GameVersionVisible), nameof(RemarksVisible)]);
	}

	int? currentUEVRNightlyNumber;
	public int? CurrentUEVRNightlyNumber {
		get => currentUEVRNightlyNumber;
		set => Set(ref currentUEVRNightlyNumber, value,
			[nameof(UEVRVersionWarning), nameof(UEVRVersionWarningVisible)]);
	}

	public Visibility RequiredUEVRVersionTextVisible =>
		string.IsNullOrEmpty(LocalProfile?.Meta?.RequiredUEVRVersionText) ? Visibility.Collapsed : Visibility.Visible;

	public Visibility GameVersionVisible =>
		string.IsNullOrWhiteSpace(LocalProfile?.Meta?.GameVersion) ? Visibility.Collapsed : Visibility.Visible;

	public Visibility RemarksVisible =>
		string.IsNullOrWhiteSpace(LocalProfile?.Meta?.Remarks) ? Visibility.Collapsed : Visibility.Visible;

	public string UEVRVersionWarning {
		get {
			if (LocalProfile?.Meta?.UEVRBackendName == null && currentUEVRNightlyNumber.HasValue &&
				((LocalProfile?.Meta?.MinUEVRNightlyNumber ?? int.MinValue) > CurrentUEVRNightlyNumber
				|| (LocalProfile?.Meta?.MaxUEVRNightlyNumber ?? int.MaxValue) < CurrentUEVRNightlyNumber))
				return $"Currently installed UEVR backend version {CurrentUEVRNightlyNumber} might not be compatible";

			return null;
		}
	}
	public Visibility UEVRVersionWarningVisible => !string.IsNullOrEmpty(UEVRVersionWarning) ? Visibility.Visible : Visibility.Collapsed;

	string currentOpenXRRuntime;
	public string CurrentOpenXRRuntime { get => currentOpenXRRuntime; set => Set(ref currentOpenXRRuntime, value); }

	public Visibility ProfileMetaVisible => Warning == null && !string.IsNullOrEmpty(LocalProfile?.Meta?.EXEName) ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ProfileDescriptionVisible => Warning == null && !string.IsNullOrWhiteSpace(LocalProfile?.DescriptionMD) ? Visibility.Visible : Visibility.Collapsed;

	public Visibility StrippedProfileVisible => LocalProfile != null && string.IsNullOrEmpty(LocalProfile.Meta?.EXEName) ? Visibility.Visible : Visibility.Collapsed;
	public Visibility NoProfileVisible => LocalProfile == null ? Visibility.Visible : Visibility.Collapsed;

	public Uri DonateLinkUri {
		get {
			var url = LocalProfile?.Meta?.DonateURL;
			if (string.IsNullOrWhiteSpace(url)) return null;
			return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
		}
	}

	public Visibility DonateLinkVisible => DonateLinkUri != null ? Visibility.Visible : Visibility.Collapsed;

	public string Warning {
		get {
			if (localProfile == null)
				return "You have no UEVR Profile locally installed for this game\r\n- Try \"Search profile\" (recommended) or\r\n- add a new profile yourself";

			if (string.IsNullOrEmpty(localProfile.Meta.EXEName))
				return "You have a local profile for this game, but it contains no publishing description";

			return null;
		}
	}

	public Visibility VisibleIfProfile => LocalProfile != null ? Visibility.Visible : Visibility.Collapsed;
	public Visibility VisibleIfNoProfile => LocalProfile == null ? Visibility.Visible : Visibility.Collapsed;


	bool shortcutExists;
	public bool ShortcutExists { get => shortcutExists; set => Set(ref shortcutExists, value, [nameof(CreateShortcutVisible), nameof(DeleteShortcutVisible)]); }

	public Visibility CreateShortcutVisible => LocalProfile != null && !ShortcutExists ? Visibility.Visible : Visibility.Collapsed;
	public Visibility DeleteShortcutVisible => LocalProfile != null && ShortcutExists ? Visibility.Visible : Visibility.Collapsed;


	bool isGameProcessRunning = false;
	public bool IsGameProcessRunning {
		get => isGameProcessRunning;
		set => Set(ref isGameProcessRunning, value, [nameof(InjectButtonLabel)]);
	}

	public string InjectButtonLabel {
		get {
			if (isGameProcessRunning)
				return $"Inject into running game (Ctrl+Alt+U)";
			else if ((localProfile?.Meta?.LateInjection ?? false))
				return "Launch game (Ctrl+Alt+U)";
			else
				return $"Launch game & inject with {AppUserSettings.GetDelayBeforeInjectionSec()} secs delay (Ctrl+Alt+U)";
		}
	}

	/// <summary>Currently in injection mode game?</summary>
	bool isRunning = false;
	public bool IsRunning {
		get => isRunning;
		set => Set(ref isRunning, value,
			[nameof(VisibleIfRunning), nameof(VisibleIfNotRunning), nameof(VisibleIfNotRunningAndProfile), nameof(VisibleLateInjectWarning)]);
	}

	public Visibility VisibleIfRunning => isRunning ? Visibility.Visible : Visibility.Collapsed;

	public Visibility VisibleIfNotRunning => !isRunning ? Visibility.Visible : Visibility.Collapsed;

	public Visibility VisibleIfNotRunningAndProfile => !isRunning && LocalProfile != null ? Visibility.Visible : Visibility.Collapsed;

	public Visibility VisibleLateInjectWarning
		=> (localProfile?.Meta?.LateInjection ?? false) && !isRunning ? Visibility.Visible : Visibility.Collapsed;

	string statusMessage;
	public string StatusMessage {
		get => statusMessage; set {
			Set(ref statusMessage, value);
			if (!string.IsNullOrWhiteSpace(value)) Logger.Log.LogTrace(value);
		}
	}

	bool searchEnabled = true;
	public bool SearchEnabled { get => searchEnabled; set => Set(ref searchEnabled, value); }


	/// <summary>XR/VR</summary>
	string linkProtocol = "XR";
	public string LinkProtocol {
		get => linkProtocol;
		set => Set(ref linkProtocol, value, [nameof(LinkProtocol_VR), nameof(LinkProtocol_XR)]);
	}

	public bool LinkProtocol_XR {
		get => linkProtocol == "XR"; set {
			if (value) Set(ref linkProtocol, "XR");
		}
	}


	public bool LinkProtocol_VR {
		get => linkProtocol == "VR"; set {
			if (value) Set(ref linkProtocol, "VR");
		}
	}


	bool enableVoiceCommands;
	public bool EnableVoiceCommands { get => enableVoiceCommands; set => Set(ref enableVoiceCommands, value); }

	string defaultInputDeviceName;
	public string DefaultInputDeviceName { get => defaultInputDeviceName; set => Set(ref defaultInputDeviceName, value); }
}
