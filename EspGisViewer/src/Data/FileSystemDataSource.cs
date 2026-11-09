using System;
using System.Collections.Generic;
using System.IO;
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

            Console.WriteLine($"reading tiles and features from {tilesAndFeaturesPath}");

            _tilesAndFeatures = await _tilesAndFeatures.Replace(tilesAndFeaturesPath);
        }
    }

    class FileSystemDataConnection : DataConnection
    {
        private sealed class ConnectionState
        {
            public string Path { get; set; }
            public SQLiteAsyncConnection Database { get; set; }
        }

        private readonly TaskQueue<ConnectionState> _connectionQueue;
        
        public FileSystemDataConnection() : this(new TaskQueue<ConnectionState>(new ConnectionState()))
        {
        }

        private FileSystemDataConnection(TaskQueue<ConnectionState> connectionQueue)
        {
            _connectionQueue = connectionQueue ?? throw new ArgumentNullException(nameof(connectionQueue), "Connection queue cannot be null.");
        }

        public Task<FileSystemDataConnection> Replace(string path)
        {
            return _connectionQueue.Request(async state =>
            {
                if (string.Equals(state.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return this;
                }

                if (state.Database != null)
                {
                    await state.Database.CloseAsync().ConfigureAwait(false);
                }

                state.Database = await OpenReadOnly(path).ConfigureAwait(false);
                state.Path = path;
                return new FileSystemDataConnection(_connectionQueue);
            });
        }
        
        // The GeoPackage is generated with 64 KiB pages, so SQLite's default ~2 MB page cache
        // holds only ~31 pages of a multi-GB file and B-tree interior pages are re-read from
        // disk on nearly every query. A larger cache keeps hot index pages resident.
        // Memory-mapped I/O (mmap_size) is deliberately left off: under sustained tile load it
        // caused a throughput cliff once Windows began trimming the mapped working set, with
        // every access to a mapped page soft-faulting in the kernel.
        private const long CacheSizeKiB = 256 * 1024;

        private static async Task<SQLiteAsyncConnection> OpenReadOnly(string path)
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
                target = uri.AbsoluteUri + "?mode=ro&immutable=1";
                flags |= SQLiteOpenFlags.Uri;
            }

            var database = new SQLiteAsyncConnection(target, flags);
            await database.ExecuteScalarAsync<long>($"PRAGMA cache_size = -{CacheSizeKiB}").ConfigureAwait(false);
            await database.ExecuteScalarAsync<int>("PRAGMA temp_store = MEMORY").ConfigureAwait(false);
            return database;
        }

        public override Task<T> Use<T>(Util.Action<ISQLiteAsyncConnection, Task<T>> action)
        {
            return _connectionQueue.Request(state => action(state.Database));
        }
    }
}
