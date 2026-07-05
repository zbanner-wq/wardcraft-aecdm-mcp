using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace mcp_server_aecdm;

/// <summary>
/// Reads and writes Autodesk OAuth2 tokens to ~/.autodesk/token_cache.json
/// so the MCP server can reuse tokens across sessions without re-authenticating
/// through the browser every time.
/// </summary>
public static class TokenCache
{
	private static readonly string CacheDir = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
		".autodesk");

	private static readonly string CachePath = Path.Combine(CacheDir, "token_cache.json");

	public class CachedToken
	{
		[JsonProperty("access_token")]
		public string AccessToken { get; set; } = "";

		[JsonProperty("refresh_token")]
		public string RefreshToken { get; set; } = "";

		[JsonProperty("expires_at")]
		public DateTime ExpiresAt { get; set; }
	}

	/// <summary>
	/// Try to load a cached token. Returns null if no cache exists or it can't be read.
	/// </summary>
	public static CachedToken? Load()
	{
		try
		{
			if (!File.Exists(CachePath))
				return null;

			var json = File.ReadAllText(CachePath);
			return JsonConvert.DeserializeObject<CachedToken>(json);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Save token data to the cache file. Creates ~/.autodesk/ if it doesn't exist.
	/// </summary>
	public static void Save(string accessToken, string refreshToken, int expiresInSeconds)
	{
		try
		{
			Directory.CreateDirectory(CacheDir);

			var cached = new CachedToken
			{
				AccessToken = accessToken,
				RefreshToken = refreshToken,
				// Subtract 60 seconds as a safety buffer so we refresh before actual expiry
				ExpiresAt = DateTime.UtcNow.AddSeconds(expiresInSeconds - 60)
			};

			var json = JsonConvert.SerializeObject(cached, Formatting.Indented);
			File.WriteAllText(CachePath, json);
		}
		catch
		{
			// Silently fail — cache is a convenience, not critical
		}
	}

	/// <summary>
	/// Check whether a cached token is still valid (not expired).
	/// </summary>
	public static bool IsValid(CachedToken? token)
	{
		if (token == null)
			return false;
		if (string.IsNullOrEmpty(token.AccessToken))
			return false;
		return DateTime.UtcNow < token.ExpiresAt;
	}

	/// <summary>
	/// Check whether a cached token has a refresh token we can try.
	/// </summary>
	public static bool HasRefreshToken(CachedToken? token)
	{
		return token != null && !string.IsNullOrEmpty(token.RefreshToken);
	}
}
