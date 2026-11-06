using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace EspGisViewer.Data
{
    /// <summary>
    /// A tile pyramid user data table registered in gpkg_contents (OGC GeoPackage 1.4, clause 2.2).
    /// </summary>
    public sealed class TileTable
    {
        /// <summary>The tileset name (gpkg_contents.identifier), which is also the WMTS layer identifier.</summary>
        public string Identifier { get; set; }

        /// <summary>The SQLite table holding the tiles (gpkg_contents.table_name).</summary>
        public string TableName { get; set; }

        /// <summary>Human readable label from the locatrix_tileset_metadata extension, or null.</summary>
        public string DisplayName { get; set; }

        /// <summary>Tileset kind (category, level, name) from the locatrix_tileset_metadata extension, or null.</summary>
        public string Kind { get; set; }
    }

    /// <summary>
    /// A vector feature user data table registered in gpkg_contents and gpkg_geometry_columns
    /// (OGC GeoPackage 1.4, clause 2.1).
    /// </summary>
    public sealed class FeatureTable
    {
        public string TableName { get; set; }
        public string Identifier { get; set; }
        public string GeometryColumn { get; set; }
    }

    /// <summary>
    /// The content tables of an OGC GeoPackage, discovered through gpkg_contents. Loaded once per
    /// <see cref="DataConnection"/>, which is replaced whenever a newer GeoPackage is picked up.
    /// </summary>
    public sealed class GeoPackageCatalog
    {
        public const string TilesetMetadataTable = "tileset_metadata";

        private static readonly ConditionalWeakTable<DataConnection, Task<GeoPackageCatalog>> Catalogs =
            new ConditionalWeakTable<DataConnection, Task<GeoPackageCatalog>>();

        private readonly Dictionary<string, TileTable> _tilesByIdentifier;
        private readonly Dictionary<string, TileTable> _tilesByTableName;
        private readonly Dictionary<string, FeatureTable> _featuresByName;

        private GeoPackageCatalog(List<TileTable> tiles, List<FeatureTable> features)
        {
            Tiles = tiles;
            Features = features;
            _tilesByIdentifier = tiles.ToDictionary(t => t.Identifier, StringComparer.Ordinal);
            _tilesByTableName = tiles.ToDictionary(t => t.TableName, StringComparer.Ordinal);
            _featuresByName = new Dictionary<string, FeatureTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var feature in features)
            {
                _featuresByName[feature.TableName] = feature;
            }
        }

        public IReadOnlyList<TileTable> Tiles { get; }

        public IReadOnlyList<FeatureTable> Features { get; }

        public static Task<GeoPackageCatalog> Get(DataConnection connection)
        {
            lock (Catalogs)
            {
                if (Catalogs.TryGetValue(connection, out var existing) && !existing.IsFaulted && !existing.IsCanceled)
                {
                    return existing;
                }

                Catalogs.Remove(connection);
                var task = Load(connection);
                Catalogs.Add(connection, task);
                return task;
            }
        }

        public bool TryGetTileTable(string identifier, out TileTable table)
        {
            return _tilesByIdentifier.TryGetValue(identifier, out table);
        }

        public bool TryGetTileTableByName(string tableName, out TileTable table)
        {
            return _tilesByTableName.TryGetValue(tableName, out table);
        }

        public bool TryGetFeatureTable(string tableName, out FeatureTable table)
        {
            return _featuresByName.TryGetValue(tableName, out table);
        }

        public static string QuoteIdentifier(string identifier)
        {
            return "\"" + identifier.Replace("\"", "\"\"") + "\"";
        }

        public static string QuoteLiteral(string value)
        {
            return "'" + value.Replace("'", "''") + "'";
        }

        private static async Task<GeoPackageCatalog> Load(DataConnection connection)
        {
            var tables = await connection.QueryAsync<SqliteMasterRow>(
                "SELECT name FROM sqlite_master WHERE type IN ('table', 'view')");
            var tableNames = new HashSet<string>(tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            if (!tableNames.Contains("gpkg_contents"))
            {
                throw new InvalidOperationException("The GeoPackage has no gpkg_contents table; it is not an OGC GeoPackage.");
            }

            var tileSql = tableNames.Contains(TilesetMetadataTable)
                ? $@"SELECT c.identifier AS identifier, c.table_name AS table_name, m.display_name AS display_name, m.kind AS kind
                     FROM gpkg_contents c
                     LEFT JOIN {TilesetMetadataTable} m ON m.table_name = c.table_name
                     WHERE c.data_type = 'tiles'"
                : @"SELECT c.identifier AS identifier, c.table_name AS table_name, NULL AS display_name, NULL AS kind
                    FROM gpkg_contents c
                    WHERE c.data_type = 'tiles'";
            var tileRows = await connection.QueryAsync<TileRow>(tileSql);
            var tiles = tileRows
                .Select(r => new TileTable
                {
                    // identifier is optional in gpkg_contents; fall back to the table name
                    Identifier = string.IsNullOrEmpty(r.Identifier) ? r.TableName : r.Identifier,
                    TableName = r.TableName,
                    DisplayName = r.DisplayName,
                    Kind = r.Kind
                })
                .ToList();

            var features = new List<FeatureTable>();
            if (tableNames.Contains("gpkg_geometry_columns"))
            {
                var featureRows = await connection.QueryAsync<FeatureTableRow>(@"
                    SELECT c.table_name AS table_name, c.identifier AS identifier, g.column_name AS column_name
                    FROM gpkg_contents c
                    JOIN gpkg_geometry_columns g ON g.table_name = c.table_name
                    WHERE c.data_type = 'features'");
                features = featureRows
                    .Select(r => new FeatureTable
                    {
                        TableName = r.TableName,
                        Identifier = string.IsNullOrEmpty(r.Identifier) ? r.TableName : r.Identifier,
                        GeometryColumn = r.ColumnName
                    })
                    .ToList();
            }

            return new GeoPackageCatalog(tiles, features);
        }

        private class SqliteMasterRow
        {
            [SQLite.Column("name")]
            public string Name { get; set; }
        }

        private class TileRow
        {
            [SQLite.Column("identifier")]
            public string Identifier { get; set; }

            [SQLite.Column("table_name")]
            public string TableName { get; set; }

            [SQLite.Column("display_name")]
            public string DisplayName { get; set; }

            [SQLite.Column("kind")]
            public string Kind { get; set; }
        }

        private class FeatureTableRow
        {
            [SQLite.Column("table_name")]
            public string TableName { get; set; }

            [SQLite.Column("identifier")]
            public string Identifier { get; set; }

            [SQLite.Column("column_name")]
            public string ColumnName { get; set; }
        }
    }
}
