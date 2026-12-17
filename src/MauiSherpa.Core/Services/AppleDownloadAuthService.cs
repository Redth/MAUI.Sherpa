using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using MauiSherpa.Core.Interfaces;

namespace MauiSherpa.Core.Services;

/// <summary>
/// Implements Apple Developer authentication for Xcode downloads.
/// Uses Apple's session-based auth (SRP-6a protocol + hashcash + 2FA).
/// </summary>
public class AppleDownloadAuthService : IAppleDownloadAuthService
{
    private readonly ILoggingService _logger;
    private readonly ISecureStorageService _secureStorage;
    private readonly HttpClient _httpClient;
    private readonly CookieContainer _cookieContainer;
    private readonly Task _restoreSessionTask;

    private AppleAuthSession? _session;
    private AppleAuthOptions? _pendingAuthOptions;
    private string? _pendingAppleId;
    private string? _pendingSessionId;
    private string? _pendingScnt;
    private string? _pendingServiceKey;
    internal static readonly TimeSpan PersistedSessionFallbackLifetime = TimeSpan.FromDays(30);
    internal static readonly TimeSpan SessionRenewalThreshold = TimeSpan.FromDays(7);

    // Apple auth endpoints
    private const string ServiceKeyDiscoveryUrl = "https://appstoreconnect.apple.com/logout";
    private const string SignInUrl = "https://idmsa.apple.com/appleauth/auth/signin";
    private const string FederateUrl = "https://idmsa.apple.com/appleauth/auth/federate";
    private const string SignInInitUrl = "https://idmsa.apple.com/appleauth/auth/signin/init";
    private const string SignInCompleteUrl = "https://idmsa.apple.com/appleauth/auth/signin/complete?isRememberMeEnabled=false";
    private const string AuthUrl = "https://idmsa.apple.com/appleauth/auth";
    private const string TrustUrl = "https://idmsa.apple.com/appleauth/auth/2sv/trust";
    private const string OlympusSessionUrl = "https://appstoreconnect.apple.com/olympus/v1/session";
    private const string DeveloperListDownloadsUrl = "https://developer.apple.com/services-account/QH65B2/downloadws/listDownloads.action";

    public const string DefaultUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15";

    private const string SecureStorageSessionKey = "apple_download_session";
    private const string SecureStorageTrustCookiesKey = "apple_download_trust_cookies";
    private const string SecureStorageAppleIdKey = "apple_download_appleid";

    // RFC 5054 2048-bit SRP group
    // RFC 5054 2048-bit SRP group prime
    private static readonly BigInteger SrpN = BigInteger.Parse(
        "00AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050" +
        "A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50" +
        "E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8" +
        "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773B" +
        "CA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F87748" +
        "544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6" +
        "AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB6" +
        "94B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73", System.Globalization.NumberStyles.HexNumber);
    private static readonly BigInteger SrpG = new BigInteger(2);

    // N as big-endian unsigned bytes (256 bytes for 2048-bit)
    private static readonly byte[] NBytes = SrpN.ToByteArray(isUnsigned: true, isBigEndian: true);
    private static readonly int PadLength = NBytes.Length; // 256

    public bool IsAuthenticated => _session != null && _session.ExpiresAt > DateTime.UtcNow;
    public string? SessionValidationMessage { get; private set; }
    public string? CurrentAppleId => _session?.AppleId ?? _pendingAppleId;

    public event Action? AuthStateChanged;

