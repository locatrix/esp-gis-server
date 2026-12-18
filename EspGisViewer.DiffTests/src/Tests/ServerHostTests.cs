using System;
using System.Collections.Generic;
using EspGisViewer.Util;
using NUnit.Framework;

namespace EspGisViewer.DiffTests.Tests
{
    [TestFixture]
    public class ServerHostTests
    {
        private static Func<string, string> Headers(params string[] nameValues)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < nameValues.Length; i += 2)
            {
                headers[nameValues[i]] = nameValues[i + 1];
            }
            return name => headers.TryGetValue(name, out var value) ? value : null;
        }

        private static string Build(Func<string, string> headers) =>
            ServerHost.BuildServerUrl("http", "backend.internal", 8080, "/", headers);

        [Test]
        public void IgnoresXForwardedHost()
        {
            var url = Build(Headers("X-Forwarded-Host", "gis.example.com"));
            Assert.That(url, Is.EqualTo("http://backend.internal:8080/"));
        }

        [Test]
        public void WithoutProxyHeadersUsesTheRequest()
        {
            Assert.That(Build(Headers()), Is.EqualTo("http://backend.internal:8080/"));
        }

        [Test]
        public void UsesOriginalHostAndProtoFromApplicationGateway()
        {
            var url = Build(Headers("X-Original-Host", "gis.example.com", "X-Forwarded-Proto", "HTTPS"));
            Assert.That(url, Is.EqualTo("https://gis.example.com/"));
        }

        [Test]
        public void TakesFirstValueOfAChainAndKeepsItsPort()
        {
            var url = Build(Headers("X-Original-Host", "gis.example.com:8443, proxy.internal"));
            Assert.That(url, Is.EqualTo("http://gis.example.com:8443/"));
        }

        [TestCase("evil.example.com/path")]
        [TestCase("user@evil.example.com")]
        [TestCase("evil.example.com?x=1")]
        [TestCase("evil.example.com\r\nX: y")]
        public void IgnoresInvalidHosts(string forwardedHost)
        {
            var url = Build(Headers("X-Original-Host", forwardedHost, "X-Forwarded-Proto", "javascript"));
            Assert.That(url, Is.EqualTo("http://backend.internal:8080/"));
        }
    }
}
