using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using System.Xml.Linq;
using EspGisViewer.Data;
using EspGisViewer.Routes.Wfs;
using EspGisViewer.Routes.Wmts;
using NUnit.Framework;
using SQLite;

namespace EspGisViewer.DiffTests.Tests
{
    /// <summary>
    /// Builds minimal OGC GeoPackage 1.4 fixtures with the same layout the ESP generators write: one tile pyramid
    /// table per tileset ("tiles_{tileset}", identifier = tileset), feature tables with a POINT geometry column,
    /// and the locatrix_tileset_metadata extension table.
    /// </summary>
    internal static class GeoPackageFixture
    {
        public static async Task CreateCoreTables(SQLiteAsyncConnection database)
        {
            await database.ExecuteAsync(@"CREATE TABLE gpkg_spatial_ref_sys (srs_name TEXT NOT NULL, srs_id INTEGER NOT NULL PRIMARY KEY,
                organization TEXT NOT NULL, organization_coordsys_id INTEGER NOT NULL, definition TEXT NOT NULL, description TEXT)");
            await database.ExecuteAsync(@"CREATE TABLE gpkg_contents (table_name TEXT NOT NULL PRIMARY KEY, data_type TEXT NOT NULL,
                identifier TEXT UNIQUE, description TEXT DEFAULT '', last_change DATETIME NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
                min_x DOUBLE, min_y DOUBLE, max_x DOUBLE, max_y DOUBLE, srs_id INTEGER)");
            await database.ExecuteAsync(@"CREATE TABLE gpkg_geometry_columns (table_name TEXT NOT NULL, column_name TEXT NOT NULL,
                geometry_type_name TEXT NOT NULL, srs_id INTEGER NOT NULL, z TINYINT NOT NULL, m TINYINT NOT NULL,
                CONSTRAINT pk_geom_cols PRIMARY KEY (table_name, column_name))");
            await database.ExecuteAsync(@"CREATE TABLE gpkg_tile_matrix_set (table_name TEXT NOT NULL PRIMARY KEY, srs_id INTEGER NOT NULL,
                min_x DOUBLE NOT NULL, min_y DOUBLE NOT NULL, max_x DOUBLE NOT NULL, max_y DOUBLE NOT NULL)");
            await database.ExecuteAsync(@"CREATE TABLE gpkg_tile_matrix (table_name TEXT NOT NULL, zoom_level INTEGER NOT NULL,
                matrix_width INTEGER NOT NULL, matrix_height INTEGER NOT NULL, tile_width INTEGER NOT NULL, tile_height INTEGER NOT NULL,
                pixel_x_size DOUBLE NOT NULL, pixel_y_size DOUBLE NOT NULL, CONSTRAINT pk_ttm PRIMARY KEY (table_name, zoom_level))");
            await database.ExecuteAsync(@"CREATE TABLE tileset_metadata (table_name TEXT NOT NULL PRIMARY KEY, display_name TEXT NOT NULL, kind TEXT NOT NULL)");
        }