    public AppleDownloadAuthService(
        ILoggingService logger,
        ISecureStorageService secureStorage,
        HttpMessageHandler? httpHandler = null)
    {
        _logger = logger;
        _secureStorage = secureStorage;
        _cookieContainer = new CookieContainer();

        // Use SocketsHttpHandler explicitly — the platform default (NSUrlSessionHandler
        // on macOS) gets a 403 from Apple's Olympus endpoint.
        // Apple's developer services (e.g. listDownloads.action) return gzip bodies even
        // without an Accept-Encoding request header, so decompression must be enabled.
        var handler = httpHandler ?? new SocketsHttpHandler
        {
            CookieContainer = _cookieContainer,
            AllowAutoRedirect = true,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        _httpClient = new HttpClient(handler);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/json, text/javascript, */*; q=0.01");

        // Try to restore session from secure storage
        _restoreSessionTask = TryRestoreSessionAsync();
    }

    public async Task<AppleAuthResult> AuthenticateAsync(string appleId, string password)
    {
        appleId = appleId.Trim();
        _pendingAppleId = appleId;

        try
        {
            _logger.LogInformation($"Authenticating with Apple ID: {appleId}...");

            // Step 1: Get service key
            var serviceKey = await GetServiceKeyAsync();

            // Step 2: Compute SRP client ephemeral
            var (aPublicBase64, aPrivate) = ComputeSrpInit();

            // Step 3: Initialize sign-in widget session and mint hashcash
            var hashcashToken = await FetchAndMintHashcashAsync(appleId, serviceKey);
            if (string.IsNullOrEmpty(hashcashToken))
            {
                _logger.LogError("Refusing to submit SRP complete without a hashcash token (missing X-Apple-HC triggers Apple account lock).");
                return new AppleAuthResult(false, false,
                    ErrorMessage: "Unable to obtain Apple's sign-in security challenge. Please try again or use Apple Web Sign-In.");
            }

            var signInReferer = $"{SignInUrl}?widgetKey={Uri.EscapeDataString(serviceKey)}";

            // Step 4: Send SRP init
            var initRequest = new HttpRequestMessage(HttpMethod.Post, SignInInitUrl);
            AddAppleWidgetHeaders(initRequest, serviceKey, signInReferer);
            initRequest.Content = new StringContent(
                JsonSerializer.Serialize(new { a = aPublicBase64, accountName = appleId, protocols = new[] { "s2k", "s2k_fo" } }),
                Encoding.UTF8, "application/json");

            var initResponse = await _httpClient.SendAsync(initRequest);
            UpdatePendingSessionHeaders(initResponse);
            var initJson = await initResponse.Content.ReadAsStringAsync();

            if (!initResponse.IsSuccessStatusCode)
            {
                _logger.LogError($"SRP init failed: {initJson}");
                return new AppleAuthResult(false, false,
                    ErrorMessage: ExtractAppleErrorMessage(initJson) ?? "Authentication failed: invalid Apple ID",
                    IsAccountLocked: IsAccountLockedResponse(initJson));
            }

            using var initDoc = JsonDocument.Parse(initJson);
            if (initDoc.RootElement.TryGetProperty("serviceErrors", out _)
                || !initDoc.RootElement.TryGetProperty("salt", out var saltProp)
                || !initDoc.RootElement.TryGetProperty("b", out var serverBProp)
                || !initDoc.RootElement.TryGetProperty("iteration", out var iterationProp))
            {
                _logger.LogError($"SRP init returned unexpected body: {initJson}");
                return new AppleAuthResult(false, false,
                    ErrorMessage: ExtractAppleErrorMessage(initJson) ?? "Authentication failed: invalid Apple ID",
                    IsAccountLocked: IsAccountLockedResponse(initJson));
            }

            var salt = saltProp.GetString()!;
            var serverB = serverBProp.GetString()!;
            var iterations = iterationProp.GetInt32();
            var protocol = initDoc.RootElement.TryGetProperty("protocol", out var proto) ? proto.GetString() ?? "s2k" : "s2k";
            var cValue = initDoc.RootElement.TryGetProperty("c", out var cProp) ? cProp.GetString() : null;

            // Step 5: Compute SRP complete values
            var (m1, m2) = ComputeSrpComplete(appleId, password, salt, serverB, iterations, protocol, aPrivate);

            // Step 6: Send SRP complete with hashcash
            var completeRequest = new HttpRequestMessage(HttpMethod.Post, SignInCompleteUrl);
            AddAppleWidgetHeaders(completeRequest, serviceKey, signInReferer);
            completeRequest.Headers.Add("X-Apple-HC", hashcashToken);

            var completePayload = new Dictionary<string, object>
            {
                ["accountName"] = appleId,
                ["m1"] = m1,
                ["m2"] = m2,
                ["rememberMe"] = false
            };
            if (cValue != null) completePayload["c"] = cValue;

            completeRequest.Content = new StringContent(
                JsonSerializer.Serialize(completePayload),
                Encoding.UTF8, "application/json");

            var completeResponse = await _httpClient.SendAsync(completeRequest);
            UpdatePendingSessionHeaders(completeResponse);

            // Check for 2FA required (409 Conflict)
            if (completeResponse.StatusCode == HttpStatusCode.Conflict)
            {
                _logger.LogInformation("Two-factor authentication required");

                // Save session headers needed for 2FA requests
                _pendingServiceKey = serviceKey;
                _logger.LogInformation($"Session headers - SessionId: {(_pendingSessionId != null ? "present" : "MISSING")}, scnt: {(_pendingScnt != null ? "present" : "MISSING")}");

                var authOptions = await GetAuthOptionsInternalAsync(serviceKey);
                _pendingAuthOptions = authOptions;
                return new AppleAuthResult(false, true, TwoFactorOptions: authOptions);
            }

            if (!completeResponse.IsSuccessStatusCode)
            {
                var error = await completeResponse.Content.ReadAsStringAsync();
                _logger.LogError($"Authentication failed: {error}");
                return new AppleAuthResult(false, false,
                    ErrorMessage: ExtractAppleErrorMessage(error) ?? "Authentication failed: invalid password",
                    IsAccountLocked: IsAccountLockedResponse(error));
            }

            // Success — establish session
            var session = await EstablishSessionAsync(appleId, serviceKey);
            if (session != null)
            {
                _session = session;
                await PersistSessionAsync(session);
                AuthStateChanged?.Invoke();
                return new AppleAuthResult(true, false, Session: session);
            }

            return new AppleAuthResult(false, false, ErrorMessage: "Failed to establish download session");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Authentication failed: {ex.Message}", ex);
            return new AppleAuthResult(false, false, ErrorMessage: $"Authentication error: {ex.Message}");
        }
    }

    public async Task<AppleAuthResult> SubmitTwoFactorCodeAsync(string code, TwoFactorMethod? method = null)
    {
        try
        {
            var serviceKey = _pendingServiceKey ?? await GetServiceKeyAsync();

            string verifyUrl;
            HttpContent content;

            if (method?.Type == "sms" && method.PhoneId.HasValue)
            {
                verifyUrl = $"{AuthUrl}/verify/phone/securitycode";
                content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        phoneNumber = new { id = method.PhoneId.Value },
                        securityCode = new { code },
                        mode = "sms"
                    }),
                    Encoding.UTF8, "application/json");
            }
            else
            {
                verifyUrl = $"{AuthUrl}/verify/trusteddevice/securitycode";
                content = new StringContent(
                    JsonSerializer.Serialize(new { securityCode = new { code } }),
                    Encoding.UTF8, "application/json");
            }

            _logger.LogInformation($"Submitting 2FA code to: {verifyUrl}, SessionId: {(_pendingSessionId != null ? "present" : "MISSING")}, scnt: {(_pendingScnt != null ? "present" : "MISSING")}");

            var request = new HttpRequestMessage(HttpMethod.Post, verifyUrl);
            request.Headers.Add("X-Apple-Widget-Key", serviceKey);
            if (_pendingSessionId != null)
                request.Headers.Add("X-Apple-ID-Session-Id", _pendingSessionId);
            if (_pendingScnt != null)
                request.Headers.Add("scnt", _pendingScnt);
            request.Content = content;

            var response = await _httpClient.SendAsync(request);
            _logger.LogInformation($"2FA response status: {(int)response.StatusCode} {response.StatusCode}");

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.LogError($"2FA verification failed: {error}");
                return new AppleAuthResult(false, false,
                    ErrorMessage: ExtractAppleErrorMessage(error) ?? "Invalid security code",
                    IsAccountLocked: IsAccountLockedResponse(error));
            }

            // Trust this session
            var trustRequest = new HttpRequestMessage(HttpMethod.Get, TrustUrl);
            trustRequest.Headers.Add("X-Apple-Widget-Key", serviceKey);
            if (_pendingSessionId != null)
                trustRequest.Headers.Add("X-Apple-ID-Session-Id", _pendingSessionId);
            if (_pendingScnt != null)
                trustRequest.Headers.Add("scnt", _pendingScnt);
            await _httpClient.SendAsync(trustRequest);

            // Establish download session
            var appleId = _pendingAppleId ?? "unknown";
            var session = await EstablishSessionAsync(appleId, serviceKey);
            if (session != null)
            {
                _session = session;
                await PersistSessionAsync(session);
                AuthStateChanged?.Invoke();
                return new AppleAuthResult(true, false, Session: session);
            }

            return new AppleAuthResult(false, false, ErrorMessage: "Failed to establish session after 2FA");
        }
        catch (Exception ex)
        {
            _logger.LogError($"2FA verification failed: {ex.Message}", ex);
            return new AppleAuthResult(false, false, ErrorMessage: $"2FA error: {ex.Message}");
        }
    }

    public async Task<bool> RequestSmsCodeAsync(TwoFactorMethod phone)
    {
        if (phone.PhoneId == null) return false;

        try
        {
            var serviceKey = _pendingServiceKey ?? await GetServiceKeyAsync();

            var request = new HttpRequestMessage(HttpMethod.Put, $"{AuthUrl}/verify/phone");
            request.Headers.Add("X-Apple-Widget-Key", serviceKey);
            if (_pendingSessionId != null)
                request.Headers.Add("X-Apple-ID-Session-Id", _pendingSessionId);
            if (_pendingScnt != null)
                request.Headers.Add("scnt", _pendingScnt);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    phoneNumber = new { id = phone.PhoneId.Value },
                    mode = "sms"
                }),
                Encoding.UTF8, "application/json");

            var response = await _httpClient.SendAsync(request);
            _logger.LogInformation($"SMS code request response: {(int)response.StatusCode} {response.StatusCode}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to request SMS code: {ex.Message}", ex);
            return false;
        }
    }

    public async Task<bool> ValidateSessionAsync()
    {
        await _restoreSessionTask;
        if (_session == null) return false;

        try
        {
            var renewIfValid = _session.ExpiresAt <= DateTime.UtcNow || ShouldRenewSession(_session, DateTime.UtcNow);
            return await ValidateSessionWithServerAsync(renewIfValid);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Apple Developer session validation failed: {ex.Message}");
            return false;
        }
    }

    public AppleAuthSession? GetSession() => IsAuthenticated ? _session : null;

    public CookieCollection GetAllCookies() => _cookieContainer.GetAllCookies();

    public HttpClient CreateAuthenticatedHttpClient()
    {
        // Share the same CookieContainer so cookies from listDownloads.action
        // flow to the actual download request
        var handler = new SocketsHttpHandler
        {
            CookieContainer = _cookieContainer,
            AllowAutoRedirect = true,
            UseCookies = true
        };
        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        return client;
    }

    public async Task SignOutAsync()
    {
        _session = null;
        SessionValidationMessage = null;
        _pendingAppleId = null;
        _pendingAuthOptions = null;
        _pendingSessionId = null;
        _pendingScnt = null;
        _pendingServiceKey = null;

        ExpireAllCookies();
        await ClearPersistedSessionAsync(clearTrustAndAppleId: true);

        AuthStateChanged?.Invoke();
        _logger.LogInformation("Signed out of Apple Developer");
    }

    // ── Fastlane session import ─────────────────────────────────────────
    // fastlane/spaceship stores a plain YAML cookie jar on disk after a successful
    // `fastlane spaceauth` (or any spaceship) sign-in. Importing it lets a user avoid
    // re-running our SRP sign-in flow, which is the surface Apple's anti-automation
    // detection watches most closely and can trigger account locks (e.g. error -20209).

    private static readonly string[] FastlaneCookieBaseDirs =
    {
        "~/.fastlane/spaceship",
        "~/.spaceship",
    };

    public Task<IReadOnlyList<FastlaneSessionInfo>> DetectFastlaneSessionsAsync()
    {
        var results = new List<FastlaneSessionInfo>();

        foreach (var baseDir in FastlaneCookieBaseDirs)
        {
            var expandedBaseDir = ExpandHomePath(baseDir);
            if (!Directory.Exists(expandedBaseDir)) continue;

            foreach (var accountDir in Directory.EnumerateDirectories(expandedBaseDir))
            {
                var cookieFile = Path.Combine(accountDir, "cookie");
                if (!File.Exists(cookieFile)) continue;

                var appleId = Path.GetFileName(accountDir);
                results.Add(new FastlaneSessionInfo(appleId, cookieFile, File.GetLastWriteTimeUtc(cookieFile)));
            }
        }

        return Task.FromResult<IReadOnlyList<FastlaneSessionInfo>>(results);
    }

    public async Task<AppleAuthResult> ImportFastlaneSessionAsync(string appleId, string cookieFilePath)
    {
        try
        {
            if (!File.Exists(cookieFilePath))
                return new AppleAuthResult(false, false, ErrorMessage: "The fastlane cookie file could not be found.");

            var yaml = await File.ReadAllTextAsync(cookieFilePath);
            var cookies = ParseFastlaneCookies(yaml);
            if (cookies.Count == 0)
                return new AppleAuthResult(false, false, ErrorMessage: "No usable cookies were found in the fastlane session file.");

            var result = await ImportCookiesAsync(appleId, cookies);
            if (!result.Success)
            {
                return new AppleAuthResult(false, false, ErrorMessage:
                    "Apple did not accept the imported fastlane session. It may have expired — run 'fastlane spaceauth' again and retry the import.");
            }

            _logger.LogInformation($"Imported fastlane session for {result.Session?.AppleId ?? appleId}");
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to import fastlane session: {ex.Message}", ex);
            return new AppleAuthResult(false, false, ErrorMessage: $"Failed to import fastlane session: {ex.Message}");
        }
    }

    public async Task<AppleAuthResult> ImportCookiesAsync(string? appleId, IReadOnlyList<AppleAuthCookie> cookies)
    {
        try
        {
            if (cookies == null || cookies.Count == 0)
                return new AppleAuthResult(false, false, ErrorMessage: "No usable Apple session cookies were provided.");

            var addedCount = 0;
            foreach (var cookieDetail in cookies)
            {
                if (cookieDetail.Expires is { } expires && expires <= DateTime.UtcNow)
                    continue;

                try
                {
                    _cookieContainer.Add(CreateCookie(cookieDetail));
                    addedCount++;
                }
                catch (CookieException ex)
                {
                    _logger.LogWarning($"Skipped invalid Apple cookie {cookieDetail.Name}@{cookieDetail.Domain}: {ex.Message}");
                }
            }

            if (addedCount == 0)
                return new AppleAuthResult(false, false, ErrorMessage: "All provided Apple session cookies were expired or invalid.");

            string? serviceKey = null;
            try
            {
                serviceKey = await GetServiceKeyAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Service key lookup during cookie import failed (continuing): {ex.Message}");
            }

            var candidateAppleId = !string.IsNullOrWhiteSpace(appleId)
                ? appleId.Trim()
                : _pendingAppleId;

            var session = await EstablishSessionAsync(candidateAppleId, serviceKey);
            if (session == null)
            {
                return new AppleAuthResult(false, false, ErrorMessage:
                    "Apple did not accept the session cookies. Please complete sign-in and try again.");
            }

            _session = session;
            _pendingAppleId = session.AppleId;
            await PersistSessionAsync(session);
            AuthStateChanged?.Invoke();
            _logger.LogInformation($"Established Apple session from imported cookies for {session.AppleId}");

            return new AppleAuthResult(true, false, Session: session);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to import Apple cookies: {ex.Message}", ex);
            return new AppleAuthResult(false, false, ErrorMessage: $"Failed to import Apple session: {ex.Message}");
        }
    }

    private static string ExpandHomePath(string path)
    {
        if (!path.StartsWith("~", StringComparison.Ordinal)) return path;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, path.TrimStart('~', '/'));
    }

    /// <summary>
    /// Minimal parser for fastlane/spaceship's cookie jar YAML format (an array of
    /// <c>!ruby/object:HTTP::Cookie</c> mappings with fixed keys: name, value, domain,
    /// for_domain, path, secure, httponly, expires, max_age, created_at, accessed_at).
    /// Avoids taking a full YAML library dependency for this narrow, stable schema.
    /// </summary>
    internal static IReadOnlyList<AppleAuthCookie> ParseFastlaneCookies(string yamlContent)
    {
        var cookies = new List<AppleAuthCookie>();

        string? name = null, value = null, domain = null, path = null;
        bool secure = false, httpOnly = false;
        DateTime? expires = null;
        var inCookie = false;

        void FlushCookie()
        {
            if (inCookie && !string.IsNullOrEmpty(name))
            {
                cookies.Add(new AppleAuthCookie(
                    Name: name!,
                    Value: value ?? string.Empty,
                    Domain: domain ?? string.Empty,
                    Path: string.IsNullOrWhiteSpace(path) ? "/" : path!,
                    Expires: expires,
                    Secure: secure,
                    HttpOnly: httpOnly));
            }

            name = value = domain = path = null;
            secure = httpOnly = false;
            expires = null;
            inCookie = false;
        }

        foreach (var rawLine in yamlContent.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.TrimStart().StartsWith("- !ruby/object:", StringComparison.Ordinal))
            {
                FlushCookie();
                inCookie = true;
                continue;
            }

            if (!inCookie) continue;

            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            var separatorIndex = trimmed.IndexOf(':');
            if (separatorIndex < 0) continue;

            var key = trimmed[..separatorIndex].Trim();
            var rawValue = UnquoteYamlScalar(trimmed[(separatorIndex + 1)..].Trim());

            switch (key)
            {
                case "name": name = rawValue; break;
                case "value": value = rawValue; break;
                case "domain": domain = rawValue; break;
                case "path": path = rawValue; break;
                case "secure": secure = string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase); break;
                case "httponly": httpOnly = string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase); break;
                case "expires":
                    if (!string.IsNullOrWhiteSpace(rawValue) &&
                        DateTime.TryParse(rawValue, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedExpires))
                        expires = parsedExpires;
                    break;
            }
        }

        FlushCookie();
        return cookies;
    }

    private static string UnquoteYamlScalar(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1];
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1];
        return value;
    }

    // ── SRP-6a Implementation ───────────────────────────────────────────

    private static (string ABase64, BigInteger aPrivate) ComputeSrpInit()
    {
        // Generate random 256-bit private exponent
        var aBytes = RandomNumberGenerator.GetBytes(32);
        var aPrivate = new BigInteger(aBytes, isUnsigned: true, isBigEndian: true);

        // A = g^a mod N
        var A = BigInteger.ModPow(SrpG, aPrivate, SrpN);
        var ABytes = A.ToByteArray(isUnsigned: true, isBigEndian: true);

        return (Convert.ToBase64String(ABytes), aPrivate);
    }

    private static (string M1Base64, string M2Base64) ComputeSrpComplete(
        string accountName, string password, string saltBase64, string serverBBase64,
        int iterations, string protocol, BigInteger aPrivate)
    {
        var saltBytes = Convert.FromBase64String(saltBase64);
        var BBytes = Convert.FromBase64String(serverBBase64);
        var B = new BigInteger(BBytes, isUnsigned: true, isBigEndian: true);

        // Recompute A from aPrivate
        var A = BigInteger.ModPow(SrpG, aPrivate, SrpN);
        var ABytes = A.ToByteArray(isUnsigned: true, isBigEndian: true);

        // Password derivation: SHA256(password) → PBKDF2
        var passwordHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));

        byte[] derivedKey;
        if (protocol == "s2k_fo")
        {
            // s2k_fo: hex-encode the SHA256 hash, then use hex string bytes as PBKDF2 password
            var passHex = Encoding.UTF8.GetBytes(Convert.ToHexString(passwordHash).ToLowerInvariant());
            derivedKey = Rfc2898DeriveBytes.Pbkdf2(passHex, saltBytes, iterations, HashAlgorithmName.SHA256, 32);
        }
        else
        {
            // s2k: raw SHA256 bytes as PBKDF2 password
            derivedKey = Rfc2898DeriveBytes.Pbkdf2(passwordHash, saltBytes, iterations, HashAlgorithmName.SHA256, 32);
        }

        // x = SHA256(salt || SHA256(0x3A || derivedKey))  — Apple GSA variant (no username in x)
        var innerHash = SHA256.HashData(CombineArrays(new byte[] { 0x3A }, derivedKey));
        var xHash = SHA256.HashData(CombineArrays(saltBytes, innerHash));
        var x = new BigInteger(xHash, isUnsigned: true, isBigEndian: true);

        // u = SHA256(pad(A) || pad(B))
        var uHash = SHA256.HashData(CombineArrays(PadTo(ABytes, PadLength), PadTo(BBytes, PadLength)));
        var u = new BigInteger(uHash, isUnsigned: true, isBigEndian: true);

        // k = SHA256(N || pad(g))
        var gBytes = SrpG.ToByteArray(isUnsigned: true, isBigEndian: true);
        var kHash = SHA256.HashData(CombineArrays(NBytes, PadTo(gBytes, PadLength)));
        var k = new BigInteger(kHash, isUnsigned: true, isBigEndian: true);

        // v = g^x mod N
        var v = BigInteger.ModPow(SrpG, x, SrpN);

        // S = (B - k*v) ^ (a + u*x) mod N
        // Handle negative intermediate: ((B - k*v) % N + N) % N
        var kv = (k * v) % SrpN;
        var diff = (B - kv) % SrpN;
        if (diff.Sign < 0) diff += SrpN;

        var exp = aPrivate + u * x;
        var S = BigInteger.ModPow(diff, exp, SrpN);
        var SBytes = S.ToByteArray(isUnsigned: true, isBigEndian: true);

        // K = SHA256(S) — unpadded
        var K = SHA256.HashData(SBytes);

        // M1 = SHA256(SHA256(N) XOR SHA256(g) || SHA256(accountName) || salt || A || B || K)
        var hashN = SHA256.HashData(NBytes);
        var hashG = SHA256.HashData(PadTo(gBytes, PadLength));
        var xorNg = new byte[hashN.Length];
        for (int i = 0; i < hashN.Length; i++)
            xorNg[i] = (byte)(hashN[i] ^ hashG[i]);

        var hashUser = SHA256.HashData(Encoding.UTF8.GetBytes(accountName));

        var m1Input = CombineArrays(
            xorNg,
            hashUser,
            saltBytes,
            ABytes,
            BBytes,
            K);
        var M1 = SHA256.HashData(m1Input);

        // M2 = SHA256(A || M1 || K)
        var m2Input = CombineArrays(ABytes, M1, K);
        var M2 = SHA256.HashData(m2Input);

        return (Convert.ToBase64String(M1), Convert.ToBase64String(M2));
    }

    // ── Hashcash Implementation ─────────────────────────────────────────

    private async Task<string?> FetchAndMintHashcashAsync(string accountName, string serviceKey)
    {
        // Both XcodesLoginKit (URLRequest.federate) and fastlane/spaceship (fetch_hashcash)
        // fetch the hashcash challenge via GET /appleauth/auth/signin?widgetKey={serviceKey},
        // which also initializes the idmsa.apple.com sign-in widget session cookies (aasp, dslang, site).
        try
        {
            var signInUrlWithKey = $"{SignInUrl}?widgetKey={Uri.EscapeDataString(serviceKey)}";
            using var signInRequest = new HttpRequestMessage(HttpMethod.Get, signInUrlWithKey);
            signInRequest.Headers.Add("X-Apple-Widget-Key", serviceKey);

            using var signInResponse = await _httpClient.SendAsync(signInRequest);
            UpdatePendingSessionHeaders(signInResponse);

            if (TryExtractAndMintHashcash(signInResponse, out var token))
                return token;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"GET signin hashcash request failed: {ex.Message}");
        }

        // Fallback: POST /appleauth/auth/federate with rememberMe=true
        try
        {
            var signInReferer = $"{SignInUrl}?widgetKey={Uri.EscapeDataString(serviceKey)}";
            using var federateRequest = new HttpRequestMessage(HttpMethod.Post, FederateUrl);
            AddAppleWidgetHeaders(federateRequest, serviceKey, signInReferer);
            federateRequest.Content = new StringContent(
                JsonSerializer.Serialize(new { accountName, rememberMe = true }),
                Encoding.UTF8, "application/json");

            using var federateResponse = await _httpClient.SendAsync(federateRequest);
            UpdatePendingSessionHeaders(federateResponse);

            if (TryExtractAndMintHashcash(federateResponse, out var token))
                return token;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Federate hashcash fallback failed: {ex.Message}");
        }

        return null;
    }

    private bool TryExtractAndMintHashcash(HttpResponseMessage response, out string? token)
    {
        token = null;
        string? hcBitsStr = null;
        string? hcChallenge = null;

        if (response.Headers.TryGetValues("X-Apple-HC-Bits", out var bitsValues))
            hcBitsStr = bitsValues.FirstOrDefault();
        if (response.Headers.TryGetValues("X-Apple-HC-Challenge", out var challengeValues))
            hcChallenge = challengeValues.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(hcBitsStr) || string.IsNullOrWhiteSpace(hcChallenge))
            return false;

        if (!int.TryParse(hcBitsStr, out var hcBits) || hcBits <= 0 || hcBits > 32)
        {
            _logger.LogWarning($"Invalid hashcash bits value: {hcBitsStr}");
            return false;
        }

        _logger.LogInformation($"Minting hashcash: {hcBits} bits, challenge: {hcChallenge}");
        token = MintHashcash(hcBits, hcChallenge);
        _logger.LogInformation("Hashcash minted successfully");
        return true;
    }

    private void AddAppleWidgetHeaders(HttpRequestMessage request, string serviceKey, string referer)
    {
        request.Headers.Add("X-Apple-Widget-Key", serviceKey);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("Origin", "https://idmsa.apple.com");
        request.Headers.Referrer = new Uri(referer);
        if (!string.IsNullOrEmpty(_pendingSessionId))
            request.Headers.Add("X-Apple-ID-Session-Id", _pendingSessionId);
        if (!string.IsNullOrEmpty(_pendingScnt))
            request.Headers.Add("scnt", _pendingScnt);
    }

    private void UpdatePendingSessionHeaders(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Apple-ID-Session-Id", out var sidValues))
        {
            var sid = sidValues.FirstOrDefault();
            if (!string.IsNullOrEmpty(sid))
                _pendingSessionId = sid;
        }

        if (response.Headers.TryGetValues("scnt", out var scntValues))
        {
            var scnt = scntValues.FirstOrDefault();
            if (!string.IsNullOrEmpty(scnt))
                _pendingScnt = scnt;
        }
    }

    private static string MintHashcash(int bits, string challenge)
    {
        var date = DateTime.UtcNow.ToString("yyMMddHHmmss");

        for (long counter = 0; ; counter++)
        {
            var stamp = $"1:{bits}:{date}:{challenge}::{counter}";
            var hash = SHA1.HashData(Encoding.UTF8.GetBytes(stamp));

            if (HasLeadingZeroBits(hash, bits))
                return stamp;
        }
    }

    private static bool HasLeadingZeroBits(byte[] hash, int requiredBits)
    {
        int fullBytes = requiredBits / 8;
        int remainingBits = requiredBits % 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (hash[i] != 0) return false;
        }

        if (remainingBits > 0)
        {
            // Check the top `remainingBits` bits of the next byte are zero
            var mask = (byte)(0xFF << (8 - remainingBits));
            if ((hash[fullBytes] & mask) != 0) return false;
        }

        return true;
    }

    // ── Helper Methods ──────────────────────────────────────────────────

    private static byte[] PadTo(byte[] data, int length)
    {
        if (data.Length >= length) return data;
        var padded = new byte[length];
        Buffer.BlockCopy(data, 0, padded, length - data.Length, data.Length);
        return padded;
    }

    private static byte[] CombineArrays(params byte[][] arrays)
    {
        int totalLength = 0;
        foreach (var arr in arrays) totalLength += arr.Length;

        var result = new byte[totalLength];
        int offset = 0;
        foreach (var arr in arrays)
        {
            Buffer.BlockCopy(arr, 0, result, offset, arr.Length);
            offset += arr.Length;
        }
        return result;
    }

    // ── Private helpers ─────────────────────────────────────────────────

    /// <summary>
    /// Extracts Apple's human-readable "message" field from an error response body
    /// (e.g. serviceErrors[0].message for account locked or invalid credentials), so the UI
    /// can surface the real reason instead of a generic "invalid password" message.
    /// </summary>
    internal static string? ExtractAppleErrorMessage(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var arrayName in new[] { "serviceErrors", "service_errors", "validationErrors", "errors" })
            {
                if (root.TryGetProperty(arrayName, out var errorsArray) && errorsArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errorsArray.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;

                        var nestedMessage = TryGetNonEmptyString(item, "message")
                            ?? TryGetNonEmptyString(item, "description")
                            ?? TryGetNonEmptyString(item, "title");
                        if (nestedMessage != null)
                            return NormalizeAppleMessage(nestedMessage);
                    }
                }
            }

            var directMessage = TryGetNonEmptyString(root, "message")
                ?? TryGetNonEmptyString(root, "errorMessage")
                ?? TryGetNonEmptyString(root, "description");
            if (directMessage != null)
                return NormalizeAppleMessage(directMessage);
        }
        catch (JsonException)
        {
            // Not JSON, or unexpected shape — fall back to the caller's default message.
        }

        return null;
    }

    private static string? TryGetNonEmptyString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static string NormalizeAppleMessage(string message) =>
        message.Replace('\u00A0', ' ').Trim();

    /// <summary>
    /// Apple's account-lock code, returned when its anti-automation/security heuristics have
    /// locked the idmsa sign-in surface (distinct from an ordinary wrong-password error).
    /// Once seen, the UI should stop retrying SRP sign-in and guide the user to unlock it.
    /// </summary>
    private const string AccountLockedErrorCode = "-20209";

    internal static bool IsAccountLockedResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (HasErrorCode(root, AccountLockedErrorCode))
                return true;

            foreach (var arrayName in new[] { "serviceErrors", "service_errors", "validationErrors", "errors" })
            {
                if (root.TryGetProperty(arrayName, out var errorsArray) && errorsArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errorsArray.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && HasErrorCode(item, AccountLockedErrorCode))
                            return true;
                    }
                }
            }

            var message = ExtractAppleErrorMessage(responseBody);
            if (message != null
                && message.Contains("locked", StringComparison.OrdinalIgnoreCase)
                && message.Contains("iforgot.apple.com", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch (JsonException)
        {
            // Not JSON, or unexpected shape.
        }

        return false;
    }

    private static bool HasErrorCode(JsonElement element, string expectedCode)
    {
        if (!element.TryGetProperty("code", out var codeProp))
            return false;

        var code = codeProp.ValueKind == JsonValueKind.String
            ? codeProp.GetString()?.Trim()
            : codeProp.ValueKind == JsonValueKind.Number ? codeProp.GetRawText().Trim() : null;
        return string.Equals(code, expectedCode, StringComparison.Ordinal);
    }

    internal static async Task<string> GetServiceKeyAsync(HttpMessageHandler? handler = null)
    {
        // Olympus app/config no longer exists. ASC's logout redirect advertises its
        // current widget key. Never send session cookies or follow the signout redirect.
        using var cleanClient = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        });
        cleanClient.DefaultRequestHeaders.Add("User-Agent", "MauiSherpa");

        using var response = await cleanClient.GetAsync(ServiceKeyDiscoveryUrl);
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
        {
            throw new HttpRequestException(
                $"Unable to get Apple auth service key: Apple returned HTTP {(int)response.StatusCode}. Please try again later.",
                null, response.StatusCode);
        }

        var location = response.Headers.Location;
        if (location is not { IsAbsoluteUri: true }
            || location.Scheme != Uri.UriSchemeHttps
            || location.Host != "idmsa.apple.com"
            || !location.IsDefaultPort
            || location.UserInfo.Length != 0
            || location.AbsolutePath != "/appleauth/signout")
            throw new InvalidOperationException("Unable to get Apple auth service key: Apple returned an unexpected signout redirect.");

        var key = HttpUtility.ParseQueryString(location.Query)["widgetKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            throw new InvalidOperationException("Unable to get Apple auth service key: Apple's signout redirect did not contain a valid widget key.");

        return key;
    }

    private async Task<AppleAuthOptions?> GetAuthOptionsInternalAsync(string serviceKey)
    {
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, AuthUrl);
            request.Headers.Add("X-Apple-Widget-Key", serviceKey);
            if (_pendingSessionId != null)
                request.Headers.Add("X-Apple-ID-Session-Id", _pendingSessionId);
            if (_pendingScnt != null)
                request.Headers.Add("scnt", _pendingScnt);

            var response = await _httpClient.SendAsync(request);
            var json = await response.Content.ReadAsStringAsync();
            _logger.LogInformation($"Auth options response: {(int)response.StatusCode}, body: {json[..Math.Min(json.Length, 500)]}");
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(json);

            // hsa2 accounts support trusted device codes even without trustedDeviceCount
            var isHsa2 = doc.RootElement.TryGetProperty("authenticationType", out var authType) &&
                         authType.GetString() == "hsa2";
            var canUseDevice = isHsa2 ||
                               (doc.RootElement.TryGetProperty("trustedDeviceCount", out var tdCount) &&
                                tdCount.GetInt32() > 0);

            var phones = new List<TwoFactorMethod>();
            if (doc.RootElement.TryGetProperty("trustedPhoneNumbers", out var phonesArr))
            {
                foreach (var phone in phonesArr.EnumerateArray())
                {
                    var number = phone.TryGetProperty("numberWithDialCode", out var n) ? n.GetString() : null;
                    var id = phone.TryGetProperty("id", out var pid) ? pid.GetInt32() : (int?)null;
                    phones.Add(new TwoFactorMethod("sms", number, id));
                }
            }

            return new AppleAuthOptions(canUseDevice, phones);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to get auth options: {ex.Message}", ex);
            return new AppleAuthOptions(true, []);
        }
    }

    private async Task<AppleAuthSession?> EstablishSessionAsync(string? appleId, string? serviceKey = null)
    {
        try
        {
            var resolvedAppleId = string.IsNullOrWhiteSpace(appleId) || appleId == "unknown"
                ? _pendingAppleId
                : appleId.Trim();

            var request = new HttpRequestMessage(HttpMethod.Get, OlympusSessionUrl);
            if (!string.IsNullOrWhiteSpace(serviceKey))
                request.Headers.Add("X-Apple-Widget-Key", serviceKey);

            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                var olympusEmail = ExtractOlympusEmail(body);
                if (!string.IsNullOrWhiteSpace(olympusEmail))
                    resolvedAppleId ??= olympusEmail;

                return CreateSessionFromCurrentCookies(resolvedAppleId ?? "Apple Developer", DateTime.UtcNow);
            }

            // Fallback for Apple Developer accounts that can download Xcode on developer.apple.com
            // without belonging to an App Store Connect team (where olympus/v1/session returns 401/403).
            if (await ValidateDeveloperDownloadsSessionAsync() == true)
            {
                return CreateSessionFromCurrentCookies(resolvedAppleId ?? "Apple Developer", DateTime.UtcNow);
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to establish session: {ex.Message}", ex);
            return null;
        }
    }

    private static string? ExtractOlympusEmail(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("user", out var userProp)
                && userProp.ValueKind == JsonValueKind.Object
                && userProp.TryGetProperty("emailAddress", out var emailProp)
                && emailProp.ValueKind == JsonValueKind.String)
            {
                var email = emailProp.GetString();
                if (!string.IsNullOrWhiteSpace(email))
                    return email.Trim();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private async Task<bool?> ValidateDeveloperDownloadsSessionAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var listRequest = new HttpRequestMessage(HttpMethod.Post, DeveloperListDownloadsUrl);
            listRequest.Headers.Add("Accept", "application/json");

            using var listResponse = await _httpClient.SendAsync(listRequest, timeout.Token);
            if (!listResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning($"Apple download session check returned HTTP {(int)listResponse.StatusCode}");
                return listResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? false
                    : null;
            }

            var body = await ReadPossiblyGzippedBodyAsync(listResponse, timeout.Token);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("resultCode", out var rcProp)
                && rcProp.ValueKind == JsonValueKind.Number
                && rcProp.TryGetInt32(out var resultCode))
            {
                _logger.LogInformation($"Apple download session check resultCode: {resultCode}");
                if (resultCode == 0)
                    return true;
                if (resultCode == 1100)
                    return false;
            }
            _logger.LogWarning("Apple download session check returned an unrecognized response");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            _logger.LogWarning($"Developer portal session check failed: {ex.Message}");
        }

        return null;
    }

    // Apple's downloadws endpoint can return a gzip body without a Content-Encoding header,
    // which bypasses the handler's automatic decompression.
    internal static async Task<byte[]> ReadPossiblyGzippedBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length < 2 || bytes[0] != 0x1F || bytes[1] != 0x8B)
            return bytes;

        using var input = new MemoryStream(bytes);
        using var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        await gzip.CopyToAsync(output, ct);
        return output.ToArray();
    }

    private async Task PersistSessionAsync(AppleAuthSession session)
    {
        SessionValidationMessage = null;
        try
        {
            var json = JsonSerializer.Serialize(session);
            await _secureStorage.SetAsync(SecureStorageSessionKey, json);
            await _secureStorage.SetAsync(SecureStorageAppleIdKey, session.AppleId);
            await PersistTrustCookiesAsync(session.CookieDetails, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to persist session: {ex.Message}");
        }
    }

    private async Task PersistTrustCookiesAsync(IReadOnlyList<AppleAuthCookie>? cookies, DateTime nowUtc)
    {
        if (cookies == null || cookies.Count == 0)
            return;

        var trustCookies = ExtractTrustCookies(cookies, nowUtc);
        if (trustCookies.Count == 0)
            return;

        var json = JsonSerializer.Serialize(trustCookies);
        await _secureStorage.SetAsync(SecureStorageTrustCookiesKey, json);
    }

    internal static IReadOnlyList<AppleAuthCookie> ExtractTrustCookies(
        IEnumerable<AppleAuthCookie> cookies,
        DateTime nowUtc)
    {
        var result = new List<AppleAuthCookie>();
        foreach (var cookie in cookies)
        {
            if (!IsTrustCookieName(cookie.Name))
                continue;

            var expires = cookie.Expires is { } exp && exp > nowUtc
                ? exp
                : nowUtc.Add(PersistedSessionFallbackLifetime);

            result.Add(cookie with { Expires = expires });
        }

        return result;
    }

    internal static bool IsTrustCookieName(string name) =>
        name.StartsWith("DES", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "aasp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "acn01", StringComparison.OrdinalIgnoreCase);

    private async Task TryRestoreSessionAsync()
    {
        try
        {
            var savedAppleId = await _secureStorage.GetAsync(SecureStorageAppleIdKey);
            if (!string.IsNullOrWhiteSpace(savedAppleId))
                _pendingAppleId = savedAppleId;

            await RestoreTrustCookiesAsync();

            var json = await _secureStorage.GetAsync(SecureStorageSessionKey);
            if (json == null) return;

            var session = JsonSerializer.Deserialize<AppleAuthSession>(json);
            if (session != null)
            {
                _session = session;
                _pendingAppleId ??= session.AppleId;
                RestoreCookies(session);
                _logger.LogInformation("Checking restored Apple download session with Apple");
                await ValidateSessionWithServerAsync(renewIfValid: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to restore session: {ex.Message}");
        }
    }

    private async Task RestoreTrustCookiesAsync()
    {
        try
        {
            var trustJson = await _secureStorage.GetAsync(SecureStorageTrustCookiesKey);
            if (string.IsNullOrWhiteSpace(trustJson))
                return;

            var trustCookies = JsonSerializer.Deserialize<List<AppleAuthCookie>>(trustJson);
            if (trustCookies == null || trustCookies.Count == 0)
                return;

            foreach (var cookieDetail in trustCookies)
            {
                if (cookieDetail.Expires is { } expires && expires <= DateTime.UtcNow)
                    continue;

                try
                {
                    _cookieContainer.Add(CreateCookie(cookieDetail));
                }
                catch (CookieException ex)
                {
                    _logger.LogWarning($"Failed to restore Apple trust cookie {cookieDetail.Name}@{cookieDetail.Domain}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to restore Apple trust cookies: {ex.Message}");
        }
    }

    private async Task<bool> ValidateSessionWithServerAsync(bool renewIfValid)
    {
        var session = _session;
        if (session == null) return false;

        // App Store Connect can accept a session whose Developer Downloads authorization has expired.
        var downloadSessionValid = await ValidateDeveloperDownloadsSessionAsync();
        if (!ReferenceEquals(_session, session))
            return false;

        if (downloadSessionValid == true)
        {
            if (renewIfValid)
                await RenewSessionFromCurrentCookiesAsync();
            else if (SessionValidationMessage != null)
            {
                SessionValidationMessage = null;
                AuthStateChanged?.Invoke();
            }

            return true;
        }

        if (downloadSessionValid == false)
        {
            _pendingAppleId = session.AppleId;
            await PersistTrustCookiesAsync(session.CookieDetails, DateTime.UtcNow);
            ExpireShortLivedSessionCookies();
            await ClearPersistedSessionAsync(clearTrustAndAppleId: false);
            _session = null;
            SessionValidationMessage = "Your Apple download session has expired or was rejected. Sign in again to check AEA availability and download Xcode.";
            AuthStateChanged?.Invoke();
            _logger.LogInformation("Apple rejected the download session; cleared active session while preserving device trust cookies");
            return false;
        }

        const string message = "Could not verify your Apple download session. Your saved login has been kept. Refresh to try again.";
        if (SessionValidationMessage != message)
        {
            SessionValidationMessage = message;
            AuthStateChanged?.Invoke();
        }
        _logger.LogWarning("Apple download session could not be verified; preserving saved session");
        return false;
    }

    private async Task RenewSessionFromCurrentCookiesAsync()
    {
        if (_session == null) return;

        var refreshedSession = CreateSessionFromCurrentCookies(_session.AppleId, DateTime.UtcNow);
        _session = refreshedSession;
        await PersistSessionAsync(refreshedSession);
        AuthStateChanged?.Invoke();
        _logger.LogInformation($"Renewed Apple Developer session for {refreshedSession.AppleId} until {refreshedSession.ExpiresAt:u}");
    }

    private async Task ClearPersistedSessionAsync(bool clearTrustAndAppleId = false)
    {
        await _secureStorage.RemoveAsync(SecureStorageSessionKey);
        if (clearTrustAndAppleId)
        {
            await _secureStorage.RemoveAsync(SecureStorageTrustCookiesKey);
            await _secureStorage.RemoveAsync(SecureStorageAppleIdKey);
        }
    }

    private void ExpireShortLivedSessionCookies()
    {
        foreach (Cookie cookie in _cookieContainer.GetAllCookies())
        {
            if (IsTrustCookieName(cookie.Name)
                || string.Equals(cookie.Name, "dslang", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cookie.Name, "site", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cookie.Expired = true;
        }
    }

    private void ExpireAllCookies()
    {
        foreach (Cookie cookie in _cookieContainer.GetAllCookies())
        {
            cookie.Expired = true;
        }
    }

    private AppleAuthSession CreateSessionFromCurrentCookies(string appleId, DateTime nowUtc)
    {
        var allCookies = _cookieContainer.GetAllCookies();
        var cookieDetails = CaptureCookieDetails(allCookies);
        var cookies = CreateLegacyCookieMap(cookieDetails);
        var expiresAt = CalculateSessionExpiresAt(cookieDetails, nowUtc);
        _logger.LogInformation($"Session cookies: {string.Join(", ", allCookies.Select(c => $"{c.Name}@{c.Domain}"))}");

        return new AppleAuthSession(
            AppleId: appleId,
            Cookies: cookies,
            ExpiresAt: expiresAt,
            CookieDetails: cookieDetails
        );
    }

    internal static IReadOnlyList<AppleAuthCookie> CaptureCookieDetails(CookieCollection cookies)
    {
        var result = new List<AppleAuthCookie>();
        foreach (Cookie cookie in cookies)
        {
            result.Add(new AppleAuthCookie(
                Name: cookie.Name,
                Value: cookie.Value,
                Domain: cookie.Domain,
                Path: string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
                Expires: NormalizeCookieExpiration(cookie.Expires),
                Secure: cookie.Secure,
                HttpOnly: cookie.HttpOnly));
        }

        return result;
    }

    internal static DateTime CalculateSessionExpiresAt(IReadOnlyList<AppleAuthCookie> cookies, DateTime nowUtc)
    {
        var latestCookieExpiration = cookies
            .Select(cookie => cookie.Expires)
            .Where(expires => expires.HasValue && expires.Value > nowUtc)
            .Select(expires => expires!.Value)
            .DefaultIfEmpty()
            .Max();

        return latestCookieExpiration == default
            ? nowUtc.Add(PersistedSessionFallbackLifetime)
            : latestCookieExpiration;
    }

    internal static bool ShouldRenewSession(AppleAuthSession session, DateTime nowUtc) =>
        session.ExpiresAt > nowUtc &&
        session.ExpiresAt <= nowUtc.Add(SessionRenewalThreshold);

    private static DateTime? NormalizeCookieExpiration(DateTime expires)
    {
        if (expires == DateTime.MinValue)
            return null;

        return expires.Kind == DateTimeKind.Utc
            ? expires
            : expires.ToUniversalTime();
    }

    private static Dictionary<string, string> CreateLegacyCookieMap(IEnumerable<AppleAuthCookie> cookies)
    {
        var legacyCookies = new Dictionary<string, string>();
        foreach (var cookie in cookies)
        {
            legacyCookies[$"{cookie.Domain}|{cookie.Name}"] = cookie.Value;
        }

        return legacyCookies;
    }

    private void RestoreCookies(AppleAuthSession session)
    {
        var cookieDetails = session.CookieDetails is { Count: > 0 }
            ? session.CookieDetails
            : CreateCookieDetailsFromLegacyMap(session.Cookies);

        foreach (var cookieDetail in cookieDetails)
        {
            if (cookieDetail.Expires is { } expires && expires <= DateTime.UtcNow)
                continue;

            try
            {
                _cookieContainer.Add(CreateCookie(cookieDetail));
            }
            catch (CookieException ex)
            {
                _logger.LogWarning($"Failed to restore Apple session cookie {cookieDetail.Name}@{cookieDetail.Domain}: {ex.Message}");
            }
        }
    }

    private static IReadOnlyList<AppleAuthCookie> CreateCookieDetailsFromLegacyMap(Dictionary<string, string> cookies)
    {
        var cookieDetails = new List<AppleAuthCookie>();
        foreach (var (key, value) in cookies)
        {
            string domain, name;
            if (key.Contains('|'))
            {
                var parts = key.Split('|', 2);
                domain = parts[0];
                name = parts[1];
            }
            else
            {
                domain = ".apple.com";
                name = key;
            }

            cookieDetails.Add(new AppleAuthCookie(
                Name: name,
                Value: value,
                Domain: domain,
                Path: "/",
                Expires: null,
                Secure: false,
                HttpOnly: false));
        }

        return cookieDetails;
    }

    internal static Cookie CreateCookie(AppleAuthCookie cookieDetail)
    {
        var value = cookieDetail.Value ?? string.Empty;

        // Apple's idmsa.apple.com expects 2FA trust cookies (DES*) to be quoted in the Cookie header
        // (e.g. DES5c148...="HSARM...==SRVT"), matching fastlane/spaceship's cookie jar workaround.
        if (cookieDetail.Name.StartsWith("DES", StringComparison.OrdinalIgnoreCase)
            && value.Length > 0
            && !(value.StartsWith('"') && value.EndsWith('"')))
        {
            value = $"\"{value}\"";
        }

        var domain = string.IsNullOrWhiteSpace(cookieDetail.Domain)
            ? ".apple.com"
            : cookieDetail.Domain.Trim();

        // In .NET's CookieContainer, new Cookie(..., "apple.com") without a leading dot is treated
        // as host-only (m_domain_implicit = true) and will NOT be sent to subdomains such as
        // appstoreconnect.apple.com or developer.apple.com.
        if (string.Equals(domain, "apple.com", StringComparison.OrdinalIgnoreCase))
            domain = ".apple.com";

        var cookie = new Cookie(
            cookieDetail.Name,
            value,
            string.IsNullOrWhiteSpace(cookieDetail.Path) ? "/" : cookieDetail.Path,
            domain)
        {
            Secure = cookieDetail.Secure,
            HttpOnly = cookieDetail.HttpOnly
        };

        if (cookieDetail.Expires is { } expires)
            cookie.Expires = expires;

        return cookie;
    }
}
