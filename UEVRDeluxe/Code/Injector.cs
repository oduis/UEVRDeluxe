#region Usings
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Net.Http;
using HtmlAgilityPack;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using UEVRDeluxe.Common;
using System.Web;
using Microsoft.Extensions.Logging;
using System.Text.Json;
#endregion

namespace UEVRDeluxe.Code;

class Injector {
	#region * Injection
	public static Process FindInjectableProcess(string exeName) {
		var allProcesses = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeName).ToLowerInvariant());

		foreach (var process in allProcesses) {
			try {
				if (process.MainWindowTitle.Length == 0) continue;

				if (Environment.Is64BitOperatingSystem
					&& Win32.IsWow64Process(process.Handle, out bool isWow64) && isWow64)
					continue;

				foreach (ProcessModule module in process.Modules) {
					string moduleLow = module.ModuleName?.ToLower();
					if (moduleLow == "d3d11.dll" || moduleLow == "d3d12.dll") return process;
				}
			} catch { }
		}

		return null;
	}

	/// <summary>Inject the DLL into the target process</summary>
	/// <param name="relativeDllPath">path relative to the UEVR base directory</param>
	public static void InjectDll(int processID, string relativeDllPath) {
		string fullPath = GetFullDLLPath(relativeDllPath);

		// Open the target process with the necessary access
		nint processHandle = Win32.OpenProcess(0x1F0FFF, false, processID);
		if (processHandle == nint.Zero) throw new Exception("Access error. You must start UEVR Easy Injector as administrator.");

		// Get the address of the LoadLibrary function
		nint loadLibraryAddress = Win32.GetProcAddress(Win32.GetModuleHandle("kernel32.dll"), "LoadLibraryW");
		if (loadLibraryAddress == nint.Zero) throw new Exception("Could not obtain LoadLibraryW address in the target process");

		// Allocate memory in the target process for the DLL path
		// Flags: MEM_COMMIT, PAGE_EXECUTE_READWRITE
		nint dllPathAddress = Win32.VirtualAllocEx(processHandle, nint.Zero, (uint)(fullPath.Length * 2), 0x1000, 0x40);
		if (dllPathAddress == nint.Zero) throw new Exception("Failed to allocate memory in the target process");

		// Write the DLL path in UTF-16
		byte[] bytes = Encoding.Unicode.GetBytes(fullPath);
		if (!Win32.WriteProcessMemory(processHandle, dllPathAddress, bytes, (uint)bytes.Length, out int bytesWritten)
			|| bytesWritten != bytes.Length)
			throw new Exception("Failed to write DLL path to the target process memory");

		// Create a remote thread in the target process that calls LoadLibrary with the DLL path
		nint threadHandle = Win32.CreateRemoteThread(processHandle, nint.Zero, 0, loadLibraryAddress, dllPathAddress, 0, nint.Zero);
		if (threadHandle == nint.Zero) throw new Exception("Failed to create remote thread in the target processs");

		uint waitResult = Win32.WaitForSingleObject(threadHandle, 3000);
		if (waitResult != 0) throw new Exception("Failed to wait for remote thread in the target process injecting");

		// Flag: MEM_RELEASE
		if (Win32.VirtualFreeEx(processHandle, dllPathAddress, 0, 0x8000) == 0)
			throw new Exception("Failed to free memory in the target process");
	}

	public static nint InjectDllFindBase(int processID, string relativeDllPath) {
		InjectDll(processID, relativeDllPath);

		string fullPath = GetFullDLLPath(relativeDllPath);
		var process = Process.GetProcessById(processID);
		if (process == null) throw new Exception("Process killed");

		foreach (ProcessModule module in process.Modules) {
			if (module.FileName == fullPath) return module.BaseAddress;
		}

		throw new Exception("Cannot find DLL path");
	}

	public static void CallFunctionNoArgs(int processId, string relativeDllPath, nint dllBase, string functionName) {
		nint processHandle = Win32.OpenProcess(0x1F0FFF, false, processId);
		if (processHandle == nint.Zero)
			throw new Exception("Could not open a handle to the target process.\nYou may need to start this program as an administrator, or the process may be protected.");

		// We need to load the DLL into our own process temporarily as a workaround for GetProcAddress not working with remote DLLs
		nint localDllHandle = Win32.LoadLibrary(Path.Combine(UEVRBaseDir, relativeDllPath));
		if (localDllHandle == nint.Zero) throw new Exception("Could not load the target DLL into our own process");

		nint localVa = Win32.GetProcAddress(localDllHandle, functionName);

		if (localVa == nint.Zero) throw new Exception($"Could not obtain {functionName} address in our own process");

		nint rva = (nint)(localVa.ToInt64() - localDllHandle.ToInt64());
		nint functionAddress = (nint)(dllBase.ToInt64() + rva.ToInt64());

		// Create a remote thread in the target process that calls the function
		nint threadHandle = Win32.CreateRemoteThread(processHandle, nint.Zero, 0, functionAddress, nint.Zero, 0, nint.Zero);
		if (threadHandle == nint.Zero) throw new Exception("Failed to create remote thread in the target processs");

		uint waitResult = Win32.WaitForSingleObject(threadHandle, 3000);
		if (waitResult != 0) throw new Exception("Failed to wait for remote thread in the target process calling function");
	}
	#endregion

	#region * Praydog's UEVR Nightly
	/// <summary>We don't want a web request on every entering to the main page.</summary>
	static int? cachedLatestNightlyNumber = null;

	public static async Task<int> ReadLatestUEVRNightlyNumberAsync() {
		using var client = new HttpClient();

		if (cachedLatestNightlyNumber.HasValue) return cachedLatestNightlyNumber.Value;

		string html = await client.GetStringAsync(UEVRBackendConstants.LATEST_PRAYDOG_NIGHTLY_URL).ConfigureAwait(false);
		var doc = new HtmlDocument();
		doc.LoadHtml(html);
		var title = doc.DocumentNode.SelectSingleNode("//title");
		// title is e.g. "Release UEVR Nightly 01036 (f97cc4ad910351521e8e2031f63bebc754673e26)"
		// Parse and convert to to link: https://github.com/praydog/UEVR-nightly/releases/download/nightly-01036-f97cc4ad910351521e8e2031f63bebc754673e26/uevr.zip

		var match = Regex.Match(title.InnerText, @"Release UEVR Nightly (\d+) \(([\da-f]+)\)");
		if (!match.Success) throw new Exception($"Invalid release title format: {title.InnerText}");

		cachedLatestNightlyNumber = int.Parse(match.Groups[1].Value);
		//cachedLatestCommitHash = match.Groups[2].Value;
		return cachedLatestNightlyNumber.Value;
	}

	/// <summary>Currently installed nightly UEVR version</summary>
	/// <returns>Returns NULL if not downloaded yet</returns>
	public static int? GetInstalledUEVRNightlyNumber() {
		string versionFilePath = GetVersionFilePath(UEVRBackendConstants.BACKEND_FOLDER_PRAYDOG);
		if (!File.Exists(versionFilePath)) return null;
		string version = File.ReadAllText(versionFilePath).Trim();

		// Parse the nighly number from a URL like https://github.com/praydog/UEVR-nightly/releases/download/nightly-{nightlyNumber}-{commitHash}/uevr.zip
		var match = Regex.Match(version, @"nightly-(?<NightlyNumber>[0-9]+)-");
		if (!match.Success) return null;

		return int.Parse(match.Groups["NightlyNumber"].Value);
	}
	#endregion

	#region * JoeyHodge's UEVR
	static string cachedLatestJoeyHodgeName;

	public static async Task<string> ReadLatestUEVRJoeyHodgeVersionAsync() {
		if (cachedLatestJoeyHodgeName != null) return cachedLatestJoeyHodgeName;

		cachedLatestJoeyHodgeName = await ReadLatestUEVRReleaseVersionAsync(UEVRBackendConstants.LATEST_JOEYHODGE_URL);
		return cachedLatestJoeyHodgeName;
	}

	/// <summary>Currently installed JoeyHodge UEVR version</summary>
	/// <returns>Returns NULL if not downloaded yet</returns>
	public static string GetInstalledUEVRJoeyHodgeName()
		=> GetInstalledUEVRReleaseName(UEVRBackendConstants.BACKEND_FOLDER_JOEYHODGE);
	#endregion

	#region * PureDark's UEVRs
	static string cachedLatestPureDarkName;

	public static async Task<string> ReadLatestUEVRPureDarkVersionAsync() {
		if (cachedLatestPureDarkName != null) return cachedLatestPureDarkName;
		cachedLatestPureDarkName = await ReadLatestUEVRReleaseVersionAsync(UEVRBackendConstants.LATEST_PUREDARK_URL);
		return cachedLatestPureDarkName;
	}

	/// <summary>Currently installed PureDark UEVR version (nightly variant)</summary>
	/// <returns>Returns NULL if not downloaded yet</returns>
	public static string GetInstalledUEVRPureDarkName()
		=> GetInstalledUEVRReleaseName(UEVRBackendConstants.BACKEND_FOLDER_PUREDARK_NIGHTLY);
	#endregion

	#region * Dortamur's UEVR
	static string cachedLatestDortamurName;

	public static async Task<string> ReadLatestUEVRDortamurVersionAsync() {
		if (cachedLatestDortamurName != null) return cachedLatestDortamurName;

		cachedLatestDortamurName = await ReadLatestUEVRReleaseVersionAsync(UEVRBackendConstants.LATEST_DORTAMUR_URL);
		return cachedLatestDortamurName;
	}

	/// <summary>Currently installed Dortamur UEVR version</summary>
	/// <returns>Returns NULL if not downloaded yet</returns>
	public static string GetInstalledUEVRDortamurName()
		=> GetInstalledUEVRReleaseName(UEVRBackendConstants.BACKEND_FOLDER_DORTAMUR);
	#endregion

	#region * LetMeInVR's UEVR
	static string cachedLatestLetMeInVRName;

	public static async Task<string> ReadLatestUEVRLetMeInVRVersionAsync() {
		if (cachedLatestLetMeInVRName != null) return cachedLatestLetMeInVRName;

		cachedLatestLetMeInVRName = await ReadLatestUEVRReleaseVersionAsync(UEVRBackendConstants.LATEST_LETMEINVR_URL);
		return cachedLatestLetMeInVRName;
	}

	/// <summary>Currently installed LetMeInVR UEVR version, or NULL if not downloaded.</summary>
	public static string GetInstalledUEVRLetMeInVRName()
		=> GetInstalledUEVRReleaseName(UEVRBackendConstants.BACKEND_FOLDER_LETMEINVR);
	#endregion

	#region * Helpers
	public static async Task<bool> CheckAllUEVRBackendLatestAsync() {
		int? currentNightlyNumber = GetInstalledUEVRNightlyNumber();
		if (!currentNightlyNumber.HasValue) return false;

		int? latestNightlyNumber;
		try {
			latestNightlyNumber = await ReadLatestUEVRNightlyNumberAsync();
		} catch (Exception ex) {
			Logger.Log.LogError(ex, "Failed to read latest UEVR nightly number");
			return false;
		}
		if (currentNightlyNumber != latestNightlyNumber) return false;


		string currentJoeyHodgeName = GetInstalledUEVRJoeyHodgeName();
		if (currentJoeyHodgeName == null) return false;

		string latestJoeyHodgeName;
		try {
			latestJoeyHodgeName = await ReadLatestUEVRJoeyHodgeVersionAsync();
		} catch (Exception ex) {
			Logger.Log.LogError(ex, "Failed to read latest UEVR JoeyHodge version");
			return false;
		}

		if (!string.Equals(currentJoeyHodgeName, latestJoeyHodgeName, StringComparison.OrdinalIgnoreCase)) return false;


		string currentPureDarkName = GetInstalledUEVRPureDarkName();
		if (currentPureDarkName == null) return false;
		string latestPureDarkName;
		try {
			latestPureDarkName = await ReadLatestUEVRPureDarkVersionAsync();
		} catch (Exception ex) {
			Logger.Log.LogError(ex, "Failed to read latest UEVR PureDark version");
			return false;
		}

		if (!string.Equals(currentPureDarkName, latestPureDarkName, StringComparison.OrdinalIgnoreCase)) return false;

		string currentDortamurName = GetInstalledUEVRDortamurName();
		if (currentDortamurName == null) return false;
		string latestDortamurName;
		try {
			latestDortamurName = await ReadLatestUEVRDortamurVersionAsync();
		} catch (Exception ex) {
			Logger.Log.LogError(ex, "Failed to read latest UEVR Dortamur version");
			return false;
		}

		if (!string.Equals(currentDortamurName, latestDortamurName, StringComparison.OrdinalIgnoreCase)) return false;

		string currentLetMeInVRName = GetInstalledUEVRLetMeInVRName();
		if (currentLetMeInVRName == null) return false;
		string latestLetMeInVRName;
		try {
			latestLetMeInVRName = await ReadLatestUEVRLetMeInVRVersionAsync();
		} catch (Exception ex) {
			Logger.Log.LogError(ex, "Failed to read latest UEVR LetMeInVR version");
			return false;
		}

		if (!string.Equals(currentLetMeInVRName, latestLetMeInVRName, StringComparison.OrdinalIgnoreCase)) return false;
		return true;
	}

	static async Task<string> ReadLatestUEVRReleaseVersionAsync(string url) {
		using var client = new HttpClient();

		string html = await client.GetStringAsync(url).ConfigureAwait(false);

		// Most backends have UEVR as name, some inbetween UEVR
		var match = Regex.Match(html, @"/[^/]*UEVR[^/]*/tree/([^\""]+)", RegexOptions.IgnoreCase);
		if (!match.Success) throw new Exception("Invalid release tree format");

		return HttpUtility.UrlDecode(match.Groups[1].Value);
	}

	static string GetInstalledUEVRReleaseName(string backendFolder) {
		string versionFilePath = GetVersionFilePath(backendFolder);
		if (!File.Exists(versionFilePath)) return null;
		string version = File.ReadAllText(versionFilePath).Trim();

		var match = Regex.Match(version, @"download/(?<Name>.+)/");
		if (match.Success) return HttpUtility.UrlDecode(match.Groups["Name"].Value);

		return version;
	}
	#endregion

	#region * Directory paths
	static string UEVRBaseDir => Path.Combine(AppContext.BaseDirectory, "UEVR");

	static string GetBackendFolderPath(string backendFolder) => Path.Combine(UEVRBaseDir, backendFolder);

	static string GetVersionFilePath(string backendFolder) => Path.Combine(GetBackendFolderPath(backendFolder), UEVRBackendConstants.VERSION_FILENAME);

	static string GetFullDLLPath(string relativeDllPath) {
		var fullPath = Path.Combine(UEVRBaseDir, relativeDllPath);

		if (!File.Exists(fullPath))
			throw new Exception($"UEVR Backend {relativeDllPath} does not appear to be downloaded yet. Check if any anti-virus software has deleted the file or redownload it.\n\nBaseDirectory: {AppContext.BaseDirectory}");

		return Path.GetFullPath(fullPath);
	}
	#endregion
}
