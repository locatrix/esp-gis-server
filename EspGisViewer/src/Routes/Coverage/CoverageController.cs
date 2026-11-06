using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using EspGisViewer.Data;
using Newtonsoft.Json;

namespace EspGisViewer.Routes.Coverage
{
    public class LayerLevelRow
    {
        [SQLite.Column("layer_level")]
        public string LayerLevel { get; set; }

        [SQLite.Column("display_name")]
        public string DisplayName { get; set; }

        [SQLite.Column("kind")]
        public string Kind { get; set; }
    }

    public class SqliteMaster
    {
        [SQLite.Column("type")]
        public string Type { get; set; }

        [SQLite.Column("name")]
        public string Name { get; set; }
    }

    public class TilesetLevel
    {
        [SQLite.Column("tileset")]
        public string LayerName { get; set; }

        [SQLite.Column("layer_level")]
        public string DisplayName { get; set; }
    }

    public class CoverageController
    {
        private static readonly HashSet<string> AllowedKinds =
            new HashSet<string>(StringComparer.Ordinal) { "category", "level", "name" };

        private readonly DataSource _dataSource;

        public CoverageController(DataSource dataSource)
        {
            _dataSource = dataSource;
        }

        // /coverage/{tileMatrix}/{minTileCol}/{minTileRow}/{maxTileCol}/{maxTileRow}
        public async Task HandleCoverage(HttpContext context, Dictionary<string, string> parameters)
        {
            if (!TryParseCoordinate(parameters, "tileMatrix", out var tileMatrix) || tileMatrix > 30 ||
                !TryParseCoordinate(parameters, "minTileCol", out var minTileCol) ||
                !TryParseCoordinate(parameters, "minTileRow", out var minTileRow) ||
                !TryParseCoordinate(parameters, "maxTileCol", out var maxTileCol) ||
                !TryParseCoordinate(parameters, "maxTileRow", out var maxTileRow) ||
                minTileCol > maxTileCol || minTileRow > maxTileRow ||
                maxTileCol >= (1L << tileMatrix) || maxTileRow >= (1L << tileMatrix))
            {
                context.Response.StatusCode = 400;
                context.Response.TrySkipIisCustomErrors = true;
                context.Response.ContentType = "application/json";
                context.Response.Write(JsonConvert.SerializeObject(new
                {
                    error = "Expected zoom 0–30 and an inclusive tile AABB with 0 <= min <= max < 2^zoom on each axis."
                }));
                return;
            }

            await _dataSource.Refresh(false);

            var levels = new List<LayerLevelRow>();

            try
            {
                var connection = _dataSource.TilesAndFeatures;
                var catalog = await GeoPackageCatalog.Get(connection);

                // Each tileset is its own GeoPackage tile pyramid table, so probe every table for a tile inside the
                // AABB. The probes use each table's UNIQUE (zoom_level, tile_column, tile_row) index. The bounds are
                // validated integers, so they are inlined, and tables are batched to stay well under SQLite's
                // compound SELECT limit.
                var bounds = string.Format(CultureInfo.InvariantCulture,
                    "zoom_level = {0} AND tile_column BETWEEN {1} AND {2} AND tile_row BETWEEN {3} AND {4}",
                    tileMatrix, minTileCol, maxTileCol, minTileRow, maxTileRow);
                foreach (var batch in Batch(catalog.Tiles, ProbeBatchSize))
                {
                    var sql = string.Join("\nUNION ALL\n", batch.Select(tile =>
                        $"SELECT {GeoPackageCatalog.QuoteLiteral(tile.TableName)} AS table_name " +
                        $"WHERE EXISTS (SELECT 1 FROM {GeoPackageCatalog.QuoteIdentifier(tile.TableName)} WHERE {bounds})"));
                    var hits = await connection.QueryAsync<CoveredTable>(sql);
                    foreach (var hit in hits)
                    {
                        if (catalog.TryGetTileTableByName(hit.TableName, out var tile))
                        {
                            levels.Add(new LayerLevelRow { LayerLevel = tile.Identifier, DisplayName = tile.DisplayName, Kind = tile.Kind });
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"{e.Message}\n{e.StackTrace}");
                return;
            }

            var rows = levels.GroupBy(r => r.LayerLevel).Select(g => g.First()).ToList();

            var sorter = new LayerSorter();
            rows.Sort((a, b) => sorter.Compare(a.LayerLevel, b.LayerLevel));

            var json = JsonConvert.SerializeObject(rows.Select(r =>
            {
                if (string.IsNullOrWhiteSpace(r.DisplayName))
                {
                    throw new InvalidOperationException(
                        $"tileset_metadata.display_name for tileset '{r.LayerLevel}' is blank; expected NULL or a non-empty value.");
                }

                if (!AllowedKinds.Contains(r.Kind))
                {
                    throw new InvalidOperationException(
                        $"tileset_metadata.kind for tileset '{r.LayerLevel}' is '{r.Kind}'; expected one of: category, level, name.");
                }

                return new
                {
                    value = r.LayerLevel,
                    label = r.DisplayName,
                    kind = r.Kind
                };
            }));

            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";

            context.Response.Write(json);
        }

        private const int ProbeBatchSize = 200;

        private class CoveredTable
        {
            [SQLite.Column("table_name")]
            public string TableName { get; set; }
        }

        private static IEnumerable<List<T>> Batch<T>(IReadOnlyList<T> items, int size)
        {
            for (var i = 0; i < items.Count; i += size)
            {
                yield return items.Skip(i).Take(size).ToList();
            }
        }

        private static bool TryParseCoordinate(Dictionary<string, string> parameters, string name, out int value)
        {
            value = 0;
            return parameters.TryGetValue(name, out var text) &&
                int.TryParse(text, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        private class LayerSorter : IComparer<string>
        {
            public int Compare(string x, string y)
            {
                // try convert to double
                if (double.TryParse(x, out var xDouble) && double.TryParse(y, out var yDouble))
                {
                    return xDouble.CompareTo(yDouble);
                }

                // prefer string layers first
                if (double.TryParse(x, out _))
                {
                    return 1;
                }
                if (double.TryParse(y, out _))
                {
                    return -1; // y is numeric, x is not
                }

                // if both are non-numeric, compare as strings
                return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
