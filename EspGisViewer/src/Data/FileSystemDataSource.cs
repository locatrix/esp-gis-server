using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Configuration;
using EspGisViewer.Util;
using Newtonsoft.Json;
using SQLite;
namespace EspGisViewer.Data
{
    public sealed class FileSystemDataSource : DataSource
    {

        private readonly string _packagePath;

        public FileSystemDataSource() : this(WebConfigurationManager.AppSettings.Get("EspGeopackagesPath") ?? ".")
        {
        }

        public FileSystemDataSource(string packagePath)
        {
            var absOrRelPath = packagePath ?? throw new ArgumentNullException(nameof(packagePath));
            // convert abs or rel path to absolute path
            if (!Path.IsPathRooted(absOrRelPath))
            {
                absOrRelPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, absOrRelPath);
            }
            _packagePath = absOrRelPath;

            try
            {
                var pathStats = File.GetAttributes(_packagePath);
                if (!pathStats.HasFlag(FileAttributes.Directory))
                {
                    throw new Exception($"the path pointed to by EspGeopackagesPath ({_packagePath}) is not a directory");
                }
            }
            catch (FileNotFoundException)
            {
                throw new Exception($"the path pointed to by EspGeopackagesPath ({_packagePath}) does not exist");
            }

            // run off the ASP.NET request context: blocking on it here while CheckForNewData's
            // continuations try to resume on that same context would deadlock the first request
            Task.Run(CheckForNewData).GetAwaiter().GetResult();
        }
        
        private FileSystemDataConnection _tilesAndFeatures = new FileSystemDataConnection();
        public override DataConnection TilesAndFeatures
        {
            get => _tilesAndFeatures ?? throw new InvalidOperationException("Tiles data connection is not initialized. Ensure CheckForNewData has been called.");
            
        }

        /// <summary>
        /// Closes every pooled connection to the current GeoPackage.
        /// </summary>
        public Task CloseAsync() => _tilesAndFeatures.CloseAsync();

        protected override async Task CheckForNewData()
        {
            var contents = Directory.GetFiles(_packagePath);

            var tilesAndFeaturesFiles = new List<string>();

            foreach (var fileName in contents)
            {
                var filePart = Path.GetFileName(fileName);

                if (FileConfig.TilesAndFeaturesFileRegex.IsMatch(filePart))
                {
                    tilesAndFeaturesFiles.Add(fileName);
                }
            }

            // this is crude but works - because we enforce YYYYMMDD.gpkg as the ending
            // for files in the regexes, we can slice off the last 13 characters of the
            // filename and sort them and leverage the sorting of the YYYYMMMDD text.
            tilesAndFeaturesFiles.Sort((a, b) => string.Compare(b.Substring(b.Length - 13), a.Substring(a.Length - 13), StringComparison.Ordinal));

            if (tilesAndFeaturesFiles.Count == 0)
            {
                throw new Exception("unable to find combined tile and features GeoPackage in ESP_GIS_FOLDER: " + JsonConvert.SerializeObject(contents));
            }

            var tilesAndFeaturesFile = tilesAndFeaturesFiles[0];

            var tilesAndFeaturesPath = Path.Combine(_packagePath, tilesAndFeaturesFile);

            var openPath = UseLocalCopy(tilesAndFeaturesPath);

            Console.WriteLine($"reading tiles and features from {openPath}");

            _tilesAndFeatures = await _tilesAndFeatures.Replace(openPath);
        }

        // On network-backed storage (an Azure Files mount, or App Service's D:\home) every SQLite page
        // read that misses the cache is a network round trip, so a map viewer's burst of tiles can take
        // seconds. When EspLocalCachePath is set (e.g. D:\local\Temp\esp-gpkg on App Service), the newest
        // package is copied there once - a sequential copy is fast - and opened from local disk instead.
        private static readonly string LocalCachePath = ResolveLocalCachePath();

