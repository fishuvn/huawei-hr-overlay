using System.Text.RegularExpressions;

namespace HuaweiHROverlay.Core;

/// <summary>
/// Loopback origin and input validation helpers for the local HTTP and WebSocket servers.
/// </summary>
public static partial class LocalServerSecurity
{
    public const int MaxDeviceIdLength = 64;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidDeviceIdRegex();

    /// <summary>
    /// Validates a BLE/simulator device identifier used in URL paths or query parameters.
    /// Allows 1..64 ASCII alphanumeric, hyphen, or underscore characters.
    /// </summary>
    public static bool TryValidateDeviceId(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string trimmed = raw.Trim();
        if (trimmed.Length > MaxDeviceIdLength || !ValidDeviceIdRegex().IsMatch(trimmed))
            return false;

        normalized = trimmed.ToUpperInvariant();
        return true;
    }

    /// <summary>
    /// Validates an HTTP/WebSocket Origin header against the local loopback overlay origin.
    ///
    /// Security design note:
    /// - Browsers always attach an Origin header for cross-origin XHR/fetch and WebSocket upgrades,
    ///   so restricting non-empty Origin headers to http://localhost:&lt;httpPort&gt;,
    ///   http://127.0.0.1:&lt;httpPort&gt;, or http://[::1]:&lt;httpPort&gt; blocks malicious web pages
    ///   from reading telemetry or opening WebSocket connections to localhost.
    /// - Non-browser native clients (e.g., CLI tools, local integrations, tests) omit Origin;
    ///   set <paramref name="allowMissingOrigin"/> = true for WebSocket connections where
    ///   non-browser local clients are deliberately supported.
    /// </summary>
    public static bool IsAllowedOrigin(string? originHeader, int allowedHttpPort, bool allowMissingOrigin)
    {
        if (string.IsNullOrWhiteSpace(originHeader))
            return allowMissingOrigin;

        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        if (uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath))
            return false;

        if (uri.Port != allowedHttpPort)
            return false;

        string host = uri.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(host, "::1", StringComparison.Ordinal)
            || string.Equals(host, "[::1]", StringComparison.Ordinal);
    }

    public static bool IsLoopbackRemoteEndpoint(System.Net.IPAddress? address)
    {
        if (address == null) return false;
        if (System.Net.IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6 && System.Net.IPAddress.IsLoopback(address.MapToIPv4())) return true;
        return false;
    }
}
