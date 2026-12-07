using System.Net;
using System.Text.RegularExpressions;

namespace HuaweiHROverlay.Core;

/// <summary>
/// Loopback listener binding, origin validation, and input validation helpers
/// for the local HTTP and WebSocket servers.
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
    /// Starts an HttpListener strictly on local loopback prefixes:
    /// http://localhost:&lt;port&gt;/ and (when permitted by the OS) http://127.0.0.1:&lt;port&gt;/.
    ///
    /// On Windows without Administrator URLACL permissions, HTTP.sys can reject explicit
    /// 127.0.0.1 prefixes with Error 5 (Access Denied) while allowing localhost; in that
    /// case this helper falls back cleanly to http://localhost:&lt;port&gt;/.
    /// IPv6 literal prefixes ([::1]) are intentionally not bound so origin rules and
    /// listener bindings match identically across Windows, Linux, and macOS.
    /// </summary>
    public static HttpListener StartLoopbackListener(int port, out bool boundIpv4Literal)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");

        try
        {
            listener.Start();
            boundIpv4Literal = true;
            return listener;
        }
        catch (HttpListenerException ex) when (OperatingSystem.IsWindows() && ex.ErrorCode == 5)
        {
            listener.Close();
        }

        var fallback = new HttpListener();
        fallback.Prefixes.Add($"http://localhost:{port}/");
        fallback.Start();
        boundIpv4Literal = false;
        return fallback;
    }

    /// <summary>
    /// Validates an HTTP/WebSocket Origin header against the bound local loopback overlay origins.
    ///
    /// Security design note:
    /// - Browsers always attach an Origin header for cross-origin fetch/XHR and WebSocket upgrades,
    ///   so restricting non-empty Origin headers strictly to http://localhost:&lt;httpPort&gt; and
    ///   http://127.0.0.1:&lt;httpPort&gt; matches actual listener bindings and blocks untrusted web pages
    ///   from reading local telemetry or opening WebSocket connections.
    /// - IPv6 literal origins (http://[::1]:&lt;httpPort&gt;) are not allowed because listeners do not
    ///   bind IPv6 literal prefixes.
    /// - Non-browser local clients (e.g., CLI tools, local integrations, tests) omit Origin;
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
            || string.Equals(host, "127.0.0.1", StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that the transport-layer remote socket address is a local loopback address
    /// (allowing 127.0.0.1, ::1 when localhost resolves to IPv6 loopback, and IPv4-mapped loopback).
    /// </summary>
    public static bool IsLoopbackRemoteEndpoint(IPAddress? address)
    {
        if (address == null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4())) return true;
        return false;
    }
}
