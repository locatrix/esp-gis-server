# Tileset Metadata GeoPackage Extension

## Introduction

ESP GeoPackages store each tileset (a floor level, a category such as the site plan, or a named area) as its own
[OGC GeoPackage](https://www.geopackage.org/spec/) tile pyramid user data table. This extension attaches a
human-readable label and a classification to each of those tables, which the server uses for WMTS layer titles and
the coverage API.

## Extension Author

Locatrix, author name `locatrix`.

## Extension Name

`locatrix_tileset_metadata`

## Extension Type

New requirement dependent on the GeoPackage Tiles and Extension Mechanism clauses.

## Applicability

This extension applies to tile pyramid user data tables (rows in `gpkg_contents` with `data_type` `tiles`). It adds
the `tileset_metadata` extension table; it does not modify a GeoPackage core table or a tile pyramid table.

## Scope

Read-write.

## Requirements

### GeoPackage

A GeoPackage implementing this extension SHALL contain this table:

```sql
CREATE TABLE tileset_metadata (
  table_name TEXT NOT NULL PRIMARY KEY,
  display_name TEXT NOT NULL,
  kind TEXT NOT NULL,
  CONSTRAINT fk_tm_table_name FOREIGN KEY (table_name) REFERENCES gpkg_contents(table_name)
);
```

The GeoPackage SHALL register the table in `gpkg_extensions` with these values:

| Column | Value |
|---|---|
| `table_name` | `tileset_metadata` |
| `column_name` | `NULL` |
| `extension_name` | `locatrix_tileset_metadata` |
| `definition` | `https://github.com/locatrix/esp-gis-server/blob/main/docs/geopackage-tileset-metadata.md` |
| `scope` | `read-write` |

Each `table_name` SHALL be the `gpkg_contents.table_name` of a tile pyramid user data table.

`display_name` SHALL be a non-empty human-readable label, for example `Level 5` or `Site Plan`. Writers SHOULD also
store it in `gpkg_contents.description`, so generic GeoPackage clients show the same label.

`kind` SHALL be one of:

- `category`: a fixed category such as `coverage`, `site` or `uncategorised`.
- `level`: a numeric floor level; the tileset identifier is a number.
- `name`: any other named tileset.

### GeoPackage SQLite Configuration

None.

### GeoPackage SQLite Extension

None.

## ESP tile pyramid layout

This section is informative and describes how ESP generators use the core Tiles option alongside this extension.

- Every tileset `foo` is stored in the tile pyramid table `tiles_foo`, registered in `gpkg_contents` with
  `identifier` `foo`. The identifier is the WMTS layer identifier.
- Every tile pyramid uses the global EPSG:3857 tile matrix set: `gpkg_tile_matrix_set` spans
  ±20037508.342789244 m on both axes, and `gpkg_tile_matrix` has a 2<sup>z</sup> × 2<sup>z</sup> matrix of
  256 × 256 pixel tiles for each zoom level from 0 to 22. Tile column and row numbering matches WMTS
  (`GoogleMapsCompatible`), with the origin at the top left.
- Tiles are PNG images.
- The `gpkg_contents` bounding box of each tile pyramid is narrowed to the tiles present at its highest zoom level.

## Abstract Test Suite

1. Verify that `tileset_metadata` exists with the columns above.
2. Verify that `gpkg_extensions` contains the required registration row.
3. Verify that every `tileset_metadata.table_name` references a `gpkg_contents` row with `data_type` `tiles`.
4. Verify that every `kind` is `category`, `level` or `name`, and every `display_name` is non-empty.
