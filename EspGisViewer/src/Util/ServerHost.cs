using System;
using System.Text.RegularExpressions;
using System.Web;
namespace EspGisViewer.Util
{
    public static class ServerHost
    {
        // Behind a reverse proxy (an Application Gateway, a WAF, a load balancer) the request's Host header is
        // the proxy's backend address, so links built from it point clients at a host they can't or shouldn't
        // use. Links therefore use the host and scheme the proxy reports the client used. This trusts the
        // client no more than the Host header already does.

        // host or host:port, IPv6 in brackets; nothing that could add a path, query or credentials to a link
        private static readonly Regex HostPattern = new Regex(@"^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.-]+)(:\d{1,5})?$", RegexOptions.Compiled);

        public static string GetServerUrl(HttpRequest req, string accessToken = null, bool requireSlash = false)
        {
            var serverUrl = BuildServerUrl(req.Url.Scheme, req.Url.Host, req.Url.Port, req.ApplicationPath,
                name => req.Headers[name]);
            // if (accessTokensEnabled()) {
            //     serverUrl += $"/{req.params.accessToken}"
            // }
            if (Authentication.AccessTokensEnabled())
            {
                serverUrl += $"{accessToken}";
            }

            if (requireSlash && !serverUrl.EndsWith("/"))
            {
                serverUrl += "/";
            }

            return serverUrl;
        }

        /// <summary>
        /// Builds the server's base URL. The host comes from X-Original-Host (which Azure Application
        /// Gateway sends by default) and the scheme from X-Forwarded-Proto; without them, from the
        /// request. Invalid header values are ignored.
        /// </summary>
        public static string BuildServerUrl(string scheme, string host, int port, string applicationPath,
            Func<string, string> header)
        {
            var authority = $"{host}:{port}";
            var protocol = scheme;

            var forwardedHost = FirstValue(header("X-Original-Host"));
            if (forwardedHost != null && HostPattern.IsMatch(forwardedHost))
            {
                authority = forwardedHost;
            }

            var forwardedProto = FirstValue(header("X-Forwarded-Proto"))?.ToLowerInvariant();
            if (forwardedProto == "http" || forwardedProto == "https")
            {
                protocol = forwardedProto;
            }

            return $"{protocol}://{authority}{applicationPath}";
        }

        // a proxy chain can append values ("a, b"); the first is the one the client sent
        private static string FirstValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }
            var first = value.Split(',')[0].Trim();
            return first.Length == 0 ? null : first;
        }
    }
}
