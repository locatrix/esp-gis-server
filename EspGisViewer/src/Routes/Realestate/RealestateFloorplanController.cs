using System;
using System.Collections.Generic;
using System.Runtime.Caching;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Hosting;
using EspGisViewer.Data;
using EspGisViewer.Util;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;

namespace EspGisViewer.Routes.Realestate
{
    public class RealestateFloorplanController
    {
        public const string RealestatePinsFeatureset = "realestate_pins";

        private const int PageNavigationTimeoutMs = 30000;
        private const int NextDataTimeoutMs = 30000;
        private const int DomainRequestIntervalMs = 1000;
        private const int BrowserInstallTimeoutMs = 60000;
        private const int DomainRequestQueueTimeoutMs = 60000;
        private static readonly TimeSpan TransientErrorCacheDuration = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan FloorplanHitCacheDuration = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan FloorplanMissCacheDuration = TimeSpan.FromMinutes(10);
        private const string FloorplanCacheKeyPrefix = "realestate-floorplan:";
        private const string DomainLinkColumnName = "domainLink";
        private const string FloorplanNotFoundMessage = "Floorplan not found";
        private const string AccessDeniedPageTitle = "Access Denied";
        private const string FloorplanTimeoutMessage = "Timed out while waiting to fetch floorplan, please try again later.";
        private static readonly ObjectCache FloorplanCache = MemoryCache.Default;
        private static readonly SemaphoreSlim DomainRequestLock = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim BrowserLaunchLock = new SemaphoreSlim(1, 1);
        private static DateTime _lastDomainRequestUtc = DateTime.MinValue;
        private static IBrowserContext _browserContext;
        private static IPlaywright _playwright;

        private static readonly Lazy<Task> Setup = new Lazy<Task>(() => Task.Run(InstallBrowser));

