using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using EspGisViewer.Data;
using EspGisViewer.Util;
namespace EspGisViewer.Routes.Wmts
{
    public class TileData
    {
        [SQLite.Column("tile_data")]
        public byte[] Data { get; set; }
    }

    public class Tile
    {
        [SQLite.Column("id")]
        public int Id { get; set; }

        [SQLite.Column("tileset")]
        public string Tileset { get; set; }

        [SQLite.Column("zoom_level")]
        public int ZoomLevel { get; set; }

        [SQLite.Column("tile_column")]
        public int TileColumn { get; set; }

        [SQLite.Column("tile_row")]
        public int TileRow { get; set; }

        [SQLite.Column("tile_data")]
        public byte[] TileData { get; set; }

        [SQLite.Column("layer_level")]
        public string LayerLevel { get; set; }
    }

    public class WmtsTileController
    {
        private static readonly Regex NameRegex = new Regex("^[a-zA-Z0-9_.-]+$");
        private static readonly Regex NumberRegex = new Regex("^[0-9]+$");
        private readonly DataSource _dataSource;
        private readonly DataConnection _dataConnection;

        public WmtsTileController(DataSource dataSource, DataConnection dataConnection)
        {
            _dataSource = dataSource;
            _dataConnection = dataConnection;
        }

        private static CancellationToken ClientDisconnectedToken(HttpContext context)
        {
            try
            {
                return context.Response.ClientDisconnectedToken;
            }
            catch (PlatformNotSupportedException)
            {
                // only available under the IIS integrated pipeline (not e.g. in unit tests)
                return CancellationToken.None;
            }
        }

        // /wmts/{tiles}/{tileZoom}/{tileCol}/{tileRow}.png
        public async Task HandleTile(HttpContext context, Dictionary<string, string> parameters)
        {
            await _dataSource.Refresh(false);

            var layer = parameters["tiles"];
            var tileZoom = parameters["tileZoom"];
            var tileCol = parameters["tileCol"];
            var tileRow = parameters["tileRow"];

            // we only support PNG tiles
            if (!tileRow.EndsWith(".png"))
            {
                context.Response.StatusCode = 400;
                context.Response.ContentType = "text/plain";

                context.Response.Write("Tile row must end with .png");
                return;
            }
            tileRow = tileRow.Substring(0, tileRow.Length - ".png".Length);

            // sanitize all parameters
            if (
                !NameRegex.IsMatch(layer) ||
                !NumberRegex.IsMatch(tileZoom) ||
                !NumberRegex.IsMatch(tileCol) ||
                !NumberRegex.IsMatch(tileRow))
            {
                context.Response.StatusCode = 400;
                context.Response.ContentType = "text/plain";

                context.Response.Write("Invalid parameters");
                return;
            }

            if (!int.TryParse(tileZoom, out var zoom) || !int.TryParse(tileCol, out var col) || !int.TryParse(tileRow, out var row))
            {
                context.Response.StatusCode = 400;
                context.Response.ContentType = "text/plain";

                context.Response.Write("Invalid parameters");
                return;
            }

            // The connection is replaced when a newer GeoPackage is picked up, so always use the current one.
            var connection = _dataSource.TilesAndFeatures ?? _dataConnection;
            var catalog = await GeoPackageCatalog.Get(connection);

            // Each WMTS layer is a GeoPackage tile pyramid user data table, keyed by its gpkg_contents identifier.
            // GeoPackage and WMTS share the top-left tile origin, so zoom/column/row map 1:1.
            var rows = new List<TileData>();
            if (catalog.TryGetTileTable(layer, out var tileTable))
            {
                // Map clients cancel in-flight tile requests when the user pans or zooms. Requests wait for
                // the single database connection, so once a client has gone away, skip its query when it
                // reaches the front of the queue rather than letting abandoned work starve live requests.
                var disconnected = ClientDisconnectedToken(context);
                var sql = $@"SELECT tile_data
                  FROM {GeoPackageCatalog.QuoteIdentifier(tileTable.TableName)}
                  WHERE zoom_level = ?
                  AND tile_column = ?
                  AND tile_row = ?";
                rows = await connection.Use(db => disconnected.IsCancellationRequested
                    ? Task.FromResult<List<TileData>>(null)
                    : db.QueryAsync<TileData>(sql, zoom, col, row));

                if (rows == null)
                {
                    return;
                }
            }

            if (rows.Count > 0)
            {
                var overlappedImages = Images.OverlapImages(rows.ConvertAll(tile => tile.Data));
                context.Response.StatusCode = 200;
                context.Response.ContentType = "image/png";
                context.Response.BinaryWrite(overlappedImages);
            }
            else
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "image/gif";

                context.Response.BinaryWrite(Images.TransparentImage);
            }
        }
    }
}