        public static async Task AddTile(SQLiteAsyncConnection database, string tileset, string label, string kind, int zoom, int col, int row,
            byte[] data = null)
        {
            var table = "tiles_" + tileset;
            var quoted = GeoPackageCatalog.QuoteIdentifier(table);
            await database.ExecuteAsync($@"CREATE TABLE IF NOT EXISTS {quoted} (id INTEGER PRIMARY KEY AUTOINCREMENT,
                zoom_level INTEGER NOT NULL, tile_column INTEGER NOT NULL, tile_row INTEGER NOT NULL, tile_data BLOB NOT NULL,
                UNIQUE (zoom_level, tile_column, tile_row))");
            await database.ExecuteAsync(@"INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, srs_id)
                VALUES (?, 'tiles', ?, 3857)", table, tileset);
            await database.ExecuteAsync("INSERT OR REPLACE INTO tileset_metadata VALUES (?, ?, ?)", table, label, kind);
            await database.ExecuteAsync($"INSERT OR REPLACE INTO {quoted} (zoom_level, tile_column, tile_row, tile_data) VALUES (?, ?, ?, ?)",
                zoom, col, row, data ?? new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        public static async Task AddFeatureTable(SQLiteAsyncConnection database, string table)
        {
            var quoted = GeoPackageCatalog.QuoteIdentifier(table);
            await database.ExecuteAsync($@"CREATE TABLE {quoted} (id INTEGER PRIMARY KEY AUTOINCREMENT, geom POINT,
                buildingName TEXT, latitude REAL, longitude REAL, x REAL, y REAL)");
            await database.ExecuteAsync("INSERT INTO gpkg_contents (table_name, data_type, identifier, srs_id) VALUES (?, 'features', ?, 4326)", table, table);
            await database.ExecuteAsync("INSERT INTO gpkg_geometry_columns VALUES (?, 'geom', 'POINT', 4326, 0, 0)", table);
        }
    }

    [TestFixture]
    public class GeoPackageIngestionTests
    {
        private static readonly byte[] TileBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

        private SQLiteAsyncConnection _database;
        private string _databasePath;
        private TestDataSource _source;

        [SetUp]
        public async Task SetUp()
        {
            SQLitePCL.Batteries_V2.Init();
            _databasePath = Path.GetTempFileName();
            _database = new SQLiteAsyncConnection(_databasePath);
            await GeoPackageFixture.CreateCoreTables(_database);
            await GeoPackageFixture.AddTile(_database, "2", "Second floor", "level", 4, 5, 7, TileBytes);
            await GeoPackageFixture.AddTile(_database, "site", "Site Plan", "category", 4, 5, 7, TileBytes);
            await GeoPackageFixture.AddFeatureTable(_database, "plans");
            _source = new TestDataSource(_database);
        }

        [TearDown]
        public async Task TearDown()
        {
            if (_database != null) await _database.CloseAsync();
            if (_databasePath != null) File.Delete(_databasePath);
        }

        private static HttpContext Context(StringWriter writer, string url)
        {
            return new HttpContext(new HttpRequest("", url, ""), new HttpResponse(writer));
        }

        private async Task<HttpContext> RequestTile(string layer, string zoom, string col, string row)
        {
            var context = Context(new StringWriter(), "http://localhost/wmts");
            var controller = new WmtsTileController(_source, _source.TilesAndFeatures);
            try
            {
                await controller.HandleTile(context, new Dictionary<string, string>
                {
                    ["tiles"] = layer,
                    ["tileZoom"] = zoom,
                    ["tileCol"] = col,
                    ["tileRow"] = row
                });
            }
            catch (HttpException e) when (e.Message.Contains("OutputStream"))
            {
                // A TextWriter-backed test response can't take the binary image body; status and content type are
                // already set by the time the controller writes it.
            }
            return context;
        }

        [Test]
        public async Task WmtsTileIsReadFromTheTilesetsTilePyramidTable()
        {
            var context = await RequestTile("2", "4", "5", "7.png");
            Assert.AreEqual(200, context.Response.StatusCode);
            Assert.AreEqual("image/png", context.Response.ContentType);
        }

        [TestCase("2", "4", "5", "6.png")]
        [TestCase("missing", "4", "5", "7.png")]
        public async Task MissingTilesAndLayersReturnATransparentImage(string layer, string zoom, string col, string row)
        {
            var context = await RequestTile(layer, zoom, col, row);
            Assert.AreEqual(200, context.Response.StatusCode);
            Assert.AreEqual("image/gif", context.Response.ContentType);
        }

        [Test]
        public async Task WmtsCapabilitiesListEachTilePyramidByIdentifier()
        {
            var writer = new StringWriter();
            var context = Context(writer, "http://localhost/wmts/capabilities.xml");
            await new WmtsCapabilitiesController(_source).HandleCapabilities(context, new Dictionary<string, string>());

            XNamespace ows = "http://www.opengis.net/ows/1.1";
            XNamespace wmts = "http://www.opengis.net/wmts/1.0";
            var layers = XDocument.Parse(writer.ToString()).Descendants(wmts + "Layer").ToList();
            CollectionAssert.AreEqual(new[] { "site", "2" }, layers.Select(l => (string)l.Element(ows + "Identifier")));
            Assert.AreEqual("Locatrix ESP - Second floor", (string)layers[1].Element(ows + "Title"));
            StringAssert.Contains("wmts/2/{TileMatrix}/{TileCol}/{TileRow}.png", (string)layers[1].Element(wmts + "ResourceURL").Attribute("template"));
        }

        [Test]
        public async Task CatalogDiscoversTileAndFeatureTablesFromGpkgContents()
        {
            var catalog = await GeoPackageCatalog.Get(_source.TilesAndFeatures);
            CollectionAssert.AreEquivalent(new[] { "2", "site" }, catalog.Tiles.Select(t => t.Identifier));
            Assert.IsTrue(catalog.TryGetTileTable("site", out var site));
            Assert.AreEqual("tiles_site", site.TableName);
            Assert.AreEqual("Site Plan", site.DisplayName);
            Assert.AreEqual("category", site.Kind);
            Assert.AreEqual("plans", catalog.Features.Single().TableName);
            Assert.AreEqual("geom", catalog.Features.Single().GeometryColumn);
        }

        [Test]
        public async Task WfsCapabilitiesListRegisteredFeatureTables()
        {
            var writer = new StringWriter();
            var context = Context(writer, "http://localhost/wfs/plans");
            await new WfsGetCapabilitiesController(_source, "plans").HandleRequest(context, new Dictionary<string, string>());
            XNamespace wfs = "http://www.opengis.net/wfs/2.0";
            var names = XDocument.Parse(writer.ToString()).Descendants(wfs + "FeatureType").Select(f => (string)f.Element(wfs + "Name"));
            CollectionAssert.AreEqual(new[] { "plans" }, names);
        }

        [Test]
        public async Task DescribeFeatureTypeDeclaresTheGeometryOnce()
        {
            var writer = new StringWriter();
            var context = Context(writer, "http://localhost/wfs/plans");
            await new WfsDescribeFeatureTypeController(_source, "plans").HandleRequest(context, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["typenames"] = "plans" });
            var geometryElements = XDocument.Parse(writer.ToString()).Descendants()
                .Where(e => e.Name.LocalName == "element" && (string)e.Attribute("name") == "geom");
            Assert.AreEqual(1, geometryElements.Count());
        }

        private sealed class TestDataSource : DataSource
        {
            public TestDataSource(SQLiteAsyncConnection database) { TilesAndFeatures = new TestConnection(database); }
            public override DataConnection TilesAndFeatures { get; }
            protected override Task CheckForNewData() => Task.CompletedTask;
        }

        private sealed class TestConnection : DataConnection
        {
            private readonly SQLiteAsyncConnection _database;
            public TestConnection(SQLiteAsyncConnection database) { _database = database; }
            public override Task<T> Use<T>(EspGisViewer.Util.Action<ISQLiteAsyncConnection, Task<T>> action) => action(_database);
        }
    }
}