        private static readonly Regex ResolutionRegex = new Regex(
            @"""resolution"":\{""height"":(\d+),""width"":(\d+)\}",
            RegexOptions.Compiled);

        private static readonly Regex FitInRegex = new Regex(
            @"/fit-in/(\d+)x(\d+)/",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex BaseSizeRegex = new Regex(
            @"-w(\d+)-h(\d+)(?:$|[^\d])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly DataSource _dataSource;

        public RealestateFloorplanController(DataSource dataSource)
        {
            HostingEnvironment.RegisterObject(new BrowserShutdown());
            _dataSource = dataSource;
        }

        private class FloorplanLookup
        {
            [SQLite.Column("domainLink")]
            public string DomainLink { get; set; }
        }

        public async Task Handle(HttpContext context, Dictionary<string, string> parameters)
        {
            if (!int.TryParse(parameters.GetValue("featureId"), out var featureId))
            {
                WritePlainText(context, 400, "Invalid feature id");
                return;
            }

            await _dataSource.Refresh(false);

            if (!await HasDomainLinkColumn())
            {
                WritePlainText(context, 404, FloorplanNotFoundMessage);
                return;
            }

            var records = await _dataSource.TilesAndFeatures.QueryAsync<FloorplanLookup>(/* sql */ @"
                SELECT domainLink
                FROM realestate_pins
                WHERE id = ?
                LIMIT 1
            ", featureId);

            var domainLink = records.Count > 0 ? records[0].DomainLink : null;
            if (string.IsNullOrWhiteSpace(domainLink))
            {
                WritePlainText(context, 404, FloorplanNotFoundMessage);
                return;
            }

            FloorplanResult floorplanResult;
            try
            {
                try
                {
                    floorplanResult =
                        await GetCachedFloorplanResult(domainLink, context.Response.ClientDisconnectedToken);
                }
                catch (TimeoutException)
                {
                    WritePlainText(context, 503, FloorplanTimeoutMessage);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(floorplanResult.Error))
                {
                    WritePlainText(context, 502, floorplanResult.Error);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                WritePlainText(context, 500, ex.Message);
                return;
            }

            if (floorplanResult.Urls.Count == 0)
            {
                WritePlainText(context, 404, FloorplanNotFoundMessage);
                return;
            }

            WritePlainText(context, 200, floorplanResult.Urls[0]);
        }

        private static void WritePlainText(HttpContext context, int statusCode, string body)
        {
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "text/plain";
            context.Response.Write(body);
        }

        private static async Task<FloorplanResult> GetCachedFloorplanResult(string domainUrl, CancellationToken cancelToken = default)
        {
            var cacheKey = BuildFloorplanCacheKey(domainUrl);
            if (FloorplanCache.Get(cacheKey) is FloorplanResult cachedValue)
            {
                return cachedValue;
            }

            bool gotLock = await DomainRequestLock.WaitAsync(DomainRequestQueueTimeoutMs, cancelToken);
            if (!gotLock)
            {
                throw new TimeoutException();
            }

            try
            {
                // Another request may have populated this URL while we waited.
                cachedValue = FloorplanCache.Get(cacheKey) as FloorplanResult;
                if (cachedValue != null)
                {
                    return cachedValue;
                }

                await WaitForDomainRequestSlot();
                var floorplanResult = await FetchDomainFloorplans(domainUrl);

                TimeSpan cacheDuration;
                if (!string.IsNullOrWhiteSpace(floorplanResult.Error))
                {
                    cacheDuration = TransientErrorCacheDuration;
                }
                else if (floorplanResult.Urls.Count > 0)
                {
                    cacheDuration = FloorplanHitCacheDuration;
                }
                else
                {
                    cacheDuration = FloorplanMissCacheDuration;
                }

                FloorplanCache.Set(cacheKey, floorplanResult, new CacheItemPolicy
                {
                    AbsoluteExpiration = DateTimeOffset.UtcNow.Add(cacheDuration)
                });

                return floorplanResult;
            }
            finally
            {
                DomainRequestLock.Release();
            }
        }

        private static async Task WaitForDomainRequestSlot()
        {
            var now = DateTime.UtcNow;
            var nextAllowed = _lastDomainRequestUtc.AddMilliseconds(DomainRequestIntervalMs);
            if (nextAllowed > now)
            {
                await Task.Delay(nextAllowed - now);
            }

            _lastDomainRequestUtc = DateTime.UtcNow;
        }

        private static string BuildFloorplanCacheKey(string domainUrl)
        {
            return FloorplanCacheKeyPrefix + domainUrl.Trim();
        }

        // Checked per request rather than cached: the GeoPackage can be replaced while the server is running.
        private async Task<bool> HasDomainLinkColumn()
        {
            var columns = await _dataSource.TilesAndFeatures.QueryAsync<TableColumn>($"PRAGMA table_info({GeoPackageCatalog.QuoteIdentifier(RealestatePinsFeatureset)});");
            foreach (var column in columns)
            {
                if (string.Equals(column.Name, DomainLinkColumnName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task<FloorplanResult> FetchDomainFloorplans(string domainUrl)
        {
            Console.WriteLine($"[floorplan] requesting {domainUrl}");

            try
            {
                var nextDataJson = await FetchDomainNextDataJson(domainUrl);
                var nextData = ParseNextDataPayload(nextDataJson);
                return new FloorplanResult
                {
                    Urls = ExtractFloorplanUrls(nextData)
                };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[floorplan] failed: {ex.Message}");
                return new FloorplanResult
                {
                    Error = "Domain did not return floorplan data."
                };
            }
        }

        private static async Task<string> FetchDomainNextDataJson(string domainUrl)
        {
            var browserContext = await GetBrowserContext();
            var page = await browserContext.NewPageAsync();
            try
            {
                await page.GotoAsync(domainUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = PageNavigationTimeoutMs
                });

                if (string.Equals(await page.TitleAsync(), AccessDeniedPageTitle, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Domain denied the floorplan lookup request.");
                }

                await page.WaitForSelectorAsync("#__NEXT_DATA__", new PageWaitForSelectorOptions
                {
                    Timeout = NextDataTimeoutMs,
                    State = WaitForSelectorState.Attached
                });

                return await page.EvaluateAsync<string>("document.getElementById('__NEXT_DATA__')?.textContent ?? ''");
            }
            finally
            {
                await page.CloseAsync();
            }
        }

        private static void InstallBrowser()
        {
            // we're going to install chromium which isn't as reliable at passing a normal person
            // as chrome or edge but it's easier to install.
            // ReSharper disable once RedundantNameQualifier - This is ambiguous to a human.
            var pwExit = Microsoft.Playwright.Program.Main(new[] { "install", "chromium" });
            if (pwExit != 0)
            {
                throw new Exception($"Browser install failed with exit code {pwExit}");
            }
        }

        private static async Task<IBrowserContext> GetBrowserContext()
        {
            if (_browserContext != null && !_browserContext.IsClosed)
            {
                return _browserContext;
            }

            await BrowserLaunchLock.WaitAsync();
            try
            {
                if (_browserContext != null && !_browserContext.IsClosed)
                {
                    return _browserContext;
                }

                // install browser
                var installed = await Task.WhenAny(Setup.Value, Task.Delay(BrowserInstallTimeoutMs));
                if (installed != Setup.Value)
                {
                    throw new TimeoutException("Browser install did not finish in time.");
                }
                await Setup.Value; // rethrows if it failed

                if (_playwright == null)
                {
                    _playwright = await Playwright.CreateAsync();
                }

                _browserContext = await _playwright.Chromium.LaunchPersistentContextAsync(
                    "",  // a temp directory works fine, however it might not in the future.
                    new BrowserTypeLaunchPersistentContextOptions
                    {
                        Channel = "chromium",
                        Headless = true,
                        ViewportSize = ViewportSize.NoViewport,
                        Args = new[]
                        {
                            "--window-size=1920,1080",
                            "--screen-info={1920x1080}"
                        },
                        UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36"
                    });

                return _browserContext;
            }
            finally
            {
                BrowserLaunchLock.Release();
            }
        }

        private static JObject ParseNextDataPayload(string nextDataJson)
        {
            if (string.IsNullOrWhiteSpace(nextDataJson))
            {
                throw new InvalidOperationException("Could not find __NEXT_DATA__ in the Domain property page.");
            }

            return JObject.Parse(nextDataJson);
        }

        private static List<string> ExtractFloorplanUrls(JObject nextData)
        {
            var apolloState = nextData["props"]?["pageProps"]?["__APOLLO_STATE__"] as JObject;
            if (apolloState == null)
            {
                return new List<string>();
            }

            var urls = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entity in apolloState.Properties())
            {
                var entityObject = entity.Value as JObject;
                if (entityObject == null)
                {
                    continue;
                }

                foreach (var field in entityObject.Properties())
                {
                    if (!field.Name.StartsWith("media(", StringComparison.Ordinal) || !(field.Value is JArray mediaItems))
                    {
                        continue;
                    }

                    foreach (var mediaToken in mediaItems)
                    {
                        var mediaObject = mediaToken as JObject;
                        if (mediaObject == null)
                        {
                            continue;
                        }

                        if (!string.Equals(mediaObject.Value<string>("type"), "floorplan", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var selectedUrl = SelectFloorplanUrl(mediaObject);
                        if (string.IsNullOrWhiteSpace(selectedUrl) || !seen.Add(selectedUrl))
                        {
                            continue;
                        }

                        urls.Add(selectedUrl);
                    }
                }
            }

            return urls;
        }

        private static string SelectFloorplanUrl(JObject mediaItem)
        {
            var candidates = new List<FloorplanCandidate>();

            var primaryUrl = mediaItem.Value<string>("url");
            if (!string.IsNullOrWhiteSpace(primaryUrl))
            {
                candidates.Add(new FloorplanCandidate
                {
                    Url = primaryUrl,
                    Score = ScoreFloorplanVariant("url", primaryUrl)
                });
            }

            foreach (var property in mediaItem.Properties())
            {
                if (!property.Name.StartsWith("url(", StringComparison.Ordinal))
                {
                    continue;
                }

                var value = property.Value.Type == JTokenType.String ? property.Value.Value<string>() : null;
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                candidates.Add(new FloorplanCandidate
                {
                    Url = value,
                    Score = ScoreFloorplanVariant(property.Name, value)
                });
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            candidates.Sort((left, right) => right.Score.CompareTo(left.Score));
            return candidates[0].Url;
        }

        private static int ScoreFloorplanVariant(string key, string url)
        {
            var resolutionMatch = ResolutionRegex.Match(key);
            if (resolutionMatch.Success &&
                int.TryParse(resolutionMatch.Groups[1].Value, out var resolutionHeight) &&
                int.TryParse(resolutionMatch.Groups[2].Value, out var resolutionWidth))
            {
                return resolutionHeight * resolutionWidth;
            }

            var fitInMatch = FitInRegex.Match(url);
            if (fitInMatch.Success &&
                int.TryParse(fitInMatch.Groups[1].Value, out var fitInWidth) &&
                int.TryParse(fitInMatch.Groups[2].Value, out var fitInHeight))
            {
                return fitInWidth * fitInHeight;
            }

            var baseSizeMatch = BaseSizeRegex.Match(url);
            if (baseSizeMatch.Success &&
                int.TryParse(baseSizeMatch.Groups[1].Value, out var baseWidth) &&
                int.TryParse(baseSizeMatch.Groups[2].Value, out var baseHeight))
            {
                return baseWidth * baseHeight;
            }

            return 0;
        }

        private class FloorplanCandidate
        {
            public string Url { get; set; }
            public int Score { get; set; }
        }

        private class FloorplanResult
        {
            public List<string> Urls { get; set; } = new List<string>();
            public string Error { get; set; }
        }

        private class TableColumn
        {
            [SQLite.Column("name")]
            public string Name { get; set; }
        }

        private sealed class BrowserShutdown : IRegisteredObject
        {
            public void Stop(bool immediate)
            {
                try
                {
                    // Stop is synchronous, so block on the async close from a pool thread.
                    Task.Run(async () =>
                    {
                        if (_browserContext != null)
                        {
                            try
                            {
                                await _browserContext.CloseAsync();
                            }
                            catch (Exception)
                            {
                                // ignored, we just don't want to stop playwright being disposed.
                            }
                        }

                        _playwright?.Dispose();
                    }).Wait(TimeSpan.FromSeconds(10));
                }
                catch (Exception)
                {
                    // ignored
                }
                finally
                {
                    HostingEnvironment.UnregisterObject(this);
                }
            }
        }
    }
}