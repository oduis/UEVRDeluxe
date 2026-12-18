#region Usings
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
#endregion

namespace UEVRDeluxe.Code;

/// <summary>Detects games that already are native VR games (so UEVR is not needed), plus manual overrides by the user</summary>
public static class VRGameDetector {
	/// <summary>Steam store category IDs: 31 "VR Support" (legacy), 53 "VR Supported", 54 "VR Only"</summary>
	static readonly int[] STEAM_VR_CATEGORY_IDS = [31, 53, 54];

	// Uppercase "VR" as a separate word, e.g. "Into the Radius VR", "VR: Something". Not "Overwatch" or "UEVR".
	static readonly Regex NAME_VR_UPPER_REGEX = new(@"(^|[^A-Za-z0-9])VR([^A-Za-z0-9]|$)", RegexOptions.Compiled);

	static string RootFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UEVRDeluxe");
	static string OverridesPath => Path.Combine(RootFolder, "VRGameOverrides.json");
	static string SteamCachePath => Path.Combine(RootFolder, "SteamVRInfoCache.json");

	#region * Name and file detection (during full scan)
	/// <summary>Returns the reason if this looks like a native VR game, otherwise null</summary>
	public static string DetectFromNameAndFiles(GameInstallation game, EnumerationOptions enumOptions) {
		try {
			if (!string.IsNullOrEmpty(game.Name)) {
				if (NAME_VR_UPPER_REGEX.IsMatch(game.Name)
					|| game.Name.Contains("virtual reality", StringComparison.OrdinalIgnoreCase))
					return "Game name indicates VR";
			}

			// Games that register with SteamVR ship a .vrmanifest
			if (!string.IsNullOrEmpty(game.FolderPath) && Directory.Exists(game.FolderPath)) {
				string manifest = Directory.EnumerateFiles(game.FolderPath, "*.vrmanifest", enumOptions).FirstOrDefault();
				if (manifest != null) return $"Contains SteamVR manifest ({Path.GetFileName(manifest)})";
			}
		} catch (Exception ex) {
			Logger.Log.LogWarning(ex, $"VR file detection failed for {game.Name}");
		}

		return null;
	}
	#endregion

	#region * Apply (every load)
	/// <summary>Applies Steam store detection and manual overrides. Never throws.</summary>
	public static async Task ApplyAsync(List<GameInstallation> games) {
		try {
			await ApplySteamStoreAsync(games);
		} catch (Exception ex) {
			Logger.Log.LogWarning(ex, "Steam VR detection failed");
		}

		try {
			var overrides = ReadOverrides();
			foreach (var game in games)
				game.IsVROverride = overrides.TryGetValue(game.ID, out bool isVR) ? isVR : null;
		} catch (Exception ex) {
			Logger.Log.LogWarning(ex, "Reading VR overrides failed");
		}
	}
	#endregion

	#region * Steam store
	static readonly SemaphoreSlim steamCacheLock = new(1, 1);

