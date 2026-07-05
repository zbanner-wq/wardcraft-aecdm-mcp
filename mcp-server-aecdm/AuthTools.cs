using ModelContextProtocol.Server;
using System.ComponentModel;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Text;
using System.Web;
using System.Security.Cryptography;

namespace mcp_server_aecdm.Tools;

[McpServerToolType]
public static class AuthTools
{
	private const string TOKEN_ENDPOINT = "https://developer.api.autodesk.com/authentication/v2/token";
	private const string AUTH_ENDPOINT = "https://developer.api.autodesk.com/authentication/v2/authorize";

	[McpServerTool, Description("Get the token from the user")]
	public static async Task<string> GetToken()
	{
		// Ensure CLIENT_ID is loaded
		Global.ClientId ??= Environment.GetEnvironmentVariable("CLIENT_ID");
		Global.CallbackURL = "http://localhost:8080/";
		Global.Scopes = "data:read account:read";

		// --- Strategy 1: Try cached token ---
		var cached = TokenCache.Load();
		if (TokenCache.IsValid(cached))
		{
			Global.AccessToken = cached!.AccessToken;
			Global.RefreshToken = cached.RefreshToken;
			return $"Token loaded from cache (expires {cached.ExpiresAt:u})";
		}

		// --- Strategy 2: Try refresh token ---
		if (TokenCache.HasRefreshToken(cached))
		{
			var refreshed = await TryRefreshToken(cached!.RefreshToken);
			if (refreshed)
			{
				return $"Token refreshed successfully";
			}
		}

		// --- Strategy 3: Fall back to browser PKCE auth ---
		await BrowserPKCEAuth();
		return $"Token generated via browser auth";
	}

	/// <summary>
	/// Ensure Global.AccessToken is usable without user interaction: reuse a valid cached
	/// token, else exchange the refresh token. Returns false when only a browser re-auth
	/// (GetToken) can recover. Safe to call mid-query-loop when the API returns 401.
	/// </summary>
	public static async Task<bool> EnsureFreshToken()
	{
		Global.ClientId ??= Environment.GetEnvironmentVariable("CLIENT_ID");
		Global.Scopes ??= "data:read account:read";

		var cached = TokenCache.Load();
		if (TokenCache.IsValid(cached) && cached!.AccessToken != Global.AccessToken)
		{
			Global.AccessToken = cached.AccessToken;
			Global.RefreshToken = cached.RefreshToken;
			return true;
		}
		if (TokenCache.HasRefreshToken(cached))
			return await TryRefreshToken(cached!.RefreshToken);
		return false;
	}

	/// <summary>
	/// Attempt to get a new access token using the refresh token.
	/// Returns true on success, false if the refresh token is expired/invalid.
	/// </summary>
	private static async Task<bool> TryRefreshToken(string refreshToken)
	{
		try
		{
			var client = new HttpClient();
			var request = new HttpRequestMessage
			{
				Method = HttpMethod.Post,
				RequestUri = new Uri(TOKEN_ENDPOINT),
				Content = new FormUrlEncodedContent(new Dictionary<string, string>
				{
					{ "client_id", Global.ClientId },
					{ "grant_type", "refresh_token" },
					{ "refresh_token", refreshToken },
					{ "scope", Global.Scopes }
				}),
			};

			using var response = await client.SendAsync(request);
			if (!response.IsSuccessStatusCode)
				return false;

			string body = await response.Content.ReadAsStringAsync();
			JObject json = JObject.Parse(body);

			Global.AccessToken = json["access_token"]!.Value<string>()!;
			Global.RefreshToken = json["refresh_token"]!.Value<string>()!;
			int expiresIn = json["expires_in"]!.Value<int>();

			TokenCache.Save(Global.AccessToken, Global.RefreshToken, expiresIn);
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Full browser-based PKCE authentication flow. Opens browser, waits for callback,
	/// exchanges code for tokens, and saves to cache.
	/// </summary>
	private static async Task BrowserPKCEAuth()
	{
		string codeVerifier = RandomString(64);
		string codeChallenge = GenerateCodeChallenge(codeVerifier);
		Global.codeVerifier = codeVerifier;

		// Open browser to Autodesk login
		System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
		{
			FileName = $"{AUTH_ENDPOINT}?response_type=code&client_id={Global.ClientId}&redirect_uri={Global.CallbackURL}&scope={Global.Scopes}&prompt=login&code_challenge={codeChallenge}&code_challenge_method=S256",
			UseShellExecute = true
		});

		// Listen for the OAuth callback
		await WaitForCallback();
	}

	/// <summary>
	/// Start a local HTTP listener on the callback URL and wait for the auth code.
	/// </summary>
	private static async Task WaitForCallback()
	{
		HttpListener listener = new HttpListener();
		listener.Prefixes.Add(Global.CallbackURL);
		listener.Start();

		HttpListenerContext context = listener.GetContext();
		HttpListenerRequest request = context.Request;
		HttpListenerResponse response = context.Response;

		try
		{
			string authCode = request.Url!.Query.ToString().Split('=')[1];
			await ExchangeCodeForToken(authCode);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Auth callback error: {ex.Message}");
		}

		string responseString = "<HTML><BODY> You can move to the form!</BODY></HTML>";
		byte[] buffer = Encoding.UTF8.GetBytes(responseString);
		response.ContentLength64 = buffer.Length;
		Stream output = response.OutputStream;
		output.Write(buffer, 0, buffer.Length);
		output.Close();
		listener.Stop();
	}

	/// <summary>
	/// Exchange the authorization code for access + refresh tokens via PKCE,
	/// then save to cache.
	/// </summary>
	private static async Task ExchangeCodeForToken(string authCode)
	{
		try
		{
			var client = new HttpClient();
			var request = new HttpRequestMessage
			{
				Method = HttpMethod.Post,
				RequestUri = new Uri(TOKEN_ENDPOINT),
				Content = new FormUrlEncodedContent(new Dictionary<string, string>
				{
					{ "client_id", Global.ClientId },
					{ "code_verifier", Global.codeVerifier },
					{ "code", authCode },
					{ "scope", Global.Scopes },
					{ "grant_type", "authorization_code" },
					{ "redirect_uri", Global.CallbackURL }
				}),
			};

			using var response = await client.SendAsync(request);
			response.EnsureSuccessStatusCode();
			string body = await response.Content.ReadAsStringAsync();
			JObject json = JObject.Parse(body);

			Global.AccessToken = json["access_token"]!.Value<string>()!;
			Global.RefreshToken = json["refresh_token"]!.Value<string>()!;
			int expiresIn = json["expires_in"]!.Value<int>();

			TokenCache.Save(Global.AccessToken, Global.RefreshToken, expiresIn);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Token exchange error: {ex.Message}");
		}
	}

	static string RandomString(int length)
	{
		const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
		return new string(Enumerable.Repeat(chars, length)
				.Select(s => s[Global.random.Next(s.Length)]).ToArray());
	}

	static string GenerateCodeChallenge(string codeVerifier)
	{
		var sha256 = SHA256.Create();
		var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(codeVerifier));
		var b64Hash = Convert.ToBase64String(hash);
		var code = Regex.Replace(b64Hash, "\\+", "-");
		code = Regex.Replace(code, "\\/", "_");
		code = Regex.Replace(code, "=+$", "");
		return code;
	}
}