        private static string ResolveLocalCachePath()
        {
            var setting = WebConfigurationManager.AppSettings.Get("EspLocalCachePath");
            if (string.IsNullOrWhiteSpace(setting))
            {
                return null;
            }
            try
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(setting.Trim().Trim('"')));
            }
            catch (Exception e)
            {
                // a bad value must not take the server down: read the package in place instead
                Console.WriteLine($"ignoring EspLocalCachePath '{setting}': {e.Message}");
                return null;
            }
        }

        private static string UseLocalCopy(string sourcePath)
        {
            if (LocalCachePath == null)
            {
                return sourcePath;
            }

            try
            {
                Directory.CreateDirectory(LocalCachePath);
                var source = new FileInfo(sourcePath);
                var target = Path.Combine(LocalCachePath, source.Name);

                if (!IsCurrentCopy(source, target))
                {
                    // copy under a unique name and rename, so a second worker process (IIS overlapped
                    // recycle) copying the same package can't leave a half-written file behind
                    var partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
                    var timer = Stopwatch.StartNew();
                    File.Copy(sourcePath, partial, true);
                    File.SetLastWriteTimeUtc(partial, source.LastWriteTimeUtc);
                    try
                    {
                        if (File.Exists(target))
                        {
                            File.Delete(target);
                        }
                        File.Move(partial, target);
                    }
                    catch (IOException)
                    {
                        TryDelete(partial);
                        if (!IsCurrentCopy(source, target))
                        {
                            Console.WriteLine($"could not place local copy at {target}, reading from {sourcePath}");
                            return sourcePath;
                        }
                    }
                    Console.WriteLine($"copied {source.Name} to {LocalCachePath} in {timer.Elapsed.TotalSeconds:F1}s");
                }

                // drop older cached packages; one still open in another worker process fails to delete
                // and is retried on a later refresh
                foreach (var cached in Directory.GetFiles(LocalCachePath))
                {
                    var name = Path.GetFileName(cached);
                    var ours = FileConfig.TilesAndFeaturesFileRegex.IsMatch(name) || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase);
                    if (ours && !string.Equals(cached, target, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(cached);
                    }
                }

                return target;
            }
            catch (Exception e)
            {
                Console.WriteLine($"local copy to {LocalCachePath} failed, reading from {sourcePath}: {e.Message}");
                return sourcePath;
            }
        }

        private static bool IsCurrentCopy(FileInfo source, string target)
        {
            var copy = new FileInfo(target);
            return copy.Exists && copy.Length == source.Length && copy.LastWriteTimeUtc == source.LastWriteTimeUtc;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    class FileSystemDataConnection : DataConnection
    {
        // Shared by every FileSystemDataConnection handed out by a data source, so connections that
        // callers retain keep working (against the current file) after a replacement.
        private sealed class ConnectionPool
        {
            public ConnectionPool(int size)
            {
                Size = size;
                Permits = new SemaphoreSlim(size, size);
            }

            public int Size { get; }

            // one permit per connection; Replace takes them all to get exclusive access
            public SemaphoreSlim Permits { get; }

            // serializes replacements so two refreshes can't each hold part of the permits
            public SemaphoreSlim ReplaceLock { get; } = new SemaphoreSlim(1, 1);

            public ConcurrentBag<SQLiteAsyncConnection> Idle { get; } = new ConcurrentBag<SQLiteAsyncConnection>();

            public string Path { get; set; }
        }

        private readonly ConnectionPool _pool;

        public FileSystemDataConnection() : this(new ConnectionPool(ConfiguredPoolSize()))
        {
        }

        private FileSystemDataConnection(ConnectionPool pool)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        }

        // The GeoPackage is read-only and immutable, so independent connections can read it in
        // parallel. Default to one per core (capped), overridable with the EspSqliteConnections setting.
        private static int ConfiguredPoolSize()
        {
            var setting = WebConfigurationManager.AppSettings.Get("EspSqliteConnections");
            if (int.TryParse(setting, out var configured) && configured > 0)
            {
                return configured;
            }
            return Math.Max(1, Math.Min(Environment.ProcessorCount, 16));
        }

        // The GeoPackage is generated with 64 KiB pages, so SQLite's default ~2 MB page cache holds
        // only ~31 pages of a multi-GB file and B-tree interior pages are re-read on nearly every query.
        // The total page cache budget (EspSqliteCacheMB, default 512) is split across the pool.
        // Memory-mapped I/O (mmap_size) is deliberately left off: under sustained tile load it caused
        // a throughput cliff once Windows began trimming the mapped working set, with every access to
        // a mapped page soft-faulting in the kernel.
        private static long CacheSizeKiBPerConnection(int poolSize)
        {
            var setting = WebConfigurationManager.AppSettings.Get("EspSqliteCacheMB");
            var totalMiB = long.TryParse(setting, out var configured) && configured > 0 ? configured : 512;
            return Math.Max(32 * 1024, totalMiB * 1024 / poolSize);
        }

        public async Task<FileSystemDataConnection> Replace(string path)
        {
            await _pool.ReplaceLock.WaitAsync().ConfigureAwait(false);
            var held = 0;
            try
            {
                if (string.Equals(_pool.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return this;
                }

                // taking every permit waits for in-flight queries and holds off new ones until the swap is done
                for (; held < _pool.Size; held++)
                {
                    await _pool.Permits.WaitAsync().ConfigureAwait(false);
                }

                while (_pool.Idle.TryTake(out var old))
                {
                    await old.CloseAsync().ConfigureAwait(false);
                }

                var cacheKiB = CacheSizeKiBPerConnection(_pool.Size);
                for (var index = 0; index < _pool.Size; index++)
                {
                    _pool.Idle.Add(await OpenReadOnly(path, index, cacheKiB).ConfigureAwait(false));
                }

                _pool.Path = path;
                return new FileSystemDataConnection(_pool);
            }
            finally
            {
                if (held > 0)
                {
                    _pool.Permits.Release(held);
                }
                _pool.ReplaceLock.Release();
            }
        }

        private static async Task<SQLiteAsyncConnection> OpenReadOnly(string path, int index, long cacheKiB)
        {
            // The server never writes to the GeoPackage, and new data arrives as a new dated file
            // rather than an in-place edit, so the file can be opened as immutable. Without that,
            // every query takes and releases a file lock, checks for a hot journal and re-reads
            // the header to detect changes - kernel calls that (with any AV/EDR filter driver on
            // the volume) showed up as w3wp spending ~100% CPU in kernel time under tile load.
            var flags = SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex;
            var target = path;
            var uri = new Uri(Path.GetFullPath(path));
            if (uri.IsFile && !uri.IsUnc)
            {
                // sqlite-net shares one underlying connection per connection string, so each pooled
                // connection gets a distinct (and otherwise ignored) URI parameter
                target = uri.AbsoluteUri + "?mode=ro&immutable=1&connection=" + index;
                flags |= SQLiteOpenFlags.Uri;
            }

            var database = new SQLiteAsyncConnection(target, flags);
            await database.ExecuteScalarAsync<long>($"PRAGMA cache_size = -{cacheKiB}").ConfigureAwait(false);
            await database.ExecuteScalarAsync<int>("PRAGMA temp_store = MEMORY").ConfigureAwait(false);
            return database;
        }

        public async Task CloseAsync()
        {
            await _pool.ReplaceLock.WaitAsync().ConfigureAwait(false);
            var held = 0;
            try
            {
                for (; held < _pool.Size; held++)
                {
                    await _pool.Permits.WaitAsync().ConfigureAwait(false);
                }

                while (_pool.Idle.TryTake(out var database))
                {
                    await database.CloseAsync().ConfigureAwait(false);
                }
                _pool.Path = null;
            }
            finally
            {
                if (held > 0)
                {
                    _pool.Permits.Release(held);
                }
                _pool.ReplaceLock.Release();
            }
        }

        public override async Task<T> Use<T>(Util.Action<ISQLiteAsyncConnection, Task<T>> action)
        {
            await _pool.Permits.WaitAsync().ConfigureAwait(false);
            SQLiteAsyncConnection database = null;
            try
            {
                if (!_pool.Idle.TryTake(out database))
                {
                    throw new InvalidOperationException("No open GeoPackage connection is available.");
                }
                return await action(database).ConfigureAwait(false);
            }
            finally
            {
                if (database != null)
                {
                    _pool.Idle.Add(database);
                }
                _pool.Permits.Release();
            }
        }
    }
}