	static async Task ApplySteamStoreAsync(List<GameInstallation> games) {
		var steamGames = games.Where(g => g.StoreType == GameStoreType.Steam && g.SteamID.HasValue).ToList();
		if (steamGames.Count == 0) return;

		await steamCacheLock.WaitAsync();
		try {
			var cache = ReadJson<Dictionary<string, SteamVRInfo>>(SteamCachePath) ?? new();

			// Re-query entries older than 30 days (games may add VR modes later)
			var toQuery = steamGames.Where(g => !cache.TryGetValue(g.SteamID.Value.ToString(), out var info)
				|| DateTime.UtcNow.Subtract(info.CheckedUtc).TotalDays > 30).ToList();

			if (toQuery.Count > 0) {
				Logger.Log.LogTrace($"Querying Steam store VR info for {toQuery.Count} games");

				// Not disposed on purpose: requests may still finish after the overall timeout
				var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
				client.DefaultRequestHeaders.Add("User-Agent", "UEVRDeluxe");

				var throttle = new SemaphoreSlim(4);
				bool rateLimited = false;
				var overall = Task.Delay(TimeSpan.FromSeconds(20));  // never block the start screen for long

				var tasks = toQuery.Select(async game => {
					await throttle.WaitAsync();
					try {
						if (rateLimited || overall.IsCompleted) return;
						var info = await QuerySteamAsync(client, game.SteamID.Value);
						if (info == null) { rateLimited = true; return; }
						lock (cache) cache[game.SteamID.Value.ToString()] = info;
					} catch (Exception ex) {
						Logger.Log.LogTrace($"Steam VR query failed for {game.Name}: {ex.Message}");
					} finally {
						throttle.Release();
					}
				}).ToList();

				await Task.WhenAny(Task.WhenAll(tasks), overall);

				lock (cache) WriteJson(SteamCachePath, cache);
			}

			lock (cache) {
				foreach (var game in steamGames) {
					game.SteamVRDetectionReason = cache.TryGetValue(game.SteamID.Value.ToString(), out var info) && info.IsVR
						? $"Steam store lists: {info.Category}" : null;
				}
			}
		} finally {
			steamCacheLock.Release();
		}
	}

	/// <summary>Returns null if rate limited</summary>
	static async Task<SteamVRInfo> QuerySteamAsync(HttpClient client, long appId) {
		var resp = await client.GetAsync($"https://store.steampowered.com/api/appdetails?appids={appId}&filters=categories");
		if (resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.Forbidden) return null;
		resp.EnsureSuccessStatusCode();

		using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
		var result = new SteamVRInfo { CheckedUtc = DateTime.UtcNow };

		if (doc.RootElement.TryGetProperty(appId.ToString(), out var appElem)
			&& appElem.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
			&& data.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array) {

			foreach (var cat in categories.EnumerateArray()) {
				int id = cat.TryGetProperty("id", out var idElem) && idElem.TryGetInt32(out int i) ? i : -1;
				string descr = cat.TryGetProperty("description", out var dElem) ? dElem.GetString() : null;

				if (STEAM_VR_CATEGORY_IDS.Contains(id)
					|| (descr != null && (descr.StartsWith("VR ", StringComparison.OrdinalIgnoreCase) || descr.Equals("VR", StringComparison.OrdinalIgnoreCase)))) {
					// "VR Only" wins over "VR Supported"
					if (!result.IsVR || id == 54) { result.IsVR = true; result.Category = descr ?? $"VR category {id}"; }
				}
			}
		}

		return result;
	}

	class SteamVRInfo {
		public bool IsVR { get; set; }
		public string Category { get; set; }
		public DateTime CheckedUtc { get; set; }
	}
	#endregion

	#region * Manual overrides
	static Dictionary<string, bool> ReadOverrides() => ReadJson<Dictionary<string, bool>>(OverridesPath) ?? new();

	/// <summary>Sets the manual VR state. If it matches the automatic detection, the override is removed.</summary>
	public static void SetManual(GameInstallation game, bool isVR) {
		var overrides = ReadOverrides();

		if (isVR == game.IsVRAutoDetected) {
			overrides.Remove(game.ID);
			game.IsVROverride = null;
		} else {
			overrides[game.ID] = isVR;
			game.IsVROverride = isVR;
		}

		WriteJson(OverridesPath, overrides);
		Logger.Log.LogInformation($"{game.Name} manually marked as {(isVR ? "VR" : "non VR")} game");
	}
	#endregion

	#region * Helpers
	static T ReadJson<T>(string path) where T : class {
		try {
			if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
		} catch (Exception ex) {
			Logger.Log.LogWarning(ex, $"Could not read {path}");
		}
		return null;
	}

	static void WriteJson<T>(string path, T data) {
		Directory.CreateDirectory(Path.GetDirectoryName(path));
		File.WriteAllText(path, JsonSerializer.Serialize(data));
	}
	#endregion
}
